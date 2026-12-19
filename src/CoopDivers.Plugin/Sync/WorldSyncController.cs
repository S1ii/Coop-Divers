using System.Collections.Generic;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using CoopDivers.Core.World;
using HarmonyLib;
using Interaction.Escape;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Unified world-object &amp; IInteractionObject synchronizer (pickups, escape pods, mirrors,
/// and puzzle states) backed by WorldInteractionLedger.
/// </summary>
public sealed class WorldSyncController
{
    public static WorldSyncController? Instance { get; private set; }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private readonly Dictionary<uint, PickupInstanceItem> _trackedPickups = new();
    private readonly Dictionary<uint, PuzzleStateSaveObject> _trackedPuzzles = new();
    private readonly Dictionary<uint, BreakableLootObject> _trackedBreakables = new();
    private readonly Dictionary<uint, InteractionGimmick_Mining> _trackedMining = new();
    private bool _applyingRemote;

    public WorldInteractionLedger Ledger { get; } = new();

    public WorldSyncController(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    public void Bind(CoopSession session)
    {
        _session = session;
        Ledger.Reset();
        _trackedPickups.Clear();
        _trackedPuzzles.Clear();
        _trackedBreakables.Clear();
        _trackedMining.Clear();
    }

    public void OnSceneReset()
    {
        Ledger.Reset();
        _trackedPickups.Clear();
        _trackedPuzzles.Clear();
        _trackedBreakables.Clear();
        _trackedMining.Clear();
    }

    public void OnPeerLeft(PeerId peer) => Ledger.ReleaseAllForPeer(peer);

    public static uint ComputeObjectId(Component comp)
    {
        if (comp == null) return 0;
        var scene = comp.gameObject.scene.name ?? SceneManager.GetActiveScene().name ?? string.Empty;
        var pos = comp.transform.position;
        return DeterministicId.FromObject(scene, GetHierarchyPath(comp.transform), pos.x, pos.y);
    }

    private static string GetHierarchyPath(Transform t)
    {
        var stack = new Stack<string>();
        var cur = t;
        int depth = 0;
        while (cur != null && depth++ < 8)
        {
            stack.Push(cur.name);
            cur = cur.parent;
        }
        return string.Join("/", stack);
    }

    public bool AllowOrSyncPickupInteract(PickupInstanceItem item)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || item == null)
            return true;

        uint id = ComputeObjectId(item);
        _trackedPickups[id] = item;

        if (_session.Role == SessionRole.Host)
        {
            if (!Ledger.TryClaimAndConsume(id, PeerId.Host, oneShot: true))
                return false;
            _session.BroadcastAll(new WorldInteractionResultPacket
            {
                SceneEpoch = _session.SceneEpoch,
                ObjectId = id,
                GrantedPeerId = PeerId.Host.Value,
                Approved = true,
                Consumed = true
            }, DeliveryChannel.ReliableOrdered);
            return true;
        }

        _session.SendTo(PeerId.Host, new WorldInteractionRequestPacket
        {
            SceneEpoch = _session.SceneEpoch,
            ObjectId = id,
            Kind = 0
        }, DeliveryChannel.ReliableOrdered);
        return false;
    }

    public void NotifyPuzzleSaved(PuzzleStateSaveObject puzzle, bool solved)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || puzzle == null) return;
        uint id = ComputeObjectId(puzzle);
        _trackedPuzzles[id] = puzzle;
        var pkt = new WorldObjectStatePacket
        {
            SceneEpoch = _session.SceneEpoch,
            ObjectId = id,
            StateValue = solved ? 1 : 0,
            Active = solved
        };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public void NotifyBreakableDestroyed(BreakableLootObject obj)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || obj == null) return;
        uint id = ComputeObjectId(obj);
        _trackedBreakables[id] = obj;
        var pkt = new WorldObjectStatePacket
        {
            SceneEpoch = _session.SceneEpoch,
            ObjectId = id,
            StateValue = 2,
            Active = false
        };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public void NotifyMiningCompleted(InteractionGimmick_Mining node)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || node == null) return;
        uint id = ComputeObjectId(node);
        _trackedMining[id] = node;
        var pkt = new WorldObjectStatePacket
        {
            SceneEpoch = _session.SceneEpoch,
            ObjectId = id,
            StateValue = 3,
            Active = false
        };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public bool AllowEscapeInteract(string kind, Component comp)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Peers.Count <= 1)
            return true;

        // Route Escape Pods & Escape Mirrors through the exact same symmetric party ready-check
        // and dialogue-active lock as Boat return so Client can NEVER abandon Host mid-dialogue!
        return SceneSyncController.Instance?.AllowOrSyncReturnToLobby(isPlayerDead: false) ?? true;
    }

    public void NotifyEscapeTriggered(string kind, Component comp)
    {
        if (_session == null || !_session.IsConnected) return;
        uint id = ComputeObjectId(comp);
        string myName = _session.Peers.TryGetValue(_session.LocalPeerId, out var me) ? me.Name : "Diver";
        string via = kind == "EscapeMirror"
            ? UI.NativeCoopTheme.L("зеркало", "Mirror")
            : UI.NativeCoopTheme.L("спасательную капсулу", "Escape Pod");

        if (_session.Role == SessionRole.Host)
        {
            _session.BroadcastAll(new WorldObjectStatePacket
            {
                SceneEpoch = _session.SceneEpoch,
                ObjectId = id,
                StateValue = 1,
                Active = false
            }, DeliveryChannel.ReliableOrdered);
            _session.SendChat(UI.NativeCoopTheme.L(
                $"{myName} активировал {via} — возвращаемся на лодку!",
                $"{myName} activated {via} — extracting party to Boat!"));
        }
    }

    public void HandlePacket(PeerId from, INetPacket pkt)
    {
        if (_session == null) return;
        switch (pkt)
        {
            case WorldInteractionRequestPacket req when _session.Role == SessionRole.Host:
                bool approved = Ledger.TryClaimAndConsume(req.ObjectId, from, oneShot: true);
                var res = new WorldInteractionResultPacket
                {
                    SceneEpoch = req.SceneEpoch,
                    ObjectId = req.ObjectId,
                    GrantedPeerId = from.Value,
                    Approved = approved,
                    Consumed = approved
                };
                _session.BroadcastAll(res, DeliveryChannel.ReliableOrdered);
                if (approved)
                {
                    var hostItem = FindPickupById(req.ObjectId);
                    if (hostItem != null)
                    {
                        _applyingRemote = true;
                        try { hostItem.DestroyItem(); }
                        finally { _applyingRemote = false; }
                    }
                }
                break;

            case WorldInteractionResultPacket result when _session.Role == SessionRole.Client:
                if (result.Consumed)
                {
                    var item = FindPickupById(result.ObjectId);
                    if (item != null)
                    {
                        _applyingRemote = true;
                        try
                        {
                            if (result.Approved && result.GrantedPeerId == _session.LocalPeerId.Value &&
                                Singleton<InGameManager>.hasInstance && Singleton<InGameManager>.Instance.playerCharacter != null)
                                item.SuccessInteract(Singleton<InGameManager>.Instance.playerCharacter);
                            else
                                item.DestroyItem();
                        }
                        finally { _applyingRemote = false; }
                    }
                }
                break;

            case WorldObjectStatePacket st:
                if (_session.Role == SessionRole.Host)
                    _session.BroadcastExcept(from, st, DeliveryChannel.ReliableOrdered);
                if (st.StateValue == 2)
                {
                    if (!_trackedBreakables.TryGetValue(st.ObjectId, out var brk) || brk == null)
                    {
                        foreach (var cand in UnityEngine.Object.FindObjectsByType<BreakableLootObject>(FindObjectsSortMode.None))
                        {
                            if (cand != null && ComputeObjectId(cand) == st.ObjectId)
                            {
                                brk = cand;
                                _trackedBreakables[st.ObjectId] = cand;
                                break;
                            }
                        }
                    }
                    if (brk != null)
                    {
                        _applyingRemote = true;
                        try { brk.OnDie(); }
                        finally { _applyingRemote = false; }
                    }
                }
                else if (st.StateValue == 3)
                {
                    if (!_trackedMining.TryGetValue(st.ObjectId, out var mn) || mn == null)
                    {
                        foreach (var cand in UnityEngine.Object.FindObjectsByType<InteractionGimmick_Mining>(FindObjectsSortMode.None))
                        {
                            if (cand != null && ComputeObjectId(cand) == st.ObjectId)
                            {
                                mn = cand;
                                _trackedMining[st.ObjectId] = cand;
                                break;
                            }
                        }
                    }
                    if (mn != null)
                    {
                        _applyingRemote = true;
                        try { mn.OnDie(); }
                        finally { _applyingRemote = false; }
                    }
                }
                else if (_trackedPuzzles.TryGetValue(st.ObjectId, out var p) && p != null)
                {
                    _applyingRemote = true;
                    try { p.Save(st.StateValue != 0); }
                    finally { _applyingRemote = false; }
                }
                break;
        }
    }

    private PickupInstanceItem? FindPickupById(uint objectId)
    {
        if (_trackedPickups.TryGetValue(objectId, out var cached) && cached != null)
            return cached;
        foreach (var cand in UnityEngine.Object.FindObjectsByType<PickupInstanceItem>(FindObjectsSortMode.None))
        {
            if (cand != null && ComputeObjectId(cand) == objectId)
            {
                _trackedPickups[objectId] = cand;
                return cand;
            }
        }
        return null;
    }
}

