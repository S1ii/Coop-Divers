using System;
using System.Collections.Generic;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using CoopDivers.Core.World;
using DR.AI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Host-authoritative Fish AI replication across FishAISystem and SABaseFishSystem,
/// deterministic FishAllocator group seeding, harpoon hook locks, and multi-diver aggro.
/// </summary>
public sealed class FishSyncController
{
    public static FishSyncController? Instance { get; private set; }

    private sealed class ClientFishTarget
    {
        public FishAISystem Fish = null!;
        public SpriteRenderer? Renderer;
        public Rigidbody2D? Body;
        public Vector3 TargetPos;
        public float TargetRot;
        public bool FlipX;
        public bool IsDead;
        public bool IsCorpse;
        public bool IsSleep;
        public bool IsCaptured;
    }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private readonly Dictionary<uint, FishAISystem> _hostFish = new();
    private readonly Dictionary<uint, ClientFishTarget> _clientFish = new();
    private readonly Dictionary<int, uint> _instanceIdToFishId = new();
    private double _lastScan;
    private double _lastBatchSend;
    private uint _tick;
    private bool _applyingRemote;

    public FishAuthorityLedger Ledger { get; } = new();
    public int TrackedFishCount => _session?.Role == SessionRole.Host ? _hostFish.Count : _clientFish.Count;

