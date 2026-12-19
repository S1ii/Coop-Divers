using System;
using System.Collections.Generic;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using CoopDivers.Core.World;
using CoopDivers.Plugin.UI;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Attached to Host's RemoteDiverAvatar hitbox so native Fish/Boss Damager collisions
/// forward authoritative oxygen damage back to the owning remote client.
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
/// Replicates local player (PlayerCharacter / StaffDave / LobbyPlayer) transform, multi-sprite
/// visual layers (body, gear, weapon arm, held dish), vitals, weapon tracers, harpoon line,
/// Host Damageable hitbox proxy, and Co-op Teammate Revive.
/// </summary>
public sealed class DiverSyncController
{
    public static DiverSyncController? Instance { get; private set; }

    private sealed class RemoteAvatarVisual
    {
        public PeerId PeerId;
        public GameObject Root = null!;
        public SpriteRenderer FallbackRenderer = null!;
        public readonly List<SpriteRenderer> LayerRenderers = new();
        public bool HasVisualLayers;
        public DiverSpriteLayer[] PendingLayers = Array.Empty<DiverSpriteLayer>();
        public Canvas NameplateCanvas = null!;
        public RectTransform NameplatePanel = null!;
        public Image NameplateBg = null!;
        public TextMeshProUGUI NameplateText = null!;
        public GameObject NameplateO2Root = null!;
        public Image NameplateO2Fill = null!;
        public Image NameplateBadgeDot = null!;
        public BoxCollider2D Hitbox = null!;
        public LineRenderer HarpoonLine = null!;
        public SpriteRenderer HarpoonTipRenderer = null!;
        public bool HarpoonActive;
        public Vector3 HarpoonOrigin;
        public Vector3 HarpoonTargetTip;
        public Vector3 HarpoonCurrentTip;
        public LineRenderer BulletTracer = null!;
        public Vector3 TracerOrigin;
        public Vector3 TracerDir;
        public float TracerElapsed;
        public float TracerTimeRemaining;
        public Vector3 TargetPos;
        public Vector3 Velocity;
        public float TargetRot;
        public bool FlipX;
        public string SceneName = string.Empty;
        public double LastUpdate;
    }

    private static readonly Color CoopTint = new(0.84f, 0.96f, 1f, 1f);
    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private readonly Dictionary<PeerId, RemoteAvatarVisual> _avatars = new();
    private readonly Dictionary<uint, Sprite> _spriteCache = new();
    private double _lastTransformSend;
    private double _lastVisualSend;
    private double _lastVitalsSend;
    private double _lastHarpoonSend;
    private bool _wasLocalHarpoonActive;
    private Sprite? _cachedHarpoonTipSprite;
    private double _lastSpriteCatalogRefresh = -10.0;
    private string _lastOxygenScene = string.Empty;
    private bool _hasSeenPositiveOxygenInScene;
    private bool _localDowned;
    private float _localDownedTimer;
    private bool _allowingFinalWipe;
    private const float ReviveRange = 3.5f;
    private const float ReviveRatePerSecond = 0.4f;
    private const float DownedBleedOutSeconds = 30f;

