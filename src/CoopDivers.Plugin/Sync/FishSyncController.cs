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
/// Host-authoritative Fish AI replication across FishAISystem and SABaseFishSystem:
/// - Deterministic FishId registered directly at spawn via FishAllocator.DoInstanceFishOrGroup (GetAllocatorUID + index)
///   and stable hierarchy path for scene-placed tutorial/scripted fish (never drifting runtime coordinates!).
/// - Disables competing BehaviorTree AI on Client-replicated fish &amp; mirrors FishBody.localScale.x cleanly
///   so fish NEVER flicker, blink, or fight local AI.
/// - Responsive Client shooting &amp; harpoon hooking: Client gets native instant hit/harpoon QTE/reel-in while
///   streaming HookedFishId + position + damage to Host so both screens see the exact same catch!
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
        public bool HasSnapshot;
        public double LastSnapshotTime;
        public bool AiDisabled;
        public bool IsLocallyHooked;
    }

    private sealed class RemoteHookOverride
    {
        public PeerId ByPeer;
        public Vector3 TargetPos;
        public double ExpiresAt;
        public bool AiDisabledByHook;
    }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private readonly Dictionary<uint, FishAISystem> _hostFish = new();
    private readonly Dictionary<uint, ClientFishTarget> _clientFish = new();
    private readonly Dictionary<int, uint> _instanceIdToFishId = new();
    private readonly Dictionary<uint, RemoteHookOverride> _hostRemoteHooks = new();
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
        _hostRemoteHooks.Clear();
        _autoActivatorExpandedForScene = false;
        Ledger.Clear();
    }

    public void OnPeerLeft(PeerId peer)
    {
        Ledger.ReleaseAllHooksForPeer(peer);
        var toRemove = new List<uint>();
        foreach (var kv in _hostRemoteHooks)
            if (kv.Value.ByPeer == peer) toRemove.Add(kv.Key);
        foreach (var id in toRemove) ReleaseHostRemoteHook(id);
    }

    public void SeedAllocatorDeterministically(FishAllocator allocator)
    {
        if (_session == null || !_session.IsConnected || allocator == null) return;
        int baseSeed = SceneSyncController.Instance?.Roadmap.FishSpawnSeed ?? (int)_session.SessionId;
        string allocUid = SafeGetAllocatorUid(allocator);
        uint allocHash = DeterministicId.Hash32(allocUid);
        UnityEngine.Random.InitState(baseSeed ^ (int)allocHash);
    }

    /// <summary>
    /// Called immediately after FishAllocator.DoInstanceFishOrGroup so BOTH Host and Client
    /// assign the exact same deterministic FishId to every fish at spawn time.
    /// </summary>
    public void RegisterAllocatorSpawnedFish(FishAllocator allocator)
    {
        if (allocator == null) return;
        var spawned = allocator.GetInstancedFishs;
        if (spawned == null || spawned.Count == 0) return;

        string allocUid = SafeGetAllocatorUid(allocator);
        for (int i = 0; i < spawned.Count; i++)
        {
            var f = spawned[i];
            if (f == null) continue;
            uint id = DeterministicId.Hash32($"{allocUid}#{i}#{f.FishDataTID}");
            RegisterFishExplicitId(f, id);
        }
    }

    private void RegisterFishExplicitId(FishAISystem fish, uint id)
    {
        if (fish == null) return;
        int iid = fish.GetInstanceID();
        _instanceIdToFishId[iid] = id;

        if (_session?.Role == SessionRole.Host)
        {
            _hostFish[id] = fish;
            Ledger.RegisterOrUpdate(id, fish.FishDataTID, ReadFishHp(fish, out float maxHp), maxHp);
        }
        else if (_session?.Role == SessionRole.Client)
        {
            if (!_clientFish.ContainsKey(id))
            {
                _clientFish[id] = new ClientFishTarget
                {
                    Fish = fish,
                    Renderer = fish.GetComponentInChildren<SpriteRenderer>(),
                    Body = fish.FishRigidbody != null ? fish.FishRigidbody : fish.GetComponent<Rigidbody2D>(),
                    TargetPos = fish.transform.position,
                    TargetRot = fish.transform.eulerAngles.z
                };
            }
        }
    }

    public uint GetOrRegisterFishId(FishAISystem fish)
    {
        int iid = fish.GetInstanceID();
        if (_instanceIdToFishId.TryGetValue(iid, out var existing))
            return existing;

        // Stable hierarchy path + FishDataTID (never uses drifting runtime position!)
        var scene = fish.gameObject.scene.name ?? SceneManager.GetActiveScene().name ?? string.Empty;
        string path = BuildHierarchyPath(fish.transform);
        uint id = DeterministicId.Hash32($"{scene}|{path}|{fish.FishDataTID}");
        while (_hostFish.TryGetValue(id, out var other) && other != null && other != fish)
            id++;
        _instanceIdToFishId[iid] = id;
        return id;
    }

    public void NotifyHostRemoteHarpoonHook(PeerId peer, uint fishId, float tipX, float tipY, byte harpoonState)
    {
        if (_session == null || _session.Role != SessionRole.Host || fishId == 0)
            return;

        if (harpoonState == 0)
        {
            ReleaseHostRemoteHook(fishId);
            return;
        }

        if (!_hostFish.TryGetValue(fishId, out var fish) || fish == null)
            return;

        if (!_hostRemoteHooks.TryGetValue(fishId, out var ov))
        {
            ov = new RemoteHookOverride { ByPeer = peer };
            _hostRemoteHooks[fishId] = ov;
            Ledger.TryAcquireHarpoonHook(fishId, peer);
            try { fish.EnableBehaviorTree(false); ov.AiDisabledByHook = true; } catch { }
        }
        ov.TargetPos = new Vector3(tipX, tipY, fish.transform.position.z);
        ov.ExpiresAt = Time.unscaledTimeAsDouble + 0.6;
    }

    private void ReleaseHostRemoteHook(uint fishId)
    {
        if (_hostRemoteHooks.TryGetValue(fishId, out var ov))
        {
            _hostRemoteHooks.Remove(fishId);
            if (_hostFish.TryGetValue(fishId, out var fish) && fish != null && ov.AiDisabledByHook && !fish.IsDead() && !fish.IsFishCaptured)
            {
                try { fish.EnableBehaviorTree(true); } catch { }
            }
        }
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
            UpdateHostRemoteHookedFish(now, dt);
            if (now - _lastBatchSend >= 0.05) // 20 Hz smooth fish sync
            {
                _lastBatchSend = now;
                KeepFishAwakeNearRemoteDivers();
                SendHostFishBatches();
            }
        }
        else if (_session.Role == SessionRole.Client)
        {
            InterpolateClientFish(now, dt);
        }
    }

    private bool _autoActivatorExpandedForScene;

    /// <summary>
    /// Prevents Host's camera-based AutoActivatorJob from freezing/culling fish &amp; spawners near remote teammates
    /// (fixes the invisible "world boundary wall" where fish &amp; world props stopped moving beyond Host's screen edge!).
    /// </summary>
    private void KeepFishAwakeNearRemoteDivers()
    {
        ExpandAutoActivatorBoundsForCoop();

        var diverSync = DiverSyncController.Instance;
        if (_session == null || diverSync == null || _hostFish.Count == 0) return;

        foreach (var kv in _hostFish)
        {
            var f = kv.Value;
            if (f == null || f.IsDead() || f.IsFishCaptured) continue;
            var fp = f.transform.position;
            foreach (var d in diverSync.Ledger.Divers)
            {
                if (d.Key == PeerId.Host || d.Value.IsDead) continue;
                float dx = d.Value.X - fp.x;
                float dy = d.Value.Y - fp.y;
                if (dx * dx + dy * dy <= 2500f) // 50m radius around any remote diver
                {
                    if (!f.enabled) f.enabled = true;
                    if (f.FishAnimator != null && !f.FishAnimator.enabled) f.FishAnimator.enabled = true;
                    if (f.FishBodyRenderer != null && !f.FishBodyRenderer.enabled) f.FishBodyRenderer.enabled = true;
                    break;
                }
            }
        }
    }

    private void ExpandAutoActivatorBoundsForCoop()
    {
        if (_autoActivatorExpandedForScene || _session == null || !_session.IsConnected || _session.Peers.Count <= 1)
            return;
        try
        {
            if (!AutoActivator.Singleton<AutoActivatorJob>.hasInstance) return;
            var job = AutoActivator.Singleton<AutoActivatorJob>.Instance;
            if (job == null) return;
            if (job.outRangeAdded < 50f)
                job.outRangeAdded = 50f;
            var tr = Traverse.Create(job);
            tr.Field("k_AddModifiedInRange_X").SetValue(50f);
            tr.Field("k_AddModifiedOutRange_X").SetValue(55f);
            tr.Field("k_AddModifiedInRange_Y").SetValue(50f);
            tr.Field("k_AddModifiedOutRange_Y").SetValue(55f);
            _autoActivatorExpandedForScene = true;
        }
        catch { }
    }

    private void UpdateHostRemoteHookedFish(double now, float dt)
    {
        if (_hostRemoteHooks.Count == 0) return;
        var expired = new List<uint>();
        foreach (var kv in _hostRemoteHooks)
        {
            if (now >= kv.Value.ExpiresAt || !_hostFish.TryGetValue(kv.Key, out var fish) || fish == null || !fish.gameObject.activeInHierarchy)
            {
                expired.Add(kv.Key);
                continue;
            }
            var rb = fish.FishRigidbody != null ? fish.FishRigidbody : fish.GetComponent<Rigidbody2D>();
            if (rb != null) rb.linearVelocity = Vector2.zero;
            fish.transform.position = Vector3.Lerp(fish.transform.position, kv.Value.TargetPos, Mathf.Clamp01(dt * 22f));
        }
        foreach (var id in expired) ReleaseHostRemoteHook(id);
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
                        Body = f.FishRigidbody != null ? f.FishRigidbody : f.GetComponent<Rigidbody2D>(),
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
            var rb = f.FishRigidbody != null ? f.FishRigidbody : f.GetComponent<Rigidbody2D>();
            var sr = f.GetComponentInChildren<SpriteRenderer>();
            bool flipX = f.FishBody != null
                ? f.FishBody.transform.localScale.x < 0f
                : (sr != null && sr.flipX);

            byte flags = 0;
            if (hp <= 0f || f.IsDead()) flags |= 1;
            if (f.IsCorpseRP != null && f.IsCorpseRP.Value) flags |= 2;
            if (f.IsSleep) flags |= 4;
            if (f.IsFishCaptured) flags |= 8;

            ushort hookedBy = _hostRemoteHooks.TryGetValue(kv.Key, out var ov)
                ? ov.ByPeer.Value
                : (Ledger.TryGet(kv.Key, out var rec) ? rec.HookedBy.Value : (ushort)0);

            batch.Add(new FishSnapshotEntry
            {
                FishId = kv.Key,
                FishTid = f.FishDataTID,
                X = f.transform.position.x,
                Y = f.transform.position.y,
                Vx = rb != null ? rb.linearVelocity.x : 0f,
                Vy = rb != null ? rb.linearVelocity.y : 0f,
                RotationDeg = f.transform.eulerAngles.z,
                FlipX = flipX,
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

    private FishAISystem? GetLocallyHookedFish()
    {
        try
        {
            var pc = Singleton<InGameManager>.hasInstance ? Singleton<InGameManager>.Instance.playerCharacter : null;
            var harpoon = pc?.CurrentInstanceItemInventory?.harpoonHandler;
            if (harpoon != null && harpoon.GetActionState != HarpoonWeaponHandler.HarpoonActionState.Attached)
                return harpoon.harpoonProjectile?.GetHookedObject as FishAISystem;
        }
        catch { }
        return null;
    }

    private void InterpolateClientFish(double now, float dt)
    {
        var locallyHooked = GetLocallyHookedFish();

        foreach (var target in _clientFish.Values)
        {
            if (target.Fish == null || !target.Fish.gameObject.activeInHierarchy) continue;

            bool isMyHook = locallyHooked != null && target.Fish == locallyHooked;
            target.IsLocallyHooked = isMyHook;
            if (isMyHook)
            {
                // Let the Client's own harpoon physics/QTE control this hooked fish smoothly!
                continue;
            }

            if (!target.HasSnapshot) continue;

            // Safety fallback: if Host stopped sending updates for a fish far away (>1.5s), never freeze it dead!
            if (now - target.LastSnapshotTime > 1.5)
            {
                if (target.AiDisabled && !target.IsDead && !target.IsCorpse && !target.IsCaptured)
                {
                    try { target.Fish.EnableBehaviorTree(true); target.AiDisabled = false; } catch { }
                }
                continue;
            }

            // Disable competing BehaviorTree AI on Client so fish NEVER blink, jitter, or fight Host snapshots!
            if (!target.AiDisabled && !target.IsDead && !target.IsCorpse && !target.IsCaptured)
            {
                try
                {
                    target.Fish.EnableBehaviorTree(false);
                    target.AiDisabled = true;
                }
                catch { }
            }

            if (target.Body != null)
                target.Body.linearVelocity = Vector2.zero;

            var pos = target.Fish.transform.position;
            float distSq = (pos - target.TargetPos).sqrMagnitude;
            if (distSq > 64f)
                target.Fish.transform.position = target.TargetPos;
            else if (distSq > 0.0004f)
                target.Fish.transform.position = Vector3.Lerp(pos, target.TargetPos, Mathf.Clamp01(dt * 18f));

            var targetRotQ = Quaternion.Euler(0f, 0f, target.TargetRot);
            target.Fish.transform.rotation = Quaternion.Slerp(target.Fish.transform.rotation, targetRotQ, Mathf.Clamp01(dt * 18f));

            // Mirror facing direction using Dave the Diver's actual FishBody.localScale.x (works for both 2D Sprite & Spine fish!)
            if (target.Fish.FishBody != null)
            {
                var sc = target.Fish.FishBody.transform.localScale;
                float absX = Mathf.Abs(sc.x);
                if (absX > 0.001f)
                {
                    float desiredX = target.FlipX ? -absX : absX;
                    if (Mathf.Sign(sc.x) != Mathf.Sign(desiredX))
                        target.Fish.FishBody.transform.localScale = new Vector3(desiredX, sc.y, sc.z);
                }
            }
            else if (target.Renderer != null)
            {
                target.Renderer.flipX = target.FlipX;
            }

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

        // Responsive Client shooting: forward damage to Host AND allow local hit/harpoon/QTE reaction immediately!
        _session.SendTo(PeerId.Host, new FishDamageRequestPacket
        {
            SceneEpoch = _session.SceneEpoch,
            FishId = id,
            Damage = damage,
            AttackType = attackType,
            IsHarpoonHook = GetLocallyHookedFish() == fish
        }, DeliveryChannel.ReliableOrdered);
        return true;
    }

    public void HandlePacket(PeerId from, INetPacket pkt)
    {
        if (_session == null) return;
        switch (pkt)
        {
            case FishDamageRequestPacket dmg when _session.Role == SessionRole.Host:
                if (_hostFish.TryGetValue(dmg.FishId, out var hostFish) && hostFish != null)
                {
                    if (dmg.IsHarpoonHook)
                        Ledger.TryAcquireHarpoonHook(dmg.FishId, from);

                    _applyingRemote = true;
                    try
                    {
                        if (!hostFish.IsDead())
                        {
                            hostFish.SetHPDamage(Mathf.Max(1, Mathf.RoundToInt(dmg.Damage)), EElement.None, (AttackType)dmg.AttackType);
                            var attackerTransform = DiverSyncController.Instance?.FindNearestAliveDiverTransform(hostFish.transform.position);
                            if (attackerTransform != null)
                                hostFish.OnUnderAttack(attackerTransform);
                        }
                    }
                    finally { _applyingRemote = false; }

                    if (hostFish.IsDead())
                    {
                        _session.BroadcastExcept(from, new FishLifecyclePacket
                        {
                            SceneEpoch = _session.SceneEpoch,
                            FishId = dmg.FishId,
                            EventKind = 0,
                            ActorPeerId = from.Value
                        }, DeliveryChannel.ReliableOrdered);
                    }
                }
                break;

            case FishSnapshotBatchPacket batch when _session.Role == SessionRole.Client:
                foreach (var e in batch.Entries)
                {
                    if (_clientFish.TryGetValue(e.FishId, out var ct) && ct.Fish != null)
                    {
                        if (ct.IsLocallyHooked) continue;
                        ct.TargetPos = new Vector3(e.X, e.Y, ct.Fish.transform.position.z);
                        ct.TargetRot = e.RotationDeg;
                        ct.FlipX = e.FlipX;
                        ct.HasSnapshot = true;
                        ct.LastSnapshotTime = Time.unscaledTimeAsDouble;
                        bool nowDead = (e.Flags & 1) != 0;
                        if (nowDead && !ct.IsDead && !ct.Fish.IsDead())
                        {
                            _applyingRemote = true;
                            try { ct.Fish.SetDeadForce(); } catch { }
                            finally { _applyingRemote = false; }
                        }
                        ct.IsDead = nowDead;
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

            case FishLifecyclePacket lc:
                if (_session.Role == SessionRole.Host)
                {
                    _session.BroadcastExcept(from, lc, DeliveryChannel.ReliableOrdered);
                    if (_hostFish.TryGetValue(lc.FishId, out var hf) && hf != null)
                        ApplyLifecycleToFish(hf, lc.EventKind);
                    ReleaseHostRemoteHook(lc.FishId);
                }
                else if (_clientFish.TryGetValue(lc.FishId, out var cf) && cf.Fish != null)
                {
                    ApplyLifecycleToFish(cf.Fish, lc.EventKind);
                }
                break;
        }
    }

    private void ApplyLifecycleToFish(FishAISystem fish, byte eventKind)
    {
        _applyingRemote = true;
        try
        {
            if (eventKind == 0 && !fish.IsDead()) fish.SetDeadForce();
            else if (eventKind == 1 && !fish.IsFishCaptured) fish.EnableCapturedState();
            else if (eventKind == 3) fish.DestroySelf();
        }
        catch { }
        finally { _applyingRemote = false; }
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
            if (alloc.GetIsInstanced) continue;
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

    public void NotifyFishLifecycle(FishAISystem fish, byte eventKind)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || fish == null)
            return;
        uint id = GetOrRegisterFishId(fish);
        var pkt = new FishLifecyclePacket
        {
            SceneEpoch = _session.SceneEpoch,
            FishId = id,
            EventKind = eventKind,
            ActorPeerId = _session.LocalPeerId.Value
        };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    private static string SafeGetAllocatorUid(FishAllocator allocator)
    {
        try
        {
            var uid = allocator.GetAllocatorUID();
            if (!string.IsNullOrEmpty(uid)) return uid;
        }
        catch { }
        var p = allocator.transform.position;
        return $"{allocator.gameObject.scene.name}|{allocator.gameObject.name}|{Mathf.RoundToInt(p.x)}|{Mathf.RoundToInt(p.y)}";
    }

    private static string BuildHierarchyPath(Transform t)
    {
        string path = t.name;
        var cur = t.parent;
        int depth = 0;
        while (cur != null && depth++ < 6)
        {
            path = cur.name + "/" + path;
            cur = cur.parent;
        }
        return path;
    }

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

[HarmonyPatch(typeof(FishAllocator), nameof(FishAllocator.DoInstanceFishOrGroup))]
internal static class FishAllocatorSpawnRegisterPatch
{
    private static void Postfix(FishAllocator __instance) =>
        FishSyncController.Instance?.RegisterAllocatorSpawnedFish(__instance);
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
        FishSyncController.Instance?.NotifyFishLifecycle(__instance, 0);
}

[HarmonyPatch(typeof(FishAISystem), nameof(FishAISystem.EnableCapturedState))]
internal static class FishCapturedSyncPatch
{
    private static void Postfix(FishAISystem __instance) =>
        FishSyncController.Instance?.NotifyFishLifecycle(__instance, 1);
}

[HarmonyPatch(typeof(FishAISystem), nameof(FishAISystem.DeadAndDisappear))]
internal static class FishDisappearSyncPatch
{
    private static void Postfix(FishAISystem __instance) =>
        FishSyncController.Instance?.NotifyFishLifecycle(__instance, 3);
}

[HarmonyPatch(typeof(AutoActivatorJob), nameof(AutoActivatorJob.RequestManagement), new[] { typeof(Component) })]
internal static class AutoActivatorMultiplayerRangePatch
{
    private static void Postfix(ref AutoActivatorJob.LODData __result)
    {
        if (__result == null) return;
        var rt = Bootstrap.CoopRuntimeBehaviour.Instance;
        if (rt != null && rt.Session != null && rt.Session.IsConnected && rt.Session.Peers.Count > 1)
        {
            // Expand viewport culling range massively during co-op so fish & world props never freeze at Host's screen edge!
            if (__result.customOutRange < 80f)
                __result.customOutRange = 80f;
        }
    }
}
