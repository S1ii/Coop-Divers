using System.Collections.Generic;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using CoopDivers.Core.World;
using HarmonyLib;
using SushiBar.Customer;
using UnityEngine;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Host-authoritative Bancho Sushi Bar synchronizer covering shift phases (Open / LastSpurt / Closed),
/// SushiBarOrderQueue dish tracking, customer seat sync, multi-waiter serving/drink/table-clean locks.
/// </summary>
public sealed class SushiBarSyncController
{
    public static SushiBarSyncController? Instance { get; private set; }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private double _lastStateBroadcast;
    private bool _applyingRemote;
    private byte _shiftPhase;

    public SushiBarLedger Ledger { get; } = new();
    public byte ShiftPhase => _shiftPhase;

    public SushiBarSyncController(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    public void Bind(CoopSession session)
    {
        _session = session;
        Ledger.ResetShift();
        _shiftPhase = 0;
    }

    public void OnPeerLeft(PeerId peer) => Ledger.ReleasePeerLocks(peer);

    public void Tick(double now)
    {
        if (_session == null || !_session.IsConnected || _session.Role != SessionRole.Host) return;
        if (!Singleton<SushiBarManager>.hasInstance) return;

        if (now - _lastStateBroadcast >= 0.25)
        {
            _lastStateBroadcast = now;
            try
            {
                if (SushiBarContext.Operation != null)
                    Ledger.WasabiAmount = SushiBarContext.Operation.NowWasabiCount(SushiBar.Place.Main);
            }
            catch { }
            BroadcastHostSeats();
        }
    }

    public void NotifyHostShiftPhase(byte phase)
    {
        _shiftPhase = phase;
        if (phase == 1) Ledger.ResetShift();
        if (_session == null || !_session.IsConnected || _session.Role != SessionRole.Host) return;
        _session.BroadcastAll(new SushiShiftStatePacket
        {
            Phase = phase,
            WasabiAmount = Ledger.WasabiAmount,
            TotalRevenue = Ledger.TotalRevenue,
            ServedCount = Ledger.ServedCount
        }, DeliveryChannel.ReliableOrdered);
        _log.LogInfo($"[SushiSync] Host shift phase -> {phase}");
    }

    public void OnOrderAddedToQueue(int recipeId)
    {
        if (_session == null || !_session.IsConnected || _session.Role != SessionRole.Host || recipeId <= 0)
            return;
        var dish = Ledger.EnqueueReadyDish(recipeId);
        _session.BroadcastAll(new SushiOrderQueuePacket
        {
            Orders = new[]
            {
                new SushiOrderItem
                {
                    OrderInstanceId = dish.OrderInstanceId,
                    RecipeId = dish.RecipeId,
                    Status = 2,
                    ClaimedByPeerId = 0
                }
            }
        }, DeliveryChannel.ReliableOrdered);
    }

    private void BroadcastHostSeats()
    {
        if (_session == null) return;
        var customers = UnityEngine.Object.FindObjectsByType<SushiBarCustomer>(FindObjectsSortMode.None);
        if (customers.Length == 0) return;

        var list = new List<SushiCustomerEntry>(customers.Length);
        foreach (var c in customers)
        {
            if (c == null || c.SeatNumber < 0) continue;
            int tid = c.Entity != null ? c.Entity.TID : 0;
            list.Add(new SushiCustomerEntry
            {
                SeatNumber = c.SeatNumber,
                CustomerTid = tid,
                State = (byte)c.CurrentState,
                OrderedRecipeId = c.LastOrderedRecipeID,
                OrderedDrinkQte = c.IsDrinkOrderWaiting ? 1 : 0,
                ServingPeerId = 0,
                HasTrash = false
            });
            Ledger.UpsertSeat(c.SeatNumber, tid, c.LastOrderedRecipeID, c.IsDrinkOrderWaiting, false);
        }

        if (list.Count > 0)
            _session.BroadcastAll(new SushiCustomerBatchPacket { Seats = list.ToArray() }, DeliveryChannel.Unreliable);
    }

    public bool OnCustomerServed(SushiBarCustomer customer, bool isDrink)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || customer == null)
            return true;

