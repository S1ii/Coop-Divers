using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using CoopDivers.Core.World;
using CoopDivers.Plugin.Bootstrap;
using HarmonyLib;
using SA.BOSS;
using UnityEngine;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Unified Mono boss synchronizer covering BOTH BossControllerBase (3 classic bosses) AND
/// every concrete SABossControllerBase&lt;...&gt; subclass (11+ bosses) with multiplayer HP scaling,
/// client damage forwarding, angry/phase sync, and death sync.
/// </summary>
public sealed class BossSyncController
{
    public static BossSyncController? Instance { get; private set; }

    private sealed class TrackedBoss
    {
        public uint BossId;
        public MonoBehaviour Component = null!;
        public bool IsClassic;
        public PropertyInfo? HpProp;
        public FieldInfo? CurrentHpField;
        public FieldInfo? MaxHpField;
        public MethodInfo? OnTakeDamageMethod;
        public MethodInfo? OnDieMethod;
        public bool ScaledApplied;
        public Vector3 TargetPos;
        public float TargetRot;
        public Animator? Animator;
        public int LastSyncedStateHash;
        public bool ClientAiDisabled;
    }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private readonly Dictionary<uint, TrackedBoss> _bosses = new();
    private double _lastScan;
    private double _lastSend;
    private bool _applyingRemote;

    public BossAuthorityLedger Ledger { get; } = new();
    public int TrackedBossCount => _bosses.Count;
    public int DiscoveredSaBossTypes { get; private set; }