    public FishSyncController(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    public void Bind(CoopSession session)
    {
        _session = session;
        ResetScene();
    }

    public void ResetScene()
    {
        _hostFish.Clear();
        _clientFish.Clear();
        _instanceIdToFishId.Clear();
        Ledger.Clear();
    }

    public void OnPeerLeft(PeerId peer) => Ledger.ReleaseAllHooksForPeer(peer);

    public void SeedAllocatorDeterministically(FishAllocator allocator)
    {
        if (_session == null || !_session.IsConnected || allocator == null) return;
        int baseSeed = SceneSyncController.Instance?.Roadmap.FishSpawnSeed ?? (int)_session.SessionId;
        var pos = allocator.transform.position;
        uint allocHash = DeterministicId.FromObject(allocator.gameObject.scene.name ?? "", allocator.gameObject.name, pos.x, pos.y);
        UnityEngine.Random.InitState(baseSeed ^ (int)allocHash);
    }

    public uint GetOrRegisterFishId(FishAISystem fish)
    {
        int iid = fish.GetInstanceID();
        if (_instanceIdToFishId.TryGetValue(iid, out var existing))
            return existing;

        var scene = fish.gameObject.scene.name ?? SceneManager.GetActiveScene().name ?? string.Empty;
        var p = fish.transform.position;
        uint id = DeterministicId.FromFishSpawn(scene, fish.gameObject.name, Mathf.RoundToInt(p.x * 2f) * 1000 + Mathf.RoundToInt(p.y * 2f), fish.FishDataTID);
        while (_hostFish.ContainsKey(id) && _hostFish[id] != fish)
            id++;
        _instanceIdToFishId[iid] = id;
        return id;
    }

    public void Tick(double now, float dt)
    {
        if (_session == null || !_session.IsConnected) return;

        if (now - _lastScan >= 0.5)
        {
            _lastScan = now;
            ScanSceneFish();
        }

        if (_session.Role == SessionRole.Host)
        {
            if (now - _lastBatchSend >= 0.066)
            {
                _lastBatchSend = now;
                SendHostFishBatches();
            }
        }
        else if (_session.Role == SessionRole.Client)
        {
            InterpolateClientFish(dt);
        }
    }

    private void ScanSceneFish()
    {
        if (!Singleton<InGameManager>.hasInstance) return;
        var all = UnityEngine.Object.FindObjectsByType<FishAISystem>(FindObjectsSortMode.None);
        if (_session?.Role == SessionRole.Host)
        {
            ActivateAllocatorsNearRemoteDivers();
            foreach (var f in all)
            {
                if (f == null || !f.gameObject.activeInHierarchy) continue;
                uint id = GetOrRegisterFishId(f);
                _hostFish[id] = f;
                Ledger.RegisterOrUpdate(id, f.FishDataTID, ReadFishHp(f, out float maxHp), maxHp);
            }
        }
        else if (_session?.Role == SessionRole.Client)
        {
            foreach (var f in all)
            {
                if (f == null || !f.gameObject.activeInHierarchy) continue;
                uint id = GetOrRegisterFishId(f);
                if (!_clientFish.ContainsKey(id))
                {
                    _clientFish[id] = new ClientFishTarget
                    {
                        Fish = f,
                        Renderer = f.GetComponentInChildren<SpriteRenderer>(),
                        Body = f.GetComponent<Rigidbody2D>(),
                        TargetPos = f.transform.position,
                        TargetRot = f.transform.eulerAngles.z
                    };
                }
            }
        }
    }

    private void SendHostFishBatches()
    {
        if (_session == null || _hostFish.Count == 0) return;
        _tick++;
        var batch = new List<FishSnapshotEntry>(24);
        var deadIds = new List<uint>();

        foreach (var kv in _hostFish)
        {
            var f = kv.Value;
            if (f == null) { deadIds.Add(kv.Key); continue; }
            if (!f.gameObject.activeInHierarchy) continue;

            float hp = ReadFishHp(f, out float maxHp);
            var rb = f.GetComponent<Rigidbody2D>();
            var sr = f.GetComponentInChildren<SpriteRenderer>();
            byte flags = 0;
            if (hp <= 0f || f.IsDead()) flags |= 1;
            if (f.IsCorpseRP != null && f.IsCorpseRP.Value) flags |= 2;
            if (f.IsSleep) flags |= 4;
            if (f.IsFishCaptured) flags |= 8;

            ushort hookedBy = Ledger.TryGet(kv.Key, out var rec) ? rec.HookedBy.Value : (ushort)0;

            batch.Add(new FishSnapshotEntry
            {
                FishId = kv.Key,
                FishTid = f.FishDataTID,
                X = f.transform.position.x,
                Y = f.transform.position.y,
                Vx = rb != null ? rb.linearVelocity.x : 0f,
                Vy = rb != null ? rb.linearVelocity.y : 0f,
                RotationDeg = f.transform.eulerAngles.z,
                FlipX = sr != null && sr.flipX,
                Hp = hp,
                MaxHp = maxHp,
                Flags = flags,
                HookedByPeerId = hookedBy
            });

            if (batch.Count >= 24)
            {
                _session.BroadcastAll(new FishSnapshotBatchPacket { SceneEpoch = _session.SceneEpoch, Tick = _tick, Entries = batch.ToArray() }, DeliveryChannel.Unreliable);
                batch.Clear();
            }
        }

        if (batch.Count > 0)
            _session.BroadcastAll(new FishSnapshotBatchPacket { SceneEpoch = _session.SceneEpoch, Tick = _tick, Entries = batch.ToArray() }, DeliveryChannel.Unreliable);

        foreach (var id in deadIds) _hostFish.Remove(id);
    }

    private void InterpolateClientFish(float dt)
    {
        foreach (var target in _clientFish.Values)
        {
            if (target.Fish == null || !target.Fish.gameObject.activeInHierarchy) continue;

            // Suppress local Client AI drift so fish match Host's authoritative trajectory cleanly
            if (target.Body != null)
                target.Body.linearVelocity = Vector2.zero;

            var pos = target.Fish.transform.position;
            if ((pos - target.TargetPos).sqrMagnitude > 100f)
                target.Fish.transform.position = target.TargetPos;
            else
                target.Fish.transform.position = Vector3.Lerp(pos, target.TargetPos, Mathf.Clamp01(dt * 15f));

            var targetRotQ = Quaternion.Euler(0f, 0f, target.TargetRot);
            target.Fish.transform.rotation = Quaternion.Slerp(target.Fish.transform.rotation, targetRotQ, Mathf.Clamp01(dt * 15f));
            if (target.Renderer != null)
                target.Renderer.flipX = target.FlipX;

            if (target.Fish.IsFishSleeped != target.IsSleep)
                target.Fish.IsFishSleeped = target.IsSleep;
        }
    }

    public bool AllowOrForwardFishDamage(FishAISystem fish, int damage, int attackType)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || fish == null)
            return true;

