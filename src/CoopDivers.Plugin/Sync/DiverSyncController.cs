using System;
using System.Collections.Generic;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using CoopDivers.Core.World;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Attached to Host's RemoteDiverAvatar hitbox so native Fish/Boss Damager collisions
/// forward authoritative oxygen damage back to the owning remote client!
/// </summary>
internal sealed class RemoteDiverDamageProxy : MonoBehaviour, IDamageable
{
    public PeerId OwnerPeerId;
    public Action<PeerId, float>? OnRemoteDiverDamaged;
    public Func<PeerId, bool>? IsRemoteDiverDead;

    public bool IsDead() => IsRemoteDiverDead?.Invoke(OwnerPeerId) ?? false;

    public void OnDie() { }

    public bool OnTakeDamage(AttackData attackData, DefenseData defenseData)
    {
        if (attackData.damage > 0f)
            OnRemoteDiverDamaged?.Invoke(OwnerPeerId, attackData.damage);
        return true;
    }
}

/// <summary>
/// Replicates local player (PlayerCharacter / StaffDave / LobbyPlayer) transform, vitals, weapons,
/// bullet tracers, harpoon line, and renders interpolated RemoteDiverAvatars with a real Player-layer
/// Collider2D + Damageable proxy so FishAISystem naturally targets and damages remote divers,
/// plus Co-op Teammate Revive.
/// </summary>
public sealed class DiverSyncController
{
    public static DiverSyncController? Instance { get; private set; }

    private sealed class RemoteAvatarVisual
    {
        public PeerId PeerId;
        public GameObject Root = null!;
        public SpriteRenderer Renderer = null!;
        public TextMesh Label = null!;
        public BoxCollider2D Hitbox = null!;
        public LineRenderer HarpoonLine = null!;
        public LineRenderer BulletTracer = null!;
        public float TracerTimeRemaining;
        public Vector3 TargetPos;
        public Vector3 Velocity;
        public float TargetRot;
        public bool FlipX;
        public string SceneName = string.Empty;
        public double LastUpdate;
    }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private readonly Dictionary<PeerId, RemoteAvatarVisual> _avatars = new();
    private double _lastTransformSend;
    private double _lastVitalsSend;
    private const float ReviveRange = 3.0f;
    private const float ReviveRatePerSecond = 0.4f;

    public DiverLedger Ledger { get; } = new();