    public BossSyncController(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    public void Bind(CoopSession session)
    {
        _session = session;
        _bosses.Clear();
        Ledger.Clear();
    }

    public void RegisterDynamicSaBossPatches(HarmonyPatchRegistry registry)
    {
        // Under Unity 6 Mono, we can cleanly patch OnTakeDamage & OnDie on every concrete SABossBase subclass!
        var asm = typeof(SABossBase).Assembly;
        var dmgPrefix = new HarmonyMethod(typeof(BossSyncController), nameof(SaBossTakeDamagePrefix));
        var diePostfix = new HarmonyMethod(typeof(BossSyncController), nameof(SaBossOnDiePostfix));

        var patchedKeys = new HashSet<(Type?, int)>();
        foreach (var type in asm.GetTypes())
        {
            if (type.IsAbstract || !typeof(SABossBase).IsAssignableFrom(type)) continue;
            DiscoveredSaBossTypes++;

            var dmg = type.GetMethod("OnTakeDamage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new[] { typeof(AttackData), typeof(DefenseData) }, null);
            var declaredDmg = dmg?.DeclaringType?.GetMethod("OnTakeDamage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                null, new[] { typeof(AttackData), typeof(DefenseData) }, null) ?? dmg;
            if (declaredDmg != null && patchedKeys.Add((declaredDmg.DeclaringType, declaredDmg.MetadataToken)))
                registry.ApplyDynamicPatch("Boss.SA", declaredDmg, prefix: dmgPrefix);

            var die = type.GetMethod("OnDie", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null);
            var declaredDie = die?.DeclaringType?.GetMethod("OnDie", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                null, Type.EmptyTypes, null) ?? die;
            if (declaredDie != null && patchedKeys.Add((declaredDie.DeclaringType, declaredDie.MetadataToken)))
                registry.ApplyDynamicPatch("Boss.SA", declaredDie, postfix: diePostfix);
        }
        _log.LogInfo($"[BossSync] Discovered {DiscoveredSaBossTypes} concrete SABossBase controllers.");
    }

    public void Tick(double now, float dt)
    {
        if (_session == null || !_session.IsConnected) return;

        if (now - _lastScan >= 0.5)
        {
            _lastScan = now;
            ScanBosses();
        }

        if (_session.Role == SessionRole.Host && now - _lastSend >= 0.1)
        {
            _lastSend = now;
            BroadcastBossSnapshots();
        }
        else if (_session.Role == SessionRole.Client)
        {
            foreach (var tb in _bosses.Values)
            {
                if (tb.Component == null) continue;
                if (!tb.ClientAiDisabled)
                {
                    tb.ClientAiDisabled = true;
                    try
                    {
                        var bt = tb.Component.GetComponent<BehaviorDesigner.Runtime.BehaviorTree>();
                        if (bt != null) bt.DisableBehavior();
                    }
                    catch { }
                }
                tb.Component.transform.position = Vector3.Lerp(tb.Component.transform.position, tb.TargetPos, Mathf.Clamp01(dt * 14f));
                tb.Component.transform.rotation = Quaternion.Slerp(tb.Component.transform.rotation, Quaternion.Euler(0f, 0f, tb.TargetRot), Mathf.Clamp01(dt * 14f));
            }
        }
    }

    private void ScanBosses()
    {
        if (_session == null) return;
        foreach (var classic in UnityEngine.Object.FindObjectsByType<BossControllerBase>(FindObjectsSortMode.None))
            TrackBoss(classic, isClassic: true);
        foreach (var sa in UnityEngine.Object.FindObjectsByType<SABossBase>(FindObjectsSortMode.None))
            TrackBoss(sa, isClassic: false);
    }

    private void TrackBoss(MonoBehaviour comp, bool isClassic)
    {
        if (comp == null || !comp.gameObject.activeInHierarchy || _session == null) return;
        uint id = DeterministicId.Hash32($"boss|{comp.GetType().Name}|{comp.gameObject.name}");
        if (_bosses.ContainsKey(id)) return;

        var type = comp.GetType();
        var tb = new TrackedBoss
        {
            BossId = id,
            Component = comp,
            IsClassic = isClassic,
            HpProp = type.GetProperty("CurrentBossHP") ?? type.GetProperty("CurrentHP"),
            CurrentHpField = FindFieldInHierarchy(type, "_currentHp"),
            MaxHpField = FindFieldInHierarchy(type, "_maxHp"),
            OnTakeDamageMethod = type.GetMethod("OnTakeDamage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(AttackData), typeof(DefenseData) }, null),
            OnDieMethod = type.GetMethod("OnDie", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null),
            TargetPos = comp.transform.position,
            TargetRot = comp.transform.eulerAngles.z,
            Animator = comp.GetComponentInChildren<Animator>()
        };

        // Apply multiplayer HP scaling on Host
        if (_session.Role == SessionRole.Host && !tb.ScaledApplied)
        {
            float baseMax = ReadMaxHp(tb);
            var rec = Ledger.Register(id, type.Name, baseMax, _session.Peers.Count, _session.Settings.BossHpScalePerExtraPlayer);
            WriteHp(tb, rec.CurrentHp, rec.ScaledMaxHp);
            tb.ScaledApplied = true;
            _log.LogInfo($"[BossSync] Tracked {type.Name} (id={id:X8}) baseHP={baseMax} -> scaledHP={rec.ScaledMaxHp} for {_session.Peers.Count} players.");
        }
        _bosses[id] = tb;
    }

    private void BroadcastBossSnapshots()
    {
        if (_session == null) return;
        foreach (var tb in _bosses.Values)
        {
            if (tb.Component == null) continue;
            float hp = ReadHp(tb);
            float maxHp = ReadMaxHp(tb);
            var pos = tb.Component.transform.position;
            int animHash = 0;
            var anim = tb.Component.GetComponentInChildren<Animator>();
            if (anim != null && anim.isActiveAndEnabled && anim.layerCount > 0)
                animHash = anim.GetCurrentAnimatorStateInfo(0).shortNameHash;
            _session.BroadcastAll(new BossSnapshotPacket
            {
                SceneEpoch = _session.SceneEpoch,
                BossId = tb.BossId,
                BossTypeName = tb.Component.GetType().Name,
                X = pos.x,
                Y = pos.y,
                RotationDeg = tb.Component.transform.eulerAngles.z,
                Hp = hp,
                MaxHp = maxHp,
                StateHash = animHash,
                IsDead = hp <= 0f
            }, DeliveryChannel.Unreliable);
        }
    }

    public bool AllowOrForwardDamage(MonoBehaviour boss, AttackData attack)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || boss == null)
            return true;

        uint id = DeterministicId.Hash32($"boss|{boss.GetType().Name}|{boss.gameObject.name}");
        if (_session.Role == SessionRole.Host)
            return true;

        float dmg = attack.damage;
        _session.SendTo(PeerId.Host, new BossDamageRequestPacket
        {
            SceneEpoch = _session.SceneEpoch,
            BossId = id,
            Damage = dmg,
            AttackType = (int)attack.attackType
        }, DeliveryChannel.ReliableOrdered);
        return false;
    }

    public bool AllowClientClassicBossHpWrite()
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Role == SessionRole.Host)
            return true;
        return false;
    }

    public void NotifyHostBossDied(MonoBehaviour boss)
    {
        if (_session == null || _session.Role != SessionRole.Host || !_session.IsConnected || boss == null)
            return;
        uint id = DeterministicId.Hash32($"boss|{boss.GetType().Name}|{boss.gameObject.name}");
        _session.BroadcastAll(new BossEventPacket
        {
            SceneEpoch = _session.SceneEpoch,
            BossId = id,
            EventKind = 2
        }, DeliveryChannel.ReliableOrdered);
    }