        uint id = GetOrRegisterFishId(fish);
        if (_session.Role == SessionRole.Host)
        {
            Ledger.TryApplyDamage(id, damage, PeerId.Host, out bool killed, out _);
            if (killed)
            {
                _session.BroadcastAll(new FishLifecyclePacket
                {
                    SceneEpoch = _session.SceneEpoch,
                    FishId = id,
                    EventKind = 0,
                    ActorPeerId = PeerId.Host.Value
                }, DeliveryChannel.ReliableOrdered);
            }
            return true;
        }

        _session.SendTo(PeerId.Host, new FishDamageRequestPacket
        {
            SceneEpoch = _session.SceneEpoch,
            FishId = id,
            Damage = damage,
            AttackType = attackType
        }, DeliveryChannel.ReliableOrdered);
        return false;
    }

    public void HandlePacket(PeerId from, INetPacket pkt)
    {
        if (_session == null) return;
        switch (pkt)
        {
            case FishDamageRequestPacket dmg when _session.Role == SessionRole.Host:
                if (_hostFish.TryGetValue(dmg.FishId, out var hostFish) && hostFish != null)
                {
                    if (dmg.IsHarpoonHook && !Ledger.TryAcquireHarpoonHook(dmg.FishId, from))
                        return;

                    _applyingRemote = true;
                    try
                    {
                        hostFish.SetHPDamage(Mathf.Max(1, Mathf.RoundToInt(dmg.Damage)), EElement.None, (AttackType)dmg.AttackType);
                        var attackerTransform = DiverSyncController.Instance?.FindNearestAliveDiverTransform(hostFish.transform.position);
                        if (attackerTransform != null)
                            hostFish.OnUnderAttack(attackerTransform);
                    }
                    finally { _applyingRemote = false; }
                }
                break;

            case FishSnapshotBatchPacket batch when _session.Role == SessionRole.Client:
                foreach (var e in batch.Entries)
                {
                    if (_clientFish.TryGetValue(e.FishId, out var ct) && ct.Fish != null)
                    {
                        ct.TargetPos = new Vector3(e.X, e.Y, ct.Fish.transform.position.z);
                        ct.TargetRot = e.RotationDeg;
                        ct.FlipX = e.FlipX;
                        ct.IsDead = (e.Flags & 1) != 0;
                        ct.IsCorpse = (e.Flags & 2) != 0;
                        ct.IsSleep = (e.Flags & 4) != 0;
                        bool captured = (e.Flags & 8) != 0;
                        if (captured != ct.IsCaptured)
                        {
                            ct.IsCaptured = captured;
                            _applyingRemote = true;
                            try
                            {
                                if (captured) ct.Fish.EnableCapturedState();
                                else ct.Fish.DisableCapturedState();
                            }
                            catch { }
                            finally { _applyingRemote = false; }
                        }
                    }
                }
                break;

            case FishLifecyclePacket lc when _session.Role == SessionRole.Client:
                if (_clientFish.TryGetValue(lc.FishId, out var cf) && cf.Fish != null)
                {
                    _applyingRemote = true;
                    try
                    {
                        if (lc.EventKind == 0) cf.Fish.SetDeadForce();
                        else if (lc.EventKind == 1) cf.Fish.EnableCapturedState();
                        else if (lc.EventKind == 3) cf.Fish.DestroySelf();
                    }
                    finally { _applyingRemote = false; }
                }
                break;
        }
    }

    private void ActivateAllocatorsNearRemoteDivers()
    {
        var diverSync = DiverSyncController.Instance;
        if (_session == null || diverSync == null || !Singleton<InGameManager>.hasInstance) return;
        var allocators = Singleton<InGameManager>.Instance.FishAllocators;
        if (allocators == null || allocators.Count == 0) return;

        var activeScene = SceneManager.GetActiveScene().name ?? string.Empty;
        foreach (var alloc in allocators)
        {
            if (alloc == null || !alloc.gameObject.activeInHierarchy) continue;
            if (Traverse.Create(alloc).Property<bool>("IsInstanced").Value) continue;
            float range = Math.Max(14f, alloc.spawnCheckDistance * 0.75f);
            float rangeSq = range * range;
            var center = alloc.transform.position;

            foreach (var kv in diverSync.Ledger.Divers)
            {
                if (kv.Key == PeerId.Host || kv.Value.IsDead) continue;
                if (!string.IsNullOrEmpty(kv.Value.SceneName) && kv.Value.SceneName != activeScene) continue;
                float dx = kv.Value.X - center.x;
                float dy = kv.Value.Y - center.y;
                if (dx * dx + dy * dy <= rangeSq)
                {
                    try
                    {
                        SeedAllocatorDeterministically(alloc);
                        alloc.StartCoroutine("InstanceCheckRoutine", true);
                    }
                    catch { }
                    break;
                }
            }
        }
    }

    public void NotifyHostFishLifecycle(FishAISystem fish, byte eventKind)
    {
        if (_applyingRemote || _session == null || _session.Role != SessionRole.Host || !_session.IsConnected || fish == null)
            return;
        uint id = GetOrRegisterFishId(fish);
        _session.BroadcastAll(new FishLifecyclePacket
        {
            SceneEpoch = _session.SceneEpoch,
            FishId = id,
            EventKind = eventKind,
            ActorPeerId = PeerId.Host.Value
        }, DeliveryChannel.ReliableOrdered);
    }

    public void NotifyHostFishDied(FishAISystem fish) => NotifyHostFishLifecycle(fish, 0);

    private static float ReadFishHp(FishAISystem f, out float maxHp)
    {
        try
        {
            maxHp = f.MaxHP > 0f ? f.MaxHP : 100f;
            return f.HP;
        }
        catch
        {
            maxHp = 100f;
            return 100f;
        }
    }
}