[HarmonyPatch(typeof(PickupInstanceItem), nameof(PickupInstanceItem.SuccessInteract))]
internal static class PickupInteractSyncPatch
{
    private static bool Prefix(PickupInstanceItem __instance) =>
        WorldSyncController.Instance?.AllowOrSyncPickupInteract(__instance) ?? true;
}

[HarmonyPatch(typeof(EscapePodZone), nameof(EscapePodZone.SuccessInteract))]
internal static class EscapePodSyncPatch
{
    private static bool Prefix(EscapePodZone __instance) =>
        WorldSyncController.Instance?.AllowEscapeInteract("EscapePod", __instance) ?? true;

    private static void Postfix(EscapePodZone __instance) =>
        WorldSyncController.Instance?.NotifyEscapeTriggered("EscapePod", __instance);
}

[HarmonyPatch(typeof(EscapeMirror), nameof(EscapeMirror.SuccessInteract))]
internal static class EscapeMirrorSyncPatch
{
    private static bool Prefix(EscapeMirror __instance) =>
        WorldSyncController.Instance?.AllowEscapeInteract("EscapeMirror", __instance) ?? true;

    private static void Postfix(EscapeMirror __instance) =>
        WorldSyncController.Instance?.NotifyEscapeTriggered("EscapeMirror", __instance);
}

[HarmonyPatch(typeof(PuzzleStateSaveObject), nameof(PuzzleStateSaveObject.Save))]
internal static class PuzzleSaveSyncPatch
{
    private static void Postfix(PuzzleStateSaveObject __instance, bool solve) =>
        WorldSyncController.Instance?.NotifyPuzzleSaved(__instance, solve);
}

[HarmonyPatch(typeof(BreakableLootObject), nameof(BreakableLootObject.OnDie))]
internal static class BreakableLootDieSyncPatch
{
    private static void Postfix(BreakableLootObject __instance) =>
        WorldSyncController.Instance?.NotifyBreakableDestroyed(__instance);
}

[HarmonyPatch(typeof(InteractionGimmick_Mining), nameof(InteractionGimmick_Mining.OnSuccess))]
internal static class MiningSuccessSyncPatch
{
    private static void Postfix(InteractionGimmick_Mining __instance) =>
        WorldSyncController.Instance?.NotifyMiningCompleted(__instance);
}
