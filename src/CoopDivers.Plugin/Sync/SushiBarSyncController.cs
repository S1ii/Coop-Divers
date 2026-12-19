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

    public bool AllowClientRandomCustomerSpawn()
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Role == SessionRole.Host)
            return true;
        // Clients spawn Host's exact customers at Host's exact seats via ForceVisitCustomer()
        return false;
    }

    public void OnLocalMenuChanged(int slotId, int recipeId, SushiBar.Place place, int amount, bool isRemove)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected) return;
        var pkt = new SushiMenuSyncPacket
        {
            SlotId = slotId,
            RecipeId = recipeId,
            Place = (int)place,
            Amount = amount,
            IsRemove = isRemove
        };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public void OnWasabiRefilled()
    {
        if (_applyingRemote || _session == null || !_session.IsConnected) return;
        if (_session.Role == SessionRole.Host)
        {
            _session.BroadcastAll(new SushiActionResultPacket
            {
                ActorPeerId = PeerId.Host.Value,
                ActionKind = 5,
                Approved = true
            }, DeliveryChannel.ReliableOrdered);
        }
        else
        {
            _session.SendTo(PeerId.Host, new SushiActionRequestPacket { ActionKind = 5 }, DeliveryChannel.ReliableOrdered);
        }
    }

    public void OnOrderRemovedFromQueue(int recipeId)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || recipeId <= 0) return;
        if (_session.Role == SessionRole.Host)
        {
            _session.BroadcastAll(new SushiActionResultPacket
            {
                ActorPeerId = PeerId.Host.Value,
                ActionKind = 0,
                OrderInstanceId = (uint)recipeId,
                Approved = true
            }, DeliveryChannel.ReliableOrdered);
        }
        else
        {
            _session.SendTo(PeerId.Host, new SushiActionRequestPacket
            {
                ActionKind = 0,
                OrderInstanceId = (uint)recipeId
            }, DeliveryChannel.ReliableOrdered);
        }
    }

    private static int ComputeTableKey(SushiBarTable table)
    {
        // Deterministic spatial key shared identically between Host & Client (never Unity InstanceID!)
        var p = table.transform.position;
        return Mathf.RoundToInt(p.x * 10f) * 1000 + Mathf.RoundToInt(p.y * 10f);
    }

    public void OnTableTrashChanged(SushiBarTable table, bool enable)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Role != SessionRole.Host || table == null)
            return;
        int seatId = ComputeTableKey(table);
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

        int seatId = ComputeTableKey(table);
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
                try
                {
                    if (SushiBarContext.Operation != null && shift.WasabiAmount >= 0)
                        SushiBarContext.Operation.UpdateWasabiCount(SushiBar.Place.Main, Mathf.RoundToInt(shift.WasabiAmount));
                }
                catch { }
                break;

            case SushiCustomerBatchPacket batch when _session.Role == SessionRole.Client:
                ApplyClientCustomerBatch(batch);
                break;

            case SushiMenuSyncPacket menu:
                ApplyRemoteMenuChange(menu);
                if (_session.Role == SessionRole.Host)
                    _session.BroadcastExcept(from, menu, DeliveryChannel.ReliableOrdered);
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
                else if (ok && req.ActionKind == 5)
                    ApplyWasabiRefill();
                break;

            case SushiActionResultPacket res when _session.Role == SessionRole.Client:
                if (res.Approved && (res.ActionKind == 1 || res.ActionKind == 3))
                    ApplyServeForSeat(res.SeatNumber, isDrink: res.ActionKind == 3);
                else if (res.Approved && (res.ActionKind == 4 || res.ActionKind == 6))
                    ApplyTableState(res.SeatNumber, trashEnable: res.ActionKind == 6);
                else if (res.Approved && res.ActionKind == 5)
                    ApplyWasabiRefill();
                break;
        }
    }

    private void ApplyRemoteMenuChange(SushiMenuSyncPacket menu)
    {
        if (!SingletonNoMono<SushiBarMenuManager>.hasInstance) return;
        _applyingRemote = true;
        try
        {
            var mgr = SingletonNoMono<SushiBarMenuManager>.Instance;
            if (menu.IsRemove)
                mgr.RemoveMenu(menu.SlotId);
            else
                mgr.AddMenu(menu.SlotId, menu.RecipeId, out _, (SushiBar.Place)menu.Place, menu.Amount);
        }
        catch { }
        finally { _applyingRemote = false; }
    }

    private void ApplyClientCustomerBatch(SushiCustomerBatchPacket batch)
    {
        if (!Singleton<SushiBarCustomerManager>.hasInstance || batch.Seats == null) return;
        var mgr = Singleton<SushiBarCustomerManager>.Instance;
        _applyingRemote = true;
        try
        {
            foreach (var s in batch.Seats)
            {
                if (s.SeatNumber < 0 || s.CustomerTid <= 0) continue;
                var existing = mgr.GetVisitCustomer(s.SeatNumber, SushiBar.Place.Main);
                if (existing == null)
                    mgr.ForceVisitCustomer(s.CustomerTid, s.SeatNumber);
            }
        }
        catch { }
        finally { _applyingRemote = false; }
    }

    private void ApplyWasabiRefill()
    {
        _applyingRemote = true;
        try
        {
            SushiBarContext.Operation?.WasabiGraters(SushiBar.Place.Main)?.RefillWasabi();
        }
        catch { }
        finally { _applyingRemote = false; }
    }

    private void ApplyTableState(int seatId, bool trashEnable)
    {
        foreach (var table in UnityEngine.Object.FindObjectsByType<SushiBarTable>(FindObjectsSortMode.None))
        {
            if (table != null && ComputeTableKey(table) == seatId)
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

[HarmonyPatch(typeof(SushiBarCustomerManager), nameof(SushiBarCustomerManager.StartVisitCustomer))]
internal static class SushiCustomerSpawnGuardPatch
{
    private static bool Prefix() =>
        SushiBarSyncController.Instance?.AllowClientRandomCustomerSpawn() ?? true;
}

[HarmonyPatch(typeof(SushiBarOrderQueue), nameof(SushiBarOrderQueue.RemoveWaitOrder))]
internal static class SushiOrderQueueRemovePatch
{
    private static void Postfix(int recipeID, bool __result)
    {
        if (__result) SushiBarSyncController.Instance?.OnOrderRemovedFromQueue(recipeID);
    }
}

[HarmonyPatch(typeof(SushiBarContext.WasabiGratersData), nameof(SushiBarContext.WasabiGratersData.RefillWasabi))]
internal static class SushiWasabiRefillSyncPatch
{
    private static void Postfix() =>
        SushiBarSyncController.Instance?.OnWasabiRefilled();
}

[HarmonyPatch(typeof(SushiBarMenuManager), nameof(SushiBarMenuManager.AddMenu),
    new[] { typeof(int), typeof(int), typeof(int), typeof(SushiBar.Place), typeof(int) },
    new[] { ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Out, ArgumentType.Normal, ArgumentType.Normal })]
internal static class SushiMenuAddSyncPatch
{
    private static void Postfix(int slotID, int recipeID, SushiBar.Place place, int amount, bool __result)
    {
        if (__result)
            SushiBarSyncController.Instance?.OnLocalMenuChanged(slotID, recipeID, place, amount, isRemove: false);
    }
}

[HarmonyPatch(typeof(SushiBarMenuManager), nameof(SushiBarMenuManager.RemoveMenu), new[] { typeof(int) })]
internal static class SushiMenuRemoveSyncPatch
{
    private static void Postfix(int slotID, bool __result)
    {
        if (__result)
            SushiBarSyncController.Instance?.OnLocalMenuChanged(slotID, 0, SushiBar.Place.Main, 0, isRemove: true);
    }
}

[HarmonyPatch(typeof(SushiBarManager), nameof(SushiBarManager.OnNextPhase_Start))]
internal static class SushiNextPhaseSyncPatch
{
    private static void Postfix() =>
        SushiBarSyncController.Instance?.NotifyHostShiftPhase(1);
}