[HarmonyPatch(typeof(FishAllocator), nameof(FishAllocator.GetRandomFishGroup))]
internal static class FishAllocatorSeedPatch
{
    private static void Prefix(FishAllocator __instance) =>
        FishSyncController.Instance?.SeedAllocatorDeterministically(__instance);
}

[HarmonyPatch(typeof(FishAISystem), nameof(FishAISystem.SetHPDamage))]
internal static class FishDamageSyncPatch
{
    private static bool Prefix(FishAISystem __instance, int damage, AttackType attackType) =>
        FishSyncController.Instance?.AllowOrForwardFishDamage(__instance, damage, (int)attackType) ?? true;
}

[HarmonyPatch(typeof(FishAISystem), nameof(FishAISystem.SetDeadForce))]
internal static class FishSetDeadForceSyncPatch
{
    private static void Postfix(FishAISystem __instance) =>
        FishSyncController.Instance?.NotifyHostFishDied(__instance);
}

[HarmonyPatch(typeof(FishAISystem), nameof(FishAISystem.EnableCapturedState))]
internal static class FishCapturedSyncPatch
{
    private static void Postfix(FishAISystem __instance) =>
        FishSyncController.Instance?.NotifyHostFishLifecycle(__instance, 1);
}

[HarmonyPatch(typeof(FishAISystem), nameof(FishAISystem.DeadAndDisappear))]
internal static class FishDisappearSyncPatch
{
    private static void Postfix(FishAISystem __instance) =>
        FishSyncController.Instance?.NotifyHostFishLifecycle(__instance, 3);
}