        byte actionKind = isDrink ? (byte)3 : (byte)1;
        if (_session.Role == SessionRole.Host)
        {
            _session.BroadcastAll(new SushiActionResultPacket
            {
                ActorPeerId = PeerId.Host.Value,
                ActionKind = actionKind,
                SeatNumber = customer.SeatNumber,
                Approved = true
            }, DeliveryChannel.ReliableOrdered);
            return true;
        }

        _session.SendTo(PeerId.Host, new SushiActionRequestPacket
        {
            ActionKind = actionKind,
            SeatNumber = customer.SeatNumber
        }, DeliveryChannel.ReliableOrdered);
        return false;
    }

    public void OnTableTrashChanged(SushiBarTable table, bool enable)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Role != SessionRole.Host || table == null)
            return;
        int seatId = table.GetInstanceID() & 0xFFFF;
        _session.BroadcastAll(new SushiActionResultPacket
        {
            ActorPeerId = PeerId.Host.Value,
            ActionKind = enable ? (byte)6 : (byte)4,
            SeatNumber = seatId,
            Approved = true
        }, DeliveryChannel.ReliableOrdered);
    }

    public void OnCustomerOrdered(SushiBarCustomer customer, int recipeId)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Role != SessionRole.Host || customer == null)
            return;
        Ledger.UpsertSeat(customer.SeatNumber, customer.Entity != null ? customer.Entity.TID : 0, recipeId, customer.IsDrinkOrderWaiting, false);
    }

    public bool OnTableCleaned(SushiBarTable table)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || table == null)
            return true;

        int seatId = table.GetInstanceID() & 0xFFFF;
        if (_session.Role == SessionRole.Host)
        {
            _session.BroadcastAll(new SushiActionResultPacket
            {
                ActorPeerId = PeerId.Host.Value,
                ActionKind = 4,
                SeatNumber = seatId,
                Approved = true
            }, DeliveryChannel.ReliableOrdered);
            return true;
        }

        _session.SendTo(PeerId.Host, new SushiActionRequestPacket
        {
            ActionKind = 4,
            SeatNumber = seatId
        }, DeliveryChannel.ReliableOrdered);
        return false;
    }

    public void HandlePacket(PeerId from, INetPacket pkt)
    {
        if (_session == null) return;
        switch (pkt)
        {
            case SushiShiftStatePacket shift when _session.Role == SessionRole.Client:
                _shiftPhase = shift.Phase;
                Ledger.WasabiAmount = shift.WasabiAmount;
                break;

            case SushiActionRequestPacket req when _session.Role == SessionRole.Host:
                bool ok = req.ActionKind switch
                {
                    0 => Ledger.TryClaimDish(req.OrderInstanceId, from),
                    1 or 3 or 4 => Ledger.TryLockSeatAction(req.SeatNumber, from),
                    5 => Ledger.TryLockWasabi(from),
                    _ => true
                };
                _session.BroadcastAll(new SushiActionResultPacket
                {
                    ActorPeerId = from.Value,
                    ActionKind = req.ActionKind,
                    OrderInstanceId = req.OrderInstanceId,
                    SeatNumber = req.SeatNumber,
                    Approved = ok
                }, DeliveryChannel.ReliableOrdered);

                if (ok && (req.ActionKind == 1 || req.ActionKind == 3))
                    ApplyServeForSeat(req.SeatNumber, isDrink: req.ActionKind == 3);
                else if (ok && req.ActionKind == 4)
                    ApplyTableState(req.SeatNumber, trashEnable: false);
                break;

            case SushiActionResultPacket res when _session.Role == SessionRole.Client:
                if (res.Approved && (res.ActionKind == 1 || res.ActionKind == 3))
                    ApplyServeForSeat(res.SeatNumber, isDrink: res.ActionKind == 3);
                else if (res.Approved && (res.ActionKind == 4 || res.ActionKind == 6))
                    ApplyTableState(res.SeatNumber, trashEnable: res.ActionKind == 6);
                break;
        }
    }

    private void ApplyTableState(int seatId, bool trashEnable)
    {
        foreach (var table in UnityEngine.Object.FindObjectsByType<SushiBarTable>(FindObjectsSortMode.None))
        {
            if (table != null && (table.GetInstanceID() & 0xFFFF) == seatId)
            {
                _applyingRemote = true;
                try
                {
                    if (trashEnable) table.SetTrash(true);
                    else table.Clean();
                }
                finally { _applyingRemote = false; }
                break;
            }
        }
    }

    private void ApplyServeForSeat(int seatNumber, bool isDrink)
    {
        if (!Singleton<SushiBarManager>.hasInstance || Singleton<SushiBarManager>.Instance.dave == null) return;
        var dave = Singleton<SushiBarManager>.Instance.dave;
        foreach (var c in UnityEngine.Object.FindObjectsByType<SushiBarCustomer>(FindObjectsSortMode.None))
        {
            if (c != null && c.SeatNumber == seatNumber)
            {
                _applyingRemote = true;
                try
                {
                    if (isDrink) c.ServedDrink(dave, null);
                    else c.Served(dave);
                }
                finally { _applyingRemote = false; }
                break;
            }
        }
    }
}