    public DiverSyncController(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    public void Bind(CoopSession session)
    {
        _session = session;
        ClearAllAvatars();
        Ledger.Clear();
    }

    public void OnPeerLeft(PeerId peer)
    {
        Ledger.Remove(peer);
        if (_avatars.TryGetValue(peer, out var av))
        {
            if (av.Root != null) UnityEngine.Object.Destroy(av.Root);
            _avatars.Remove(peer);
        }
    }

    public void ClearAllAvatars()
    {
        foreach (var av in _avatars.Values)
            if (av.Root != null) UnityEngine.Object.Destroy(av.Root);
        _avatars.Clear();
    }

    public void Tick(double now, float dt)
    {
        if (_session == null || !_session.IsConnected) return;

        var activeScene = SceneManager.GetActiveScene().name ?? string.Empty;
        var localTransform = FindLocalPlayerTransform(out var localSprite, out byte modeFlags);

        if (localTransform != null)
        {
            var localState = Ledger.GetOrCreate(_session.LocalPeerId);
            localState.SceneName = activeScene;
            localState.X = localTransform.position.x;
            localState.Y = localTransform.position.y;
            localState.Z = localTransform.position.z;

            if (now - _lastTransformSend >= 0.05) // 20 Hz
            {
                _lastTransformSend = now;
                var rb = localTransform.GetComponent<Rigidbody2D>();
                var pkt = new DiverTransformPacket
                {
                    PeerId = _session.LocalPeerId.Value,
                    SceneEpoch = _session.SceneEpoch,
                    SceneName = activeScene,
                    X = localTransform.position.x,
                    Y = localTransform.position.y,
                    Z = localTransform.position.z,
                    Vx = rb != null ? rb.linearVelocity.x : 0f,
                    Vy = rb != null ? rb.linearVelocity.y : 0f,
                    RotationDeg = localTransform.eulerAngles.z,
                    FlipX = localSprite != null && localSprite.flipX,
                    ModeFlags = modeFlags
                };
                SendFromLocal(pkt, DeliveryChannel.Unreliable);
            }

            if (now - _lastVitalsSend >= 0.25) // 4 Hz
            {
                _lastVitalsSend = now;
                SendLocalVitals();
            }

            TickCoopReviveProximity(localTransform.position, activeScene, dt);
        }

        UpdateRemoteAvatars(activeScene, localSprite, dt);
    }

    private void SendLocalVitals()
    {
        if (_session == null) return;
        float oxygen = 100f, maxOxygen = 100f, cargo = 0f;
        int weaponTid = 0, ammo = 0, maxAmmo = 0;
        bool isDead = false;

        try
        {
            if (Singleton<InGameManager>.hasInstance && Singleton<InGameManager>.Instance.playerCharacter != null)
            {
                var pc = Singleton<InGameManager>.Instance.playerCharacter;
                if (pc.BreathHandler != null)
                {
                    oxygen = pc.BreathHandler.HP;
                    maxOxygen = pc.BreathHandler.MaxHP;
                }
                isDead = pc.IsRealDead();
                var gun = pc.CurrentInstanceItemInventory?.gunHandler;
                if (gun != null && gun.GunSpec != null)
                {
                    weaponTid = gun.GunSpec.TID;
                    ammo = gun.GetAmmo();
                    maxAmmo = Math.Max(ammo, Traverse.Create(gun).Property<int>("m_MaxAmmo").Value);
                }
            }
            if (SingletonNoMono<LootBox>.hasInstance)
                cargo = SingletonNoMono<LootBox>.Instance.weight;
        }
        catch { }

        var st = Ledger.GetOrCreate(_session.LocalPeerId);
        st.Oxygen = oxygen;
        st.MaxOxygen = maxOxygen;
        st.CargoWeight = cargo;
        st.WeaponTid = weaponTid;
        st.Ammo = ammo;
        st.IsDead = isDead;
        st.IsDowned = oxygen <= 0.01f && !isDead;

        SendFromLocal(new DiverVitalsPacket
        {
            PeerId = _session.LocalPeerId.Value,
            Oxygen = oxygen,
            MaxOxygen = maxOxygen,
            CargoWeight = cargo,
            WeaponTid = weaponTid,
            Ammo = ammo,
            MaxAmmo = maxAmmo,
            IsDowned = st.IsDowned,
            IsDead = isDead
        }, DeliveryChannel.Unreliable);
    }

    private void TickCoopReviveProximity(Vector3 myPos, string activeScene, float dt)
    {
        if (_session == null) return;
        foreach (var kv in Ledger.Divers)
        {
            if (kv.Key == _session.LocalPeerId || !kv.Value.IsDowned || kv.Value.IsDead) continue;
            if (kv.Value.SceneName != activeScene) continue;
            float dx = kv.Value.X - myPos.x;
            float dy = kv.Value.Y - myPos.y;
            if (dx * dx + dy * dy <= ReviveRange * ReviveRange)
            {
                if (_session.Role == SessionRole.Host)
                {
                    if (Ledger.AdvanceRevive(kv.Key, ReviveRatePerSecond * dt, 0.4f, out bool revivedNow))
                    {
                        var evt = new DiverReviveEventPacket
                        {
                            TargetPeerId = kv.Key.Value,
                            HelperPeerId = _session.LocalPeerId.Value,
                            Phase = revivedNow ? (byte)2 : (byte)1,
                            ProgressOrOxygen = revivedNow ? kv.Value.Oxygen : kv.Value.ReviveProgress
                        };
                        _session.BroadcastAll(evt, DeliveryChannel.ReliableOrdered);
                    }
                }
                else
                {
                    _session.SendTo(PeerId.Host, new DiverReviveEventPacket
                    {
                        TargetPeerId = kv.Key.Value,
                        HelperPeerId = _session.LocalPeerId.Value,
                        Phase = 1,
                        ProgressOrOxygen = ReviveRatePerSecond * dt
                    }, DeliveryChannel.Unreliable);
                }
            }
        }
    }

    private void HandleHostRemoteDiverDamaged(PeerId victim, float damage)
    {
        if (_session == null || _session.Role != SessionRole.Host || damage <= 0f) return;
        _session.SendTo(victim, new DiverReviveEventPacket
        {
            TargetPeerId = victim.Value,
            HelperPeerId = PeerId.Host.Value,
            Phase = 3, // Negative oxygen delta (host-authoritative damage hit)
            ProgressOrOxygen = -damage
        }, DeliveryChannel.ReliableOrdered);
    }

    public void HandlePacket(PeerId from, INetPacket pkt)
    {
        if (_session == null) return;

        switch (pkt)
        {
            case DiverTransformPacket dt:
                if (_session.Role == SessionRole.Host)
                {
                    dt.PeerId = from.Value;
                    _session.BroadcastExcept(from, dt, DeliveryChannel.Unreliable);
                }
                ApplyRemoteTransform(new PeerId(dt.PeerId), dt);
                break;

            case DiverVitalsPacket dv:
                if (_session.Role == SessionRole.Host)
                {
                    dv.PeerId = from.Value;
                    _session.BroadcastExcept(from, dv, DeliveryChannel.Unreliable);
                }
                var st = Ledger.GetOrCreate(new PeerId(dv.PeerId));
                st.Oxygen = dv.Oxygen;
                st.MaxOxygen = dv.MaxOxygen;
                st.CargoWeight = dv.CargoWeight;
                st.WeaponTid = dv.WeaponTid;
                st.Ammo = dv.Ammo;
                st.IsDowned = dv.IsDowned;
                st.IsDead = dv.IsDead;
                break;

            case DiverWeaponActionPacket wa:
                if (_session.Role == SessionRole.Host)
                {
                    wa.PeerId = from.Value;
                    _session.BroadcastExcept(from, wa, DeliveryChannel.ReliableOrdered);
                }
                ShowRemoteBulletTracer(new PeerId(wa.PeerId), wa);
                break;

            case DiverHarpoonEventPacket hp:
                if (_session.Role == SessionRole.Host)
                {
                    hp.PeerId = from.Value;
                    _session.BroadcastExcept(from, hp, DeliveryChannel.Unreliable);
                }
                ApplyRemoteHarpoonVisual(new PeerId(hp.PeerId), hp);
                break;

            case DiverReviveEventPacket rv:
                HandleRevivePacket(from, rv);
                break;
        }
    }

    private void ShowRemoteBulletTracer(PeerId peer, DiverWeaponActionPacket wa)
    {
        if (wa.ActionKind != 0 || !_avatars.TryGetValue(peer, out var av) || av.BulletTracer == null) return;
        var origin = new Vector3(wa.OriginX, wa.OriginY, av.Root != null ? av.Root.transform.position.z : 0f);
        var dir = new Vector3(wa.DirX, wa.DirY, 0f).normalized;
        if (dir.sqrMagnitude < 0.01f) dir = av.FlipX ? Vector3.left : Vector3.right;
        av.BulletTracer.enabled = true;
        av.BulletTracer.SetPosition(0, origin);
        av.BulletTracer.SetPosition(1, origin + dir * 10f);
        av.TracerTimeRemaining = 0.09f;
    }

    private void HandleRevivePacket(PeerId from, DiverReviveEventPacket rv)
    {
        if (_session == null) return;
        var target = new PeerId(rv.TargetPeerId);
        if (rv.Phase == 3 && target == _session.LocalPeerId && rv.ProgressOrOxygen < 0f)
        {
            try
            {
                if (Singleton<InGameManager>.hasInstance && Singleton<InGameManager>.Instance.playerCharacter?.BreathHandler != null)
                    Singleton<InGameManager>.Instance.playerCharacter.BreathHandler.SetHitHP(-rv.ProgressOrOxygen);
            }
            catch { }
            return;
        }

        if (_session.Role == SessionRole.Host && rv.Phase == 1)
        {
            if (Ledger.AdvanceRevive(target, rv.ProgressOrOxygen, 0.4f, out bool revivedNow) && revivedNow)
            {
                var st = Ledger.GetOrCreate(target);
                var done = new DiverReviveEventPacket
                {
                    TargetPeerId = target.Value,
                    HelperPeerId = from.Value,
                    Phase = 2,
                    ProgressOrOxygen = st.Oxygen
                };
                _session.BroadcastAll(done, DeliveryChannel.ReliableOrdered);
                if (target == PeerId.Host) ApplyLocalRevive(st.Oxygen);
            }
        }
        else if (rv.Phase == 2 && target == _session.LocalPeerId)
        {
            ApplyLocalRevive(rv.ProgressOrOxygen);
        }
    }

    private void ApplyLocalRevive(float restoredOxygen)
    {
        try
        {
            if (Singleton<InGameManager>.hasInstance && Singleton<InGameManager>.Instance.playerCharacter != null)
            {
                var pc = Singleton<InGameManager>.Instance.playerCharacter;
                pc.OnRevive();
                pc.BreathHandler?.SetFillHP(0.4f);
                _log.LogInfo($"[DiverSync] Revived by teammate! Oxygen={restoredOxygen:F0}");
            }
        }
        catch { }
    }

    private void ApplyRemoteTransform(PeerId peer, DiverTransformPacket dt)
    {
        if (_session == null || peer == _session.LocalPeerId) return;
        var st = Ledger.GetOrCreate(peer);
        st.SceneName = dt.SceneName;
        st.X = dt.X; st.Y = dt.Y; st.Z = dt.Z;

        if (!_avatars.TryGetValue(peer, out var av))
        {
            av = new RemoteAvatarVisual { PeerId = peer };
            _avatars[peer] = av;
        }
        av.SceneName = dt.SceneName;
        av.TargetPos = new Vector3(dt.X, dt.Y, dt.Z - 0.05f);
        av.Velocity = new Vector3(dt.Vx, dt.Vy, 0f);
        av.TargetRot = dt.RotationDeg;
        av.FlipX = dt.FlipX;
        av.LastUpdate = Time.unscaledTimeAsDouble;
    }

    private void ApplyRemoteHarpoonVisual(PeerId peer, DiverHarpoonEventPacket hp)
    {
        if (!_avatars.TryGetValue(peer, out var av) || av.HarpoonLine == null) return;
        bool show = hp.HarpoonState != 0;
        av.HarpoonLine.enabled = show;
        if (show && av.Root != null)
        {
            av.HarpoonLine.SetPosition(0, av.Root.transform.position);
            av.HarpoonLine.SetPosition(1, new Vector3(hp.TipX, hp.TipY, av.Root.transform.position.z));
        }
    }

    private void UpdateRemoteAvatars(string activeScene, SpriteRenderer? localSprite, float dt)
    {
        if (_session == null) return;
        foreach (var av in _avatars.Values)
        {
            bool visible = av.SceneName == activeScene && !string.IsNullOrEmpty(activeScene);
            if (!visible)
            {
                if (av.Root != null) av.Root.SetActive(false);
                continue;
            }

            if (av.Root == null)
                CreateAvatarObject(av, localSprite);
            if (av.Root == null) continue;

            av.Root.SetActive(true);
            float distSq = (av.Root.transform.position - av.TargetPos).sqrMagnitude;
            if (distSq > 64f)
                av.Root.transform.position = av.TargetPos;
            else
                av.Root.transform.position = Vector3.Lerp(av.Root.transform.position, av.TargetPos + av.Velocity * 0.03f, Mathf.Clamp01(dt * 16f));

            av.Root.transform.rotation = Quaternion.Euler(0f, 0f, av.TargetRot);
            if (av.Renderer != null)
            {
                av.Renderer.flipX = av.FlipX;
                if (av.Renderer.sprite == null && localSprite != null)
                    av.Renderer.sprite = localSprite.sprite;
            }

            if (av.TracerTimeRemaining > 0f)
            {
                av.TracerTimeRemaining -= dt;
                if (av.TracerTimeRemaining <= 0f && av.BulletTracer != null)
                    av.BulletTracer.enabled = false;
            }

            if (av.Label != null && _session.Peers.TryGetValue(av.PeerId, out var info))
            {
                var st = Ledger.GetOrCreate(av.PeerId);
                string suffix = st.IsDowned ? " [DOWNED!]" : (st.MaxOxygen > 0 ? $" ({st.Oxygen:F0} O2)" : "");
                av.Label.text = $"{info.Name}{suffix}";
                av.Label.transform.rotation = Quaternion.identity;
            }
        }
    }

    private void CreateAvatarObject(RemoteAvatarVisual av, SpriteRenderer? template)
    {
        var go = new GameObject($"CoopRemoteDiver_{av.PeerId.Value}");
        go.transform.position = av.TargetPos;

        if (Singleton<InGameManager>.hasInstance && Singleton<InGameManager>.Instance.playerCharacter != null)
            go.layer = Singleton<InGameManager>.Instance.playerCharacter.gameObject.layer;

        var sr = go.AddComponent<SpriteRenderer>();
        if (template != null)
        {
            sr.sprite = template.sprite;
            sr.sortingLayerID = template.sortingLayerID;
            sr.sortingOrder = template.sortingOrder - 1;
        }
        sr.color = new Color(0.75f, 0.92f, 1f, 0.95f);

        var col = go.AddComponent<BoxCollider2D>();
        col.isTrigger = true;
        col.size = new Vector2(1.1f, 1.8f);

        if (_session != null && _session.Role == SessionRole.Host)
        {
            var proxy = go.AddComponent<RemoteDiverDamageProxy>();
            proxy.OwnerPeerId = av.PeerId;
            proxy.OnRemoteDiverDamaged = HandleHostRemoteDiverDamaged;
            proxy.IsRemoteDiverDead = pid => Ledger.Divers.TryGetValue(pid, out var st) && (st.IsDead || st.IsDowned);
            var dmgComp = go.AddComponent<Damageable>();
            dmgComp.Init(proxy);
        }

        var line = go.AddComponent<LineRenderer>();
        line.positionCount = 2;
        line.startWidth = 0.05f;
        line.endWidth = 0.03f;
        line.enabled = false;

        var tracerObj = new GameObject("BulletTracer");
        tracerObj.transform.SetParent(go.transform, false);
        var tracer = tracerObj.AddComponent<LineRenderer>();
        tracer.positionCount = 2;
        tracer.startWidth = 0.06f;
        tracer.endWidth = 0.02f;
        tracer.startColor = Color.yellow;
        tracer.endColor = new Color(1f, 0.8f, 0.2f, 0.1f);
        tracer.enabled = false;

        var labelObj = new GameObject("Nameplate");
        labelObj.transform.SetParent(go.transform, false);
        labelObj.transform.localPosition = new Vector3(0f, 1.6f, 0f);
        var tm = labelObj.AddComponent<TextMesh>();
        tm.text = $"Diver #{av.PeerId.Value}";
        tm.characterSize = 0.14f;
        tm.fontSize = 32;
        tm.anchor = TextAnchor.MiddleCenter;
        tm.alignment = TextAlignment.Center;
        tm.color = Color.white;

        av.Root = go;
        av.Renderer = sr;
        av.Hitbox = col;
        av.HarpoonLine = line;
        av.BulletTracer = tracer;
        av.Label = tm;
    }

    private static Transform? FindLocalPlayerTransform(out SpriteRenderer? sprite, out byte modeFlags)
    {
        sprite = null;
        modeFlags = 0;
        try
        {
            if (Singleton<InGameManager>.hasInstance && Singleton<InGameManager>.Instance.playerCharacter != null)
            {
                var pc = Singleton<InGameManager>.Instance.playerCharacter;
                sprite = pc.GetComponentInChildren<SpriteRenderer>();
                modeFlags = 1;
                return pc.transform;
            }
            if (Singleton<SushiBarManager>.hasInstance && Singleton<SushiBarManager>.Instance.dave != null)
            {
                var dave = Singleton<SushiBarManager>.Instance.dave;
                sprite = dave.GetComponentInChildren<SpriteRenderer>();
                modeFlags = 4;
                return dave.transform;
            }
            var lobbyPlayer = UnityEngine.Object.FindFirstObjectByType<LobbyPlayer>();
            if (lobbyPlayer != null)
            {
                sprite = lobbyPlayer.GetComponentInChildren<SpriteRenderer>();
                modeFlags = 0;
                return lobbyPlayer.transform;
            }
        }
        catch { }
        return null;
    }

    public void NotifyLocalWeaponAction(byte kind, int weaponTid, Vector3 origin, Vector3 dir, int damage)
    {
        if (_session == null || !_session.IsConnected) return;
        SendFromLocal(new DiverWeaponActionPacket
        {
            PeerId = _session.LocalPeerId.Value,
            ActionKind = kind,
            WeaponTid = weaponTid,
            OriginX = origin.x, OriginY = origin.y,
            DirX = dir.x, DirY = dir.y,
            Damage = damage
        }, DeliveryChannel.ReliableOrdered);
    }

    public void NotifyLocalHarpoonState(HarpoonWeaponHandler handler)
    {
        if (_session == null || !_session.IsConnected || handler == null) return;
        Vector3 tip = handler.harpoonProjectile != null ? handler.harpoonProjectile.transform.position : handler.transform.position;
        SendFromLocal(new DiverHarpoonEventPacket
        {
            PeerId = _session.LocalPeerId.Value,
            HarpoonState = (byte)handler.GetActionState,
            TipX = tip.x, TipY = tip.y,
            HarpoonHeadTid = handler.m_HeadSpec != null ? handler.m_HeadSpec.TID : 0
        }, DeliveryChannel.Unreliable);
    }

    public Transform? FindNearestAliveDiverTransform(Vector3 fromPos)
    {
        Transform? best = null;
        float bestDistSq = float.MaxValue;
        var activeScene = SceneManager.GetActiveScene().name ?? string.Empty;

        if (Singleton<InGameManager>.hasInstance && Singleton<InGameManager>.Instance.playerCharacter != null)
        {
            var pc = Singleton<InGameManager>.Instance.playerCharacter;
            if (!pc.IsRealDead())
            {
                best = pc.transform;
                bestDistSq = (pc.transform.position - fromPos).sqrMagnitude;
            }
        }
        foreach (var av in _avatars.Values)
        {
            if (av.Root == null || !av.Root.activeInHierarchy || av.SceneName != activeScene) continue;
            if (Ledger.Divers.TryGetValue(av.PeerId, out var st) && (st.IsDead || st.IsDowned)) continue;
            float d = (av.Root.transform.position - fromPos).sqrMagnitude;
            if (d < bestDistSq)
            {
                bestDistSq = d;
                best = av.Root.transform;
            }
        }
        return best;
    }

    private void SendFromLocal(INetPacket pkt, DeliveryChannel channel)
    {
        if (_session == null) return;
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, channel);
        else if (_session.Role == SessionRole.Client && _session.LocalPeerId.IsValid)
            _session.SendTo(PeerId.Host, pkt, channel);
    }
}

[HarmonyPatch(typeof(GunWeaponHandler), nameof(GunWeaponHandler.FireWeapon))]
internal static class GunWeaponFireSyncPatch
{
    private static void Postfix(GunWeaponHandler __instance)
    {
        var ctrl = DiverSyncController.Instance;
        if (ctrl == null || __instance == null) return;
        int tid = __instance.GunSpec != null ? __instance.GunSpec.TID : 0;
        ctrl.NotifyLocalWeaponAction(0, tid, __instance.transform.position, __instance.transform.right, 0);
    }
}

[HarmonyPatch(typeof(HarpoonWeaponHandler), nameof(HarpoonWeaponHandler.StartHookingState))]
internal static class HarpoonHookSyncPatch
{
    private static void Postfix(HarpoonWeaponHandler __instance) =>
        DiverSyncController.Instance?.NotifyLocalHarpoonState(__instance);
}