    public void HandlePacket(PeerId from, INetPacket pkt)
    {
        if (_session == null) return;
        switch (pkt)
        {
            case BossDamageRequestPacket dmg when _session.Role == SessionRole.Host:
                if (_bosses.TryGetValue(dmg.BossId, out var hb) && hb.Component != null)
                {
                    _applyingRemote = true;
                    try
                    {
                        float cur = ReadHp(hb);
                        float next = Mathf.Max(0f, cur - dmg.Damage);
                        if (hb.OnTakeDamageMethod != null)
                        {
                            try
                            {
                                var atk = new AttackData { damage = Mathf.Max(1, Mathf.RoundToInt(dmg.Damage)), attackType = (AttackType)dmg.AttackType };
                                hb.OnTakeDamageMethod.Invoke(hb.Component, new object[] { atk, default(DefenseData) });
                            }
                            catch
                            {
                                WriteHp(hb, next, ReadMaxHp(hb));
                                if (next <= 0f) hb.OnDieMethod?.Invoke(hb.Component, null);
                            }
                        }
                        else
                        {
                            WriteHp(hb, next, ReadMaxHp(hb));
                            if (next <= 0f) hb.OnDieMethod?.Invoke(hb.Component, null);
                        }
                    }
                    finally { _applyingRemote = false; }
                }
                break;

            case BossSnapshotPacket snap when _session.Role == SessionRole.Client:
                if (_bosses.TryGetValue(snap.BossId, out var cb) && cb.Component != null)
                {
                    cb.TargetPos = new Vector3(snap.X, snap.Y, cb.Component.transform.position.z);
                    cb.TargetRot = snap.RotationDeg;
                    if (snap.StateHash != 0 && cb.Animator != null && cb.Animator.isActiveAndEnabled && snap.StateHash != cb.LastSyncedStateHash)
                    {
                        cb.LastSyncedStateHash = snap.StateHash;
                        try
                        {
                            if (cb.Animator.HasState(0, snap.StateHash))
                                cb.Animator.CrossFade(snap.StateHash, 0.08f, 0);
                        }
                        catch { }
                    }
                    _applyingRemote = true;
                    try { WriteHp(cb, snap.Hp, snap.MaxHp); }
                    finally { _applyingRemote = false; }
                }
                break;

            case BossEventPacket ev when _session.Role == SessionRole.Client:
                if (ev.EventKind == 2 && _bosses.TryGetValue(ev.BossId, out var db) && db.Component != null)
                {
                    _applyingRemote = true;
                    try
                    {
                        WriteHp(db, 0f, ReadMaxHp(db));
                        db.OnDieMethod?.Invoke(db.Component, null);
                    }
                    finally { _applyingRemote = false; }
                }
                break;
        }
    }

    private static float ReadHp(TrackedBoss tb)
    {
        if (tb.IsClassic && tb.Component is BossControllerBase b) return b.CurrentBossHP;
        if (tb.CurrentHpField != null) return Convert.ToSingle(tb.CurrentHpField.GetValue(tb.Component));
        return tb.HpProp != null ? Convert.ToSingle(tb.HpProp.GetValue(tb.Component)) : 100f;
    }

    private static float ReadMaxHp(TrackedBoss tb)
    {
        if (tb.IsClassic && tb.Component is BossControllerBase b) return b.bossMaxHP;
        if (tb.MaxHpField != null) return Convert.ToSingle(tb.MaxHpField.GetValue(tb.Component));
        return 100f;
    }

    private static void WriteHp(TrackedBoss tb, float hp, float maxHp)
    {
        if (tb.IsClassic && tb.Component is BossControllerBase b)
        {
            b.bossMaxHP = Mathf.Max(1, Mathf.RoundToInt(maxHp));
            b.CurrentBossHP = Mathf.Max(0, Mathf.RoundToInt(hp));
            return;
        }
        tb.MaxHpField?.SetValue(tb.Component, maxHp);
        tb.CurrentHpField?.SetValue(tb.Component, hp);
    }

    private static FieldInfo? FindFieldInHierarchy(Type type, string name)
    {
        var cur = type;
        while (cur != null)
        {
            var f = cur.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (f != null) return f;
            cur = cur.BaseType;
        }
        return null;
    }

    private static bool SaBossTakeDamagePrefix(MonoBehaviour __instance, AttackData attackData) =>
        Instance?.AllowOrForwardDamage(__instance, attackData) ?? true;

    private static void SaBossOnDiePostfix(MonoBehaviour __instance) =>
        Instance?.NotifyHostBossDied(__instance);
}

[HarmonyPatch(typeof(BossControllerBase), nameof(BossControllerBase.OnTakeDamage))]
internal static class ClassicBossDamagePatch
{
    private static bool Prefix(BossControllerBase __instance, AttackData attackData) =>
        BossSyncController.Instance?.AllowOrForwardDamage(__instance, attackData) ?? true;
}

[HarmonyPatch(typeof(BossControllerBase), nameof(BossControllerBase.OnDie))]
internal static class ClassicBossDiePatch
{
    private static void Postfix(BossControllerBase __instance) =>
        BossSyncController.Instance?.NotifyHostBossDied(__instance);
}

[HarmonyPatch(typeof(BossControllerBase), nameof(BossControllerBase.CurrentBossHP), MethodType.Setter)]
internal static class ClassicBossHpGuardPatch
{
    private static bool Prefix() =>
        BossSyncController.Instance?.AllowClientClassicBossHpWrite() ?? true;
}