[HarmonyPatch(typeof(SushiBarManager), nameof(SushiBarManager.OnEventSushiBarOpened))]
internal static class SushiBarOpenedSyncPatch
{
    private static void Postfix() => SushiBarSyncController.Instance?.NotifyHostShiftPhase(1);
}

[HarmonyPatch(typeof(SushiBarManager), nameof(SushiBarManager.OnEnterEveningLastSpurt))]
internal static class SushiBarLastSpurtSyncPatch
{
    private static void Postfix() => SushiBarSyncController.Instance?.NotifyHostShiftPhase(2);
}

[HarmonyPatch(typeof(SushiBarManager), "OnFinishEveningTime")]
internal static class SushiBarFinishSyncPatch
{
    private static void Postfix() => SushiBarSyncController.Instance?.NotifyHostShiftPhase(3);
}

[HarmonyPatch(typeof(SushiBarOrderQueue), nameof(SushiBarOrderQueue.AddOrder), new[] { typeof(int) })]
internal static class SushiOrderQueueAddPatch
{
    private static void Postfix(int recipeID) => SushiBarSyncController.Instance?.OnOrderAddedToQueue(recipeID);
}

[HarmonyPatch(typeof(SushiBarCustomer), nameof(SushiBarCustomer.Served))]
internal static class SushiCustomerServedPatch
{
    private static bool Prefix(SushiBarCustomer __instance) =>
        SushiBarSyncController.Instance?.OnCustomerServed(__instance, isDrink: false) ?? true;
}

[HarmonyPatch(typeof(SushiBarCustomer), nameof(SushiBarCustomer.ServedDrink))]
internal static class SushiCustomerServedDrinkPatch
{
    private static bool Prefix(SushiBarCustomer __instance) =>
        SushiBarSyncController.Instance?.OnCustomerServed(__instance, isDrink: true) ?? true;
}

[HarmonyPatch(typeof(SushiBarTable), nameof(SushiBarTable.Clean))]
internal static class SushiTableCleanPatch
{
    private static bool Prefix(SushiBarTable __instance) =>
        SushiBarSyncController.Instance?.OnTableCleaned(__instance) ?? true;
}

[HarmonyPatch(typeof(SushiBarTable), nameof(SushiBarTable.SetTrash))]
internal static class SushiTableTrashSyncPatch
{
    private static void Postfix(SushiBarTable __instance, bool enable) =>
        SushiBarSyncController.Instance?.OnTableTrashChanged(__instance, enable);
}

[HarmonyPatch(typeof(SushiBarCustomer), nameof(SushiBarCustomer.OnEventOrderSucceed))]
internal static class SushiCustomerOrderSyncPatch
{
    private static void Postfix(SushiBarCustomer __instance, int recipeID) =>
        SushiBarSyncController.Instance?.OnCustomerOrdered(__instance, recipeID);
}