    public DiverLedger Ledger { get; } = new();
    public Vector3 LastLocalPosition { get; private set; }
    public bool HasLocalPlayer { get; private set; }
    public int ActiveRemoteAvatars { get; private set; }
    public bool IsLocalDowned => _localDowned;
    public float LocalDownedTimeRemaining => _localDownedTimer;
    public DiverSpriteLayer[] LastCapturedLocalLayers { get; private set; } = Array.Empty<DiverSpriteLayer>();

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
        ActiveRemoteAvatars = 0;
    }

    public void Tick(double now, float dt)
    {
        var activeScene = SceneManager.GetActiveScene().name ?? string.Empty;
        var localTransform = FindLocalPlayerTransform(out var localSprite, out byte modeFlags);
        HasLocalPlayer = localTransform != null;
        if (localTransform != null)
            LastLocalPosition = localTransform.position;

        if (_session == null || !_session.IsConnected) return;

        if (localTransform != null)
        {
            var localState = Ledger.GetOrCreate(_session.LocalPeerId);
            localState.SceneName = activeScene;
            localState.X = localTransform.position.x;
            localState.Y = localTransform.position.y;
            localState.Z = localTransform.position.z;

            if (now - _lastTransformSend >= 0.05) // 20 Hz transform
            {
                _lastTransformSend = now;
                var rb = localTransform.GetComponent<Rigidbody2D>();
                SendFromLocal(new DiverTransformPacket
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
                }, DeliveryChannel.Unreliable);
            }

            if (now - _lastVisualSend >= 0.066) // 15 Hz multi-sprite visual layers
            {
                _lastVisualSend = now;
                var layers = CaptureSpriteLayers(localTransform);
                LastCapturedLocalLayers = layers;
                if (layers.Length > 0)
                {
                    SendFromLocal(new DiverVisualPacket
                    {
                        PeerId = _session.LocalPeerId.Value,
                        SceneName = activeScene,
                        Layers = layers
                    }, DeliveryChannel.Unreliable);
                }
            }

            if (now - _lastVitalsSend >= 0.25) // 4 Hz vitals
            {
                _lastVitalsSend = now;
                SendLocalVitals();
            }

            // Stream active Harpoon tip/origin/hooked-fish continuously at 20 Hz while flying/hooking/recalling!
            TickLocalHarpoonStream(now);

            if (_localDowned)
                TickLocalDownedState(dt);
            else
                TickCoopReviveProximity(localTransform.position, activeScene, dt);
        }

        UpdateRemoteAvatars(activeScene, localSprite, dt);
        TickRemoteGadgetFx(dt);
    }

    private void TickLocalHarpoonStream(double now)
    {
        if (_session == null || !_session.IsConnected) return;
        try
        {
            var pc = Singleton<InGameManager>.hasInstance ? Singleton<InGameManager>.Instance.playerCharacter : null;
            var harpoon = pc?.CurrentInstanceItemInventory?.harpoonHandler;
            if (harpoon == null)
            {
                if (_wasLocalHarpoonActive)
                {
                    _wasLocalHarpoonActive = false;
                    SendFromLocal(new DiverHarpoonEventPacket { PeerId = _session.LocalPeerId.Value, HarpoonState = 0 }, DeliveryChannel.ReliableOrdered);
                }
                return;
            }

            // Cache the real in-game harpoon spearhead sprite for remote avatars!
            if (_cachedHarpoonTipSprite == null && harpoon.harpoonProjectile != null)
            {
                var pr = harpoon.harpoonProjectile.GetComponentInChildren<SpriteRenderer>(true);
                if (pr != null && pr.sprite != null) _cachedHarpoonTipSprite = pr.sprite;
            }

            bool active = harpoon.GetActionState != HarpoonWeaponHandler.HarpoonActionState.Attached;
            if (active)
            {
                _wasLocalHarpoonActive = true;
                if (now - _lastHarpoonSend >= 0.045) // ~22 Hz smooth rope/spearhead flight
                {
                    _lastHarpoonSend = now;
                    NotifyLocalHarpoonState(harpoon, forceHide: false);
                }
            }
            else if (_wasLocalHarpoonActive)
            {
                _wasLocalHarpoonActive = false;
                NotifyLocalHarpoonState(harpoon, forceHide: true);
            }
        }
        catch { }
    }

    private static bool IsPrivateAimOrUiSprite(Transform srTransform, Transform root)
    {
        var cur = srTransform;
        while (cur != null && cur != root)
        {
            var n = cur.name;
            if (n.IndexOf("AttackRange", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("RangeAttack", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("AimPoint", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("HarpoonAim", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("GunAim", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("AimLine", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Guide", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Crosshair", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Reticle", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Indicator", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            cur = cur.parent;
        }
        return false;
    }

    private DiverSpriteLayer[] CaptureSpriteLayers(Transform root)
    {
        var renderers = root.GetComponentsInChildren<SpriteRenderer>(includeInactive: false);
        if (renderers == null || renderers.Length == 0) return Array.Empty<DiverSpriteLayer>();

        var layers = new List<DiverSpriteLayer>(Math.Min(renderers.Length, 24));
        var rootPos = root.position;
        foreach (var sr in renderers)
        {
            if (layers.Count >= 24) break;
            if (sr == null || !sr.enabled || sr.sprite == null || sr.color.a <= 0.02f) continue;

            // Skip private local aiming arc/reticle/guide helpers so they never appear on teammates!
            if (IsPrivateAimOrUiSprite(sr.transform, root))
                continue;

            uint hash = DeterministicId.Hash32(sr.sprite.name);
            _spriteCache[hash] = sr.sprite;

            var offset = sr.transform.position - rootPos;
            var lossy = sr.transform.lossyScale;

            // Dave the Diver flips PlayerCharacter horizontally via 180-deg Y rotation (transform.forward.z < 0)!
            // Preserve the exact net horizontal mirror AND Z aim angle so left-facing arms & harpoon guns match 1:1.
            bool yFlipped = sr.transform.forward.z < 0f;
            bool mirroredX = yFlipped ^ (lossy.x < 0f);
            float zRot = sr.transform.eulerAngles.z;
            if (!yFlipped && lossy.x < 0f)
                zRot = -zRot;

            layers.Add(new DiverSpriteLayer
            {
                SpriteHash = hash,
                OffsetX = offset.x,
                OffsetY = offset.y,
                OffsetZ = offset.z,
                RotationDeg = zRot,
                ScaleX = mirroredX ? -Mathf.Abs(lossy.x) : Mathf.Abs(lossy.x),
                ScaleY = lossy.y,
                FlipX = sr.flipX,
                FlipY = sr.flipY,
                SortingLayerId = sr.sortingLayerID,
                SortingOrder = sr.sortingOrder
            });
        }
        return layers.ToArray();
    }

    private Sprite? ResolveSprite(uint hash)
    {
        if (hash == 0) return null;
        if (_spriteCache.TryGetValue(hash, out var cached) && cached != null)
            return cached;

        double now = Time.unscaledTimeAsDouble;
        if (now - _lastSpriteCatalogRefresh >= 2.0)
        {
            _lastSpriteCatalogRefresh = now;
            try
            {
                foreach (var sp in Resources.FindObjectsOfTypeAll<Sprite>())
                {
                    if (sp == null || string.IsNullOrEmpty(sp.name)) continue;
                    _spriteCache[DeterministicId.Hash32(sp.name)] = sp;
                }
            }
            catch { }
        }
        return _spriteCache.TryGetValue(hash, out var resolved) ? resolved : null;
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
                    // CRITICAL: Check MaxHP > 1f BEFORE calling pc.BreathHandler.HP!
                    // PlayerBreathHandler.HP getter has a lazy-init side effect (`if (m_HP < 0f) m_HP = MaxHP;`).
                    // Calling HP before BreathHandler.Init() sets m_CharacterStatus poisons m_HP = 0f and instantly kills Dave!
                    float rawMax = pc.BreathHandler.MaxHP;
                    if (rawMax > 1f)
                    {
                        maxOxygen = rawMax;
                        oxygen = _localDowned ? 0f : pc.BreathHandler.HP;
                    }
                    else
                    {
                        maxOxygen = 100f;
                        oxygen = 100f;
                    }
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
            else if (Singleton<SushiBarManager>.hasInstance && Singleton<SushiBarManager>.Instance.dave != null)
            {
                // Replicate carried dish/drink recipe ID in Sushi Bar
                weaponTid = Singleton<SushiBarManager>.Instance.dave.PickupRecipeID?.Value ?? 0;
            }
            if (SingletonNoMono<LootBox>.hasInstance)
                cargo = SingletonNoMono<LootBox>.Instance.weight;
        }
        catch { }

        bool inDive = Singleton<InGameManager>.hasInstance && Singleton<InGameManager>.Instance.playerCharacter != null;
        var curScene = SceneManager.GetActiveScene().name ?? string.Empty;
        if (curScene != _lastOxygenScene)
        {
            _lastOxygenScene = curScene;
            _hasSeenPositiveOxygenInScene = false;
            _localDowned = false;
            _localDownedTimer = 0f;
        }
        if (inDive && oxygen > 1f)
            _hasSeenPositiveOxygenInScene = true;
        if (inDive && !_hasSeenPositiveOxygenInScene && oxygen <= 0.01f)
            oxygen = maxOxygen;

        var st = Ledger.GetOrCreate(_session.LocalPeerId);
        st.Oxygen = oxygen;
        st.MaxOxygen = maxOxygen;
        st.CargoWeight = cargo;
        st.WeaponTid = weaponTid;
        st.Ammo = ammo;
        st.IsDead = isDead;
        st.IsDowned = _localDowned || (inDive && _hasSeenPositiveOxygenInScene && maxOxygen > 1f && oxygen <= 0.01f && !isDead);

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
                        _session.BroadcastAll(new DiverReviveEventPacket
                        {
                            TargetPeerId = kv.Key.Value,
                            HelperPeerId = _session.LocalPeerId.Value,
                            Phase = revivedNow ? (byte)2 : (byte)1,
                            ProgressOrOxygen = revivedNow ? kv.Value.Oxygen : kv.Value.ReviveProgress
                        }, DeliveryChannel.ReliableOrdered);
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
            Phase = 3,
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

            case DiverVisualPacket vis:
                if (_session.Role == SessionRole.Host)
                {
                    vis.PeerId = from.Value;
                    _session.BroadcastExcept(from, vis, DeliveryChannel.Unreliable);
                }
                ApplyRemoteVisual(new PeerId(vis.PeerId), vis);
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
                    if (hp.HookedFishId != 0)
                        FishSyncController.Instance?.NotifyHostRemoteHarpoonHook(from, hp.HookedFishId, hp.TipX, hp.TipY, hp.HarpoonState);
                }
                ApplyRemoteHarpoonVisual(new PeerId(hp.PeerId), hp);
                break;

            case DiverReviveEventPacket rv:
                HandleRevivePacket(from, rv);
                break;
        }
    }

    private void ApplyRemoteVisual(PeerId peer, DiverVisualPacket vis)
    {
        if (_session == null || peer == _session.LocalPeerId) return;
        if (!_avatars.TryGetValue(peer, out var av))
        {
            av = new RemoteAvatarVisual { PeerId = peer, SceneName = vis.SceneName };
            _avatars[peer] = av;
        }
        av.PendingLayers = vis.Layers;
        av.HasVisualLayers = vis.Layers.Length > 0;
    }

    private sealed class RemoteGadgetFx
    {
        public GameObject Root = null!;
        public SpriteRenderer? Renderer;
        public LineRenderer? Tether;
        public bool IsDrone;
        public Vector3 StartPos;
        public float Elapsed;
        public float Duration;
    }

    private readonly List<RemoteGadgetFx> _activeGadgetFx = new();

    private void TickRemoteGadgetFx(float dt)
    {
        for (int i = _activeGadgetFx.Count - 1; i >= 0; i--)
        {
            var fx = _activeGadgetFx[i];
            fx.Elapsed += dt;
            if (fx.Root == null || fx.Elapsed >= fx.Duration)
            {
                if (fx.Root != null) UnityEngine.Object.Destroy(fx.Root);
                _activeGadgetFx.RemoveAt(i);
                continue;
            }
            float t = fx.Elapsed / fx.Duration;
            if (fx.IsDrone)
            {
                var pos = fx.StartPos + Vector3.up * (t * 14f);
                fx.Root.transform.position = pos;
                if (fx.Tether != null)
                {
                    fx.Tether.SetPosition(0, pos + Vector3.down * 0.2f);
                    fx.Tether.SetPosition(1, pos + Vector3.down * 1.15f);
                }
            }
            else if (fx.Renderer != null)
            {
                float s = 0.45f + t * 2.4f;
                fx.Root.transform.localScale = new Vector3(s, s, 1f);
                var c = fx.Renderer.color;
                c.a = Mathf.Clamp01(1f - t);
                fx.Renderer.color = c;
            }
        }
    }

    private void SpawnRemoteGadgetVisual(DiverWeaponActionPacket wa)
    {
        try
        {
            bool isDrone = wa.ActionKind == 3;
            var go = new GameObject(isDrone ? "CoopRemoteLiftDrone" : "CoopRemoteSubHelperFx");
            var startPos = new Vector3(wa.OriginX, wa.OriginY, 0f);
            go.transform.position = startPos;

            var sr = go.AddComponent<SpriteRenderer>();
            sr.sortingOrder = 320;
            LineRenderer? tether = null;

            if (isDrone)
            {
                sr.sprite = MakePixelDroneSprite();
                tether = go.AddComponent<LineRenderer>();
                tether.material = new Material(Shader.Find("Sprites/Default"));
                tether.positionCount = 2;
                tether.startWidth = 0.04f;
                tether.endWidth = 0.04f;
                tether.startColor = NativeCoopTheme.CyanHighlight;
                tether.endColor = NativeCoopTheme.GoldTop;
                tether.sortingOrder = 319;
            }
            else
            {
                sr.sprite = MakePixelPulseRingSprite();
                sr.color = NativeCoopTheme.CyanHighlight;
            }

            _activeGadgetFx.Add(new RemoteGadgetFx
            {
                Root = go,
                Renderer = sr,
                Tether = tether,
                IsDrone = isDrone,
                StartPos = startPos,
                Duration = isDrone ? 2.6f : 0.65f
            });
        }
        catch { }
    }

    private static Sprite MakePixelDroneSprite()
    {
        var tex = new Texture2D(16, 12, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
        var body = new Color(0.95f, 0.78f, 0.22f, 1f);
        var dark = new Color(0.10f, 0.22f, 0.32f, 1f);
        var glow = new Color(0.36f, 0.90f, 1.00f, 1f);
        for (int y = 0; y < 12; y++)
            for (int x = 0; x < 16; x++)
                tex.SetPixel(x, y, Color.clear);
        for (int x = 3; x <= 12; x++)
        {
            tex.SetPixel(x, 4, dark);
            tex.SetPixel(x, 5, body);
            tex.SetPixel(x, 6, body);
            tex.SetPixel(x, 7, dark);
        }
        for (int x = 1; x <= 5; x++) tex.SetPixel(x, 9, glow);
        for (int x = 10; x <= 14; x++) tex.SetPixel(x, 9, glow);
        tex.SetPixel(7, 5, glow); tex.SetPixel(8, 5, glow);
        tex.Apply();
        tex.hideFlags = HideFlags.HideAndDontSave;
        var sp = Sprite.Create(tex, new Rect(0, 0, 16, 12), new Vector2(0.5f, 0.5f), 14f);
        sp.hideFlags = HideFlags.HideAndDontSave;
        return sp;
    }

    private static Sprite MakePixelPulseRingSprite()
    {
        const int sz = 24;
        var tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
        float c = (sz - 1) * 0.5f;
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                float d = Mathf.Sqrt((x - c) * (x - c) + (y - c) * (y - c));
                bool ring = d >= 8.2f && d <= 10.6f;
                tex.SetPixel(x, y, ring ? Color.white : Color.clear);
            }
        }
        tex.Apply();
        tex.hideFlags = HideFlags.HideAndDontSave;
        var sp = Sprite.Create(tex, new Rect(0, 0, sz, sz), new Vector2(0.5f, 0.5f), 20f);
        sp.hideFlags = HideFlags.HideAndDontSave;
        return sp;
    }

    private void ShowRemoteBulletTracer(PeerId peer, DiverWeaponActionPacket wa)
    {
        if (wa.ActionKind == 2 || wa.ActionKind == 3)
        {
            SpawnRemoteGadgetVisual(wa);
            return;
        }
        if (wa.ActionKind != 0 || !_avatars.TryGetValue(peer, out var av) || av.BulletTracer == null) return;
        float z = av.Root != null ? av.Root.transform.position.z : 0f;
        var origin = new Vector3(wa.OriginX, wa.OriginY, z);
        var dir = new Vector3(wa.DirX, wa.DirY, 0f);
        if (dir.sqrMagnitude < 0.01f) dir = av.FlipX ? Vector3.left : Vector3.right;
        else dir.Normalize();

        av.TracerOrigin = origin;
        av.TracerDir = dir;
        av.TracerElapsed = 0f;
        av.TracerTimeRemaining = 0.20f;
        av.BulletTracer.enabled = true;
        av.BulletTracer.SetPosition(0, origin);
        av.BulletTracer.SetPosition(1, origin + dir * 1.4f);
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
                _session.BroadcastAll(new DiverReviveEventPacket
                {
                    TargetPeerId = target.Value,
                    HelperPeerId = from.Value,
                    Phase = 2,
                    ProgressOrOxygen = st.Oxygen
                }, DeliveryChannel.ReliableOrdered);
                if (target == PeerId.Host) ApplyLocalRevive(st.Oxygen);
            }
        }
        else if (rv.Phase == 2 && target == _session.LocalPeerId)
        {
            ApplyLocalRevive(rv.ProgressOrOxygen);
        }
    }

    public bool AllowOrEnterCoopDowned(PlayerCharacter pc)
    {
        if (_allowingFinalWipe || _session == null || !_session.IsConnected || _session.Peers.Count <= 1)
            return true;

        if (!HasAnyOtherAliveDiverInDive())
            return true; // All divers are down -> allow normal wipe/return to boat

        if (!_localDowned)
        {
            _localDowned = true;
            _localDownedTimer = DownedBleedOutSeconds;
            if (pc != null && pc.BreathHandler != null && pc.BreathHandler.MaxHP > 1f)
                pc.BreathHandler.SetHP(1f);

            var st = Ledger.GetOrCreate(_session.LocalPeerId);
            st.IsDowned = true;
            st.Oxygen = 0f;
            st.ReviveProgress = 0f;
            SendFromLocal(new DiverReviveEventPacket
            {
                TargetPeerId = _session.LocalPeerId.Value,
                HelperPeerId = 0,
                Phase = 0,
                ProgressOrOxygen = 0f
            }, DeliveryChannel.ReliableOrdered);
            _log.LogInfo("[DiverSync] Entered Co-op Downed state — teammate can swim close to revive!");
        }
        return false; // Intercept solo Game Over!
    }

    private bool HasAnyOtherAliveDiverInDive()
    {
        if (_session == null) return false;
        foreach (var kv in Ledger.Divers)
        {
            if (kv.Key == _session.LocalPeerId) continue;
            if (!kv.Value.IsDead && !kv.Value.IsDowned && !kv.Value.SceneName.StartsWith("DR_", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void TickLocalDownedState(float dt)
    {
        if (!Singleton<InGameManager>.hasInstance || Singleton<InGameManager>.Instance.playerCharacter == null)
        {
            _localDowned = false;
            return;
        }
        var pc = Singleton<InGameManager>.Instance.playerCharacter;
        var rb = pc.GetComponent<Rigidbody2D>();
        if (rb != null) rb.linearVelocity = Vector2.zero;
        if (pc.BreathHandler != null && pc.BreathHandler.MaxHP > 1f && pc.BreathHandler.HP < 1f)
            pc.BreathHandler.SetHP(1f);

        _localDownedTimer -= dt;
        if (_localDownedTimer <= 0f || !HasAnyOtherAliveDiverInDive())
        {
            _localDowned = false;
            _allowingFinalWipe = true;
            try
            {
                if (pc.BreathHandler != null) pc.BreathHandler.SetHP(0f);
                pc.OnDie();
            }
            finally { _allowingFinalWipe = false; }
        }
    }

    private void ApplyLocalRevive(float restoredOxygen)
    {
        _localDowned = false;
        _localDownedTimer = 0f;
        try
        {
            if (Singleton<InGameManager>.hasInstance && Singleton<InGameManager>.Instance.playerCharacter != null)
            {
                var pc = Singleton<InGameManager>.Instance.playerCharacter;
                pc.OnRevive();
                if (pc.BreathHandler != null && pc.BreathHandler.MaxHP > 1f)
                    pc.BreathHandler.SetHP(Mathf.Max(restoredOxygen, pc.BreathHandler.MaxHP * 0.4f));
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
        av.HarpoonActive = show;
        if (show && av.Root != null)
        {
            float z = av.Root.transform.position.z;
            bool hasOrigin = Mathf.Abs(hp.OriginX) > 0.001f || Mathf.Abs(hp.OriginY) > 0.001f;
            av.HarpoonOrigin = hasOrigin ? new Vector3(hp.OriginX, hp.OriginY, z) : av.Root.transform.position;
            av.HarpoonTargetTip = new Vector3(hp.TipX, hp.TipY, z);
            if (!av.HarpoonLine.enabled)
                av.HarpoonCurrentTip = av.HarpoonOrigin;
            av.HarpoonLine.enabled = true;
            if (av.HarpoonTipRenderer != null)
                av.HarpoonTipRenderer.enabled = true;
        }
        else
        {
            av.HarpoonLine.enabled = false;
            if (av.HarpoonTipRenderer != null) av.HarpoonTipRenderer.enabled = false;
        }
    }

    private void UpdateRemoteAvatars(string activeScene, SpriteRenderer? localSprite, float dt)
    {
        if (_session == null) return;
        int visibleCount = 0;
        bool localInBlueHole = Singleton<InGameManager>.hasInstance;
        var cam = Camera.main;
        bool is3DTiltedCam = cam != null && Mathf.Abs(Mathf.DeltaAngle(0f, cam.transform.eulerAngles.x)) > 12f;
        var gameFont = NativeCoopTheme.GetGameFont();

        foreach (var av in _avatars.Values)
        {
            bool remoteInBlueHole = !string.IsNullOrEmpty(av.SceneName) && !av.SceneName.StartsWith("DR_", StringComparison.OrdinalIgnoreCase);
            bool visible = !string.IsNullOrEmpty(activeScene) && (av.SceneName == activeScene || (localInBlueHole && remoteInBlueHole));
            if (!visible)
            {
                if (av.Root != null) av.Root.SetActive(false);
                continue;
            }

            if (av.Root == null)
                CreateAvatarObject(av, localSprite);
            if (av.Root == null) continue;

            visibleCount++;
            av.Root.SetActive(true);
            float distSq = (av.Root.transform.position - av.TargetPos).sqrMagnitude;
            if (distSq > 64f)
                av.Root.transform.position = av.TargetPos;
            else
                av.Root.transform.position = Vector3.Lerp(av.Root.transform.position, av.TargetPos + av.Velocity * 0.03f, Mathf.Clamp01(dt * 16f));

            if (av.HasVisualLayers && av.PendingLayers.Length > 0)
            {
                av.Root.transform.rotation = Quaternion.identity;
                if (av.FallbackRenderer != null) av.FallbackRenderer.enabled = false;
                RenderMultiSpriteLayers(av);
            }
            else if (av.FallbackRenderer != null)
            {
                av.Root.transform.rotation = Quaternion.Euler(0f, 0f, av.TargetRot);
                av.FallbackRenderer.enabled = true;
                av.FallbackRenderer.flipX = av.FlipX;
                if (av.FallbackRenderer.sprite == null && localSprite != null)
                    av.FallbackRenderer.sprite = localSprite.sprite;
            }

            if (av.HarpoonActive && av.HarpoonLine != null)
            {
                av.HarpoonCurrentTip = Vector3.Lerp(av.HarpoonCurrentTip, av.HarpoonTargetTip, Mathf.Clamp01(dt * 28f));
                av.HarpoonLine.SetPosition(0, av.HarpoonOrigin);
                av.HarpoonLine.SetPosition(1, av.HarpoonCurrentTip);
                if (av.HarpoonTipRenderer != null)
                {
                    av.HarpoonTipRenderer.transform.position = av.HarpoonCurrentTip;
                    var delta = av.HarpoonCurrentTip - av.HarpoonOrigin;
                    if (delta.sqrMagnitude > 0.001f)
                    {
                        float angle = Mathf.Atan2(delta.y, delta.x) * Mathf.Rad2Deg;
                        av.HarpoonTipRenderer.transform.rotation = Quaternion.Euler(0f, 0f, angle);
                    }
                }
            }

            if (av.TracerTimeRemaining > 0f && av.BulletTracer != null)
            {
                av.TracerElapsed += dt;
                av.TracerTimeRemaining -= dt;
                float headDist = av.TracerElapsed * 30f;
                float tailDist = Mathf.Max(0f, headDist - 1.6f);
                av.BulletTracer.SetPosition(0, av.TracerOrigin + av.TracerDir * tailDist);
                av.BulletTracer.SetPosition(1, av.TracerOrigin + av.TracerDir * headDist);
                if (av.TracerTimeRemaining <= 0f)
                    av.BulletTracer.enabled = false;
            }

            if (av.NameplateCanvas != null && _session.Peers.TryGetValue(av.PeerId, out var info))
            {
                bool inDive = Singleton<InGameManager>.hasInstance;
                bool inSushi = Singleton<SushiBarManager>.hasInstance;
                var st = Ledger.GetOrCreate(av.PeerId);

                if (gameFont != null && av.NameplateText != null && av.NameplateText.font != gameFont)
                    av.NameplateText.font = gameFont;

                string labelText = info.Name;
                if (inDive && st.IsDowned)
                {
                    labelText = st.ReviveProgress > 0.01f
                        ? $"{info.Name}  {NativeCoopTheme.L("РЕАНИМ.", "REVIVE")} {st.ReviveProgress * 100f:F0}%"
                        : $"{info.Name}  {NativeCoopTheme.L("БЕЗ O2!", "DOWNED!")}";
                }
                else if (inSushi && st.WeaponTid > 0)
                {
                    labelText = $"{info.Name}  #{st.WeaponTid}";
                }

                if (av.NameplateText != null)
                {
                    av.NameplateText.text = labelText;
                    av.NameplateText.color = st.IsDowned ? NativeCoopTheme.TextDanger : NativeCoopTheme.TextPrimary;
                }

                bool showO2Bar = inDive && st.MaxOxygen > 1f;
                if (av.NameplateO2Root != null)
                    av.NameplateO2Root.SetActive(showO2Bar);
                if (showO2Bar && av.NameplateO2Fill != null)
                {
                    float frac = Mathf.Clamp01(st.Oxygen / st.MaxOxygen);
                    av.NameplateO2Fill.rectTransform.anchorMax = new Vector2(frac, 1f);
                    av.NameplateO2Fill.color = st.IsDowned
                        ? NativeCoopTheme.TextDanger
                        : frac < 0.25f ? new Color(1f, 0.42f, 0.25f, 1f) : NativeCoopTheme.CyanHighlight;
                }

                if (av.NameplateBadgeDot != null)
                    av.NameplateBadgeDot.color = st.IsDowned ? NativeCoopTheme.TextDanger : NativeCoopTheme.TextGold;

                if (av.NameplatePanel != null && av.NameplateText != null)
                {
                    float prefW = Mathf.Clamp(av.NameplateText.preferredWidth + 32f, 118f, 260f);
                    float panelH = showO2Bar ? 38f : 28f;
                    av.NameplatePanel.sizeDelta = new Vector2(prefW, panelH);
                }

                if (cam != null)
                {
                    float frustumH = cam.orthographic
                        ? 2f * cam.orthographicSize
                        : 2f * Vector3.Distance(cam.transform.position, av.Root.transform.position) * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
                    float worldScale = Mathf.Clamp((frustumH / 1080f) * 1.05f, 0.002f, 0.05f);
                    av.NameplateCanvas.transform.localScale = Vector3.one * worldScale;
                    av.NameplateCanvas.transform.rotation = is3DTiltedCam ? cam.transform.rotation : Quaternion.identity;

                    Vector3 anchorPos;
                    if (is3DTiltedCam)
                    {
                        anchorPos = av.Root.transform.position + cam.transform.up * 2.65f - cam.transform.forward * 0.25f;
                    }
                    else if (inDive)
                    {
                        // In Blue Hole, keep nameplate right above the diver's helmet (avoid bubble/trail sprite bounds pushing it up into surface bloom)
                        anchorPos = new Vector3(av.Root.transform.position.x, av.Root.transform.position.y + 1.05f, av.Root.transform.position.z - 0.1f);
                    }
                    else
                    {
                        float topY = av.Root.transform.position.y + 1.35f;
                        bool foundBounds = false;
                        float bestY = float.MinValue;
                        for (int i = 0; i < av.LayerRenderers.Count; i++)
                        {
                            var sr = av.LayerRenderers[i];
                            if (sr != null && sr.gameObject.activeInHierarchy && sr.sprite != null)
                            {
                                bestY = Mathf.Max(bestY, sr.bounds.max.y);
                                foundBounds = true;
                            }
                        }
                        if (!foundBounds && av.FallbackRenderer != null && av.FallbackRenderer.enabled && av.FallbackRenderer.sprite != null)
                        {
                            bestY = av.FallbackRenderer.bounds.max.y;
                            foundBounds = true;
                        }
                        if (foundBounds)
                            topY = bestY + worldScale * 26f;
                        anchorPos = new Vector3(av.Root.transform.position.x, topY, av.Root.transform.position.z - 0.1f);
                    }
                    av.NameplateCanvas.transform.position = anchorPos;
                }
            }
        }
        ActiveRemoteAvatars = visibleCount;
    }

    private void RenderMultiSpriteLayers(RemoteAvatarVisual av)
    {
        av.LayerRenderers.RemoveAll(r => r == null);
        var layers = av.PendingLayers;
        while (av.LayerRenderers.Count < layers.Length)
        {
            var child = new GameObject($"Layer_{av.LayerRenderers.Count}");
            child.transform.SetParent(av.Root.transform, false);
            var sr = child.AddComponent<SpriteRenderer>();
            sr.color = CoopTint;
            av.LayerRenderers.Add(sr);
        }

        var rootPos = av.Root.transform.position;
        var cam = Camera.main;
        float tiltX = (cam != null && Mathf.Abs(Mathf.DeltaAngle(0f, cam.transform.eulerAngles.x)) > 12f)
            ? cam.transform.eulerAngles.x
            : 0f;
        for (int i = 0; i < av.LayerRenderers.Count; i++)
        {
            var sr = av.LayerRenderers[i];
            if (i >= layers.Length)
            {
                sr.gameObject.SetActive(false);
                continue;
            }
            var l = layers[i];
            var sprite = ResolveSprite(l.SpriteHash);
            if (sprite == null)
            {
                sr.gameObject.SetActive(false);
                continue;
            }
            sr.gameObject.SetActive(true);
            sr.sprite = sprite;
            sr.flipX = l.FlipX;
            sr.flipY = l.FlipY;
            sr.sortingLayerID = l.SortingLayerId;
            sr.sortingOrder = l.SortingOrder;
            sr.color = CoopTint;
            sr.transform.position = rootPos + new Vector3(l.OffsetX, l.OffsetY, l.OffsetZ);
            bool mirroredX = l.ScaleX < 0f;
            sr.transform.rotation = Quaternion.Euler(tiltX, mirroredX ? 180f : 0f, l.RotationDeg);
            sr.transform.localScale = new Vector3(Mathf.Abs(l.ScaleX), l.ScaleY, 1f);
        }
    }

    private void CreateAvatarObject(RemoteAvatarVisual av, SpriteRenderer? template)
    {
        av.LayerRenderers.Clear();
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
        sr.color = CoopTint;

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

        var lineMat = new Material(Shader.Find("Sprites/Default"));

        var line = go.AddComponent<LineRenderer>();
        line.material = lineMat;
        line.positionCount = 2;
        line.startWidth = 0.032f;
        line.endWidth = 0.022f;
        line.startColor = new Color(0.18f, 0.36f, 0.50f, 0.96f);
        line.endColor = new Color(0.45f, 0.78f, 0.90f, 0.96f);
        if (template != null) line.sortingLayerID = template.sortingLayerID;
        line.sortingOrder = 300;
        line.enabled = false;

        // Always use crisp non-blooming pixel spearhead sprite oriented along +X
        var tipObj = new GameObject("HarpoonTip");
        tipObj.transform.SetParent(go.transform, false);
        var tipSr = tipObj.AddComponent<SpriteRenderer>();
        tipSr.sprite = MakePixelSpearheadSprite();
        tipSr.color = new Color(0.82f, 0.92f, 0.98f, 1f);
        if (template != null) tipSr.sortingLayerID = template.sortingLayerID;
        tipSr.sortingOrder = 304;
        tipSr.enabled = false;

        var tracerObj = new GameObject("BulletTracer");
        tracerObj.transform.SetParent(go.transform, false);
        var tracer = tracerObj.AddComponent<LineRenderer>();
        tracer.material = lineMat;
        tracer.positionCount = 2;
        tracer.startWidth = 0.045f;
        tracer.endWidth = 0.02f;
        tracer.startColor = new Color(1f, 0.86f, 0.28f, 0.95f);
        tracer.endColor = new Color(0.95f, 0.55f, 0.12f, 0.35f);
        if (template != null) tracer.sortingLayerID = template.sortingLayerID;
        tracer.sortingOrder = 305;
        tracer.enabled = false;

        NativeCoopTheme.EnsureSprites();
        var canvasObj = new GameObject("CoopNameplateCanvas", typeof(RectTransform), typeof(Canvas));
        canvasObj.transform.SetParent(go.transform, false);
        canvasObj.transform.localPosition = new Vector3(0f, 1.45f, -0.1f);
        canvasObj.transform.localScale = Vector3.one * 0.011f;
        var npCanvas = canvasObj.GetComponent<Canvas>();
        npCanvas.renderMode = RenderMode.WorldSpace;
        npCanvas.overrideSorting = true;
        if (template != null) npCanvas.sortingLayerID = template.sortingLayerID;
        npCanvas.sortingOrder = 520;
        var canvasRt = canvasObj.GetComponent<RectTransform>();
        canvasRt.sizeDelta = new Vector2(260f, 44f);

        var pillImg = NativeCoopTheme.CreateSlicedImage(canvasObj.transform, "PillBg", NativeCoopTheme.NameplatePillSprite);
        var pillRt = pillImg.rectTransform;
        pillRt.anchorMin = new Vector2(0.5f, 0.5f);
        pillRt.anchorMax = new Vector2(0.5f, 0.5f);
        pillRt.pivot = new Vector2(0.5f, 0.5f);
        pillRt.sizeDelta = new Vector2(148f, 28f);

        // Tiny diamond pixel badge matching Dave's party indicator
        var dotGo = new GameObject("BadgeDot", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
        dotGo.transform.SetParent(pillRt, false);
        var dotImg = dotGo.GetComponent<Image>();
        dotImg.sprite = NativeCoopTheme.SolidWhiteSprite;
        dotImg.color = NativeCoopTheme.TextGold;
        var dotRt = dotImg.rectTransform;
        dotRt.anchorMin = new Vector2(0f, 1f);
        dotRt.anchorMax = new Vector2(0f, 1f);
        dotRt.pivot = new Vector2(0.5f, 0.5f);
        dotRt.sizeDelta = new Vector2(7f, 7f);
        dotRt.anchoredPosition = new Vector2(13f, -14f);
        dotRt.localRotation = Quaternion.Euler(0f, 0f, 45f);

        var nameTxt = NativeCoopTheme.CreateText(pillRt, "NameText", $"Diver #{av.PeerId.Value}", 16f, NativeCoopTheme.TextPrimary, TextAlignmentOptions.MidlineLeft, FontStyles.Bold);
        nameTxt.rectTransform.anchorMin = new Vector2(0f, 1f);
        nameTxt.rectTransform.anchorMax = new Vector2(1f, 1f);
        nameTxt.rectTransform.pivot = new Vector2(0.5f, 1f);
        nameTxt.rectTransform.offsetMin = new Vector2(24f, -26f);
        nameTxt.rectTransform.offsetMax = new Vector2(-8f, -2f);

        // Miniature pixel oxygen bar shown only during Blue Hole dives
        var o2Root = new GameObject("O2Bar", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
        o2Root.transform.SetParent(pillRt, false);
        var o2Track = o2Root.GetComponent<Image>();
        o2Track.sprite = NativeCoopTheme.SolidWhiteSprite;
        o2Track.color = new Color(0.015f, 0.055f, 0.095f, 0.95f);
        var o2Rt = o2Track.rectTransform;
        o2Rt.anchorMin = new Vector2(0f, 0f);
        o2Rt.anchorMax = new Vector2(1f, 0f);
        o2Rt.pivot = new Vector2(0.5f, 0f);
        o2Rt.offsetMin = new Vector2(8f, 5f);
        o2Rt.offsetMax = new Vector2(-8f, 11f);

        var o2FillGo = new GameObject("Fill", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
        o2FillGo.transform.SetParent(o2Rt, false);
        var o2Fill = o2FillGo.GetComponent<Image>();
        o2Fill.sprite = NativeCoopTheme.SolidWhiteSprite;
        o2Fill.color = NativeCoopTheme.CyanHighlight;
        NativeCoopTheme.StretchFill(o2Fill.rectTransform, 1, 1, 1, 1);
        o2Root.SetActive(false);

        av.Root = go;
        av.FallbackRenderer = sr;
        av.Hitbox = col;
        av.HarpoonLine = line;
        av.HarpoonTipRenderer = tipSr;
        av.BulletTracer = tracer;
        av.NameplateCanvas = npCanvas;
        av.NameplatePanel = pillRt;
        av.NameplateBg = pillImg;
        av.NameplateText = nameTxt;
        av.NameplateO2Root = o2Root;
        av.NameplateO2Fill = o2Fill;
        av.NameplateBadgeDot = dotImg;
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
            var farmPlayer = UnityEngine.Object.FindFirstObjectByType<Farm.FarmPlayerView>();
            if (farmPlayer != null)
            {
                sprite = farmPlayer.GetComponentInChildren<SpriteRenderer>();
                modeFlags = 5;
                return farmPlayer.transform;
            }
            var fishFarmPlayer = UnityEngine.Object.FindFirstObjectByType<FishFarm.FishFarmPlayerView>();
            if (fishFarmPlayer != null)
            {
                sprite = fishFarmPlayer.GetComponentInChildren<SpriteRenderer>();
                modeFlags = 6;
                return fishFarmPlayer.transform;
            }
            var stealthPlayer = UnityEngine.Object.FindFirstObjectByType<PlayerCharacter_Stealth>();
            if (stealthPlayer != null)
            {
                sprite = stealthPlayer.GetComponentInChildren<SpriteRenderer>();
                modeFlags = 7;
                return stealthPlayer.transform;
            }
            var dredgeBoat = UnityEngine.Object.FindFirstObjectByType<Dredge.DredgePlayerBoat>();
            if (dredgeBoat != null)
            {
                sprite = dredgeBoat.GetComponentInChildren<SpriteRenderer>();
                modeFlags = 8;
                return dredgeBoat.transform;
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

    public void NotifyLocalHarpoonState(HarpoonWeaponHandler handler, bool forceHide = false)
    {
        if (_session == null || !_session.IsConnected || handler == null) return;
        byte state = forceHide ? (byte)0 : (byte)handler.GetActionState;
        Vector3 origin = handler.ProjectileAttachTransform != null ? handler.ProjectileAttachTransform.position : handler.transform.position;
        Vector3 tip = handler.harpoonProjectile != null ? handler.harpoonProjectile.transform.position : origin;
        uint hookedFishId = 0;
        try
        {
            if (state != 0 && handler.harpoonProjectile?.GetHookedObject is DR.AI.FishAISystem hookedFish && FishSyncController.Instance != null)
                hookedFishId = FishSyncController.Instance.GetOrRegisterFishId(hookedFish);
        }
        catch { }

        SendFromLocal(new DiverHarpoonEventPacket
        {
            PeerId = _session.LocalPeerId.Value,
            HarpoonState = state,
            OriginX = origin.x, OriginY = origin.y,
            TipX = tip.x, TipY = tip.y,
            HookedFishId = hookedFishId,
            HarpoonHeadTid = handler.m_HeadSpec != null ? handler.m_HeadSpec.TID : 0
        }, state == 0 ? DeliveryChannel.ReliableOrdered : DeliveryChannel.Unreliable);
    }

    private static Sprite MakePixelSpearheadSprite()
    {
        var tex = new Texture2D(16, 8, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
        var clear = Color.clear;
        var steel = new Color(0.58f, 0.74f, 0.84f, 1f);
        var edge = new Color(0.10f, 0.20f, 0.28f, 1f);
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 16; x++)
                tex.SetPixel(x, y, clear);
        // Compact dark-outlined pixel harpoon spearhead pointing +X (never blooms into white glow!)
        for (int x = 0; x < 14; x++)
        {
            tex.SetPixel(x, 3, steel);
            tex.SetPixel(x, 4, steel);
        }
        for (int x = 8; x < 13; x++)
        {
            tex.SetPixel(x, 2, edge);
            tex.SetPixel(x, 5, edge);
        }
        tex.SetPixel(9, 1, edge); tex.SetPixel(10, 1, edge);
        tex.SetPixel(9, 6, edge); tex.SetPixel(10, 6, edge);
        tex.SetPixel(14, 3, edge); tex.SetPixel(14, 4, edge);
        tex.SetPixel(15, 3, edge); tex.SetPixel(15, 4, edge);
        tex.Apply();
        tex.hideFlags = HideFlags.HideAndDontSave;
        var sp = Sprite.Create(tex, new Rect(0, 0, 16, 8), new Vector2(0.85f, 0.5f), 26f);
        sp.hideFlags = HideFlags.HideAndDontSave;
        return sp;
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
        Vector3 origin = __instance.transform.position;
        Vector3 dir = __instance.transform.right;
        try
        {
            if (__instance.aim != null)
            {
                if (__instance.aim.attackArmTransform != null)
                    origin = __instance.aim.attackArmTransform.position;
                var enumerator = __instance.aim.allAimTransform;
                if (enumerator.MoveNext() && enumerator.Current != null)
                    dir = enumerator.Current.right;
                else
                    dir = __instance.aim.lastAimRotation * Vector3.right;
            }
        }
        catch { }
        ctrl.NotifyLocalWeaponAction(0, tid, origin, dir, 0);
    }
}

[HarmonyPatch(typeof(HarpoonWeaponHandler), nameof(HarpoonWeaponHandler.StartHookingState))]
internal static class HarpoonHookSyncPatch
{
    private static void Postfix(HarpoonWeaponHandler __instance) =>
        DiverSyncController.Instance?.NotifyLocalHarpoonState(__instance);
}

[HarmonyPatch(typeof(HarpoonWeaponHandler), "ChangeState")]
internal static class HarpoonChangeStateSyncPatch
{
    private static void Postfix(HarpoonWeaponHandler __instance) =>
        DiverSyncController.Instance?.NotifyLocalHarpoonState(__instance);
}

[HarmonyPatch(typeof(HarpoonWeaponHandler), "FinishRecallHarpoon")]
internal static class HarpoonFinishRecallSyncPatch
{
    private static void Postfix(HarpoonWeaponHandler __instance) =>
        DiverSyncController.Instance?.NotifyLocalHarpoonState(__instance, forceHide: true);
}

[HarmonyPatch(typeof(HarpoonWeaponHandler), nameof(HarpoonWeaponHandler.ResetWeaponResources))]
internal static class HarpoonResetSyncPatch
{
    private static void Postfix(HarpoonWeaponHandler __instance) =>
        DiverSyncController.Instance?.NotifyLocalHarpoonState(__instance, forceHide: true);
}

[HarmonyPatch(typeof(PlayerCharacter), "OnDie_CheckReserve")]
internal static class PlayerCoopDownedInterceptPatch
{
    private static bool Prefix(PlayerCharacter __instance) =>
        DiverSyncController.Instance?.AllowOrEnterCoopDowned(__instance) ?? true;
}

[HarmonyPatch(typeof(MeleeWeaponHandler), nameof(MeleeWeaponHandler.StartChainAttack))]
internal static class MeleeWeaponSwingSyncPatch
{
    private static void Postfix(MeleeWeaponHandler __instance)
    {
        var ctrl = DiverSyncController.Instance;
        if (ctrl == null || __instance == null) return;
        ctrl.NotifyLocalWeaponAction(1, 0, __instance.transform.position, __instance.transform.right, 0);
    }
}

[HarmonyPatch(typeof(SubHelperHandler), nameof(SubHelperHandler.UseInstanceSubHelper))]
internal static class SubHelperUseSyncPatch
{
    private static void Postfix(SubHelperHandler __instance, SubHelperSlotData slotData)
    {
        var ctrl = DiverSyncController.Instance;
        if (ctrl == null || __instance == null) return;
        int tid = slotData?.subHelper != null ? slotData.subHelper.TID : 0;
        ctrl.NotifyLocalWeaponAction(2, tid, __instance.transform.position, __instance.transform.right, 0);
    }
}

[HarmonyPatch(typeof(LiftDrone), nameof(LiftDrone.AppearLiftDrone))]
internal static class LiftDroneAppearSyncPatch
{
    private static void Postfix(Transform target)
    {
        var ctrl = DiverSyncController.Instance;
        if (ctrl == null || target == null) return;
        ctrl.NotifyLocalWeaponAction(3, 0, target.position, Vector3.up, 0);
    }
}
