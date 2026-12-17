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
/// Host-authoritative Bancho Sushi Bar synchronizer built on Dave the Diver's native
/// multi-waiter architecture (StaffDave : SushiBarStaff, SushiBarOrderQueue, SushiBarCustomer.m_ServingStaff).
/// </summary>
public sealed class SushiBarSyncController
{
    public static SushiBarSyncController? Instance { get; private set; }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private double _lastStateBroadcast;
    private bool _applyingRemote;

    public SushiBarLedger Ledger { get; } = new();

    public SushiBarSyncController(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    public void Bind(CoopSession session)
    {
        _session = session;
        Ledger.ResetShift();
    }

    public void OnPeerLeft(PeerId peer) => Ledger.ReleasePeerLocks(peer);

    public void Tick(double now)
    {
        if (_session == null || !_session.IsConnected || _session.Role != SessionRole.Host) return;
        if (!Singleton<SushiBarManager>.hasInstance) return;

        if (now - _lastStateBroadcast >= 0.25)
        {
            _lastStateBroadcast = now;
            BroadcastHostSeats();
        }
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
                OrderedDrinkQte = 0,
                ServingPeerId = 0,
                HasTrash = false
            });
            Ledger.UpsertSeat(c.SeatNumber, tid, c.LastOrderedRecipeID, c.IsDrinkOrderWaiting, false);
        }

        if (list.Count > 0)
        {
            _session.BroadcastAll(new SushiCustomerBatchPacket { Seats = list.ToArray() }, DeliveryChannel.Unreliable);
        }
    }

    public bool OnCustomerServed(SushiBarCustomer customer)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || customer == null)
            return true;

        if (_session.Role == SessionRole.Host)
        {
            _session.BroadcastAll(new SushiActionResultPacket
            {
                ActorPeerId = PeerId.Host.Value,
                ActionKind = 1,
                SeatNumber = customer.SeatNumber,
                Approved = true
            }, DeliveryChannel.ReliableOrdered);
            return true;
        }

        _session.SendTo(PeerId.Host, new SushiActionRequestPacket
        {
            ActionKind = 1,
            SeatNumber = customer.SeatNumber
        }, DeliveryChannel.ReliableOrdered);
        return false;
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
            case SushiActionRequestPacket req when _session.Role == SessionRole.Host:
                bool ok = req.ActionKind switch
                {
                    0 => Ledger.TryClaimDish(req.OrderInstanceId, from),
                    1 => Ledger.TryLockSeatAction(req.SeatNumber, from),
                    4 => Ledger.TryLockSeatAction(req.SeatNumber, from),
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

                if (ok && req.ActionKind == 1)
                    ApplyHostServeForSeat(req.SeatNumber);
                break;

            case SushiActionResultPacket res when _session.Role == SessionRole.Client:
                if (res.Approved && res.ActionKind == 1)
                    ApplyClientServeForSeat(res.SeatNumber);
                break;
        }
    }

    private void ApplyHostServeForSeat(int seatNumber)
    {
        if (!Singleton<SushiBarManager>.hasInstance) return;
        foreach (var c in UnityEngine.Object.FindObjectsByType<SushiBarCustomer>(FindObjectsSortMode.None))
        {
            if (c != null && c.SeatNumber == seatNumber && Singleton<SushiBarManager>.Instance.dave != null)
            {
                _applyingRemote = true;
                try { c.Served(Singleton<SushiBarManager>.Instance.dave); }
                finally { _applyingRemote = false; }
                break;
            }
        }
    }

    private void ApplyClientServeForSeat(int seatNumber)
    {
        if (!Singleton<SushiBarManager>.hasInstance) return;
        foreach (var c in UnityEngine.Object.FindObjectsByType<SushiBarCustomer>(FindObjectsSortMode.None))
        {
            if (c != null && c.SeatNumber == seatNumber && Singleton<SushiBarManager>.Instance.dave != null)
            {
                _applyingRemote = true;
                try { c.Served(Singleton<SushiBarManager>.Instance.dave); }
                finally { _applyingRemote = false; }
                break;
            }
        }
    }
}

[HarmonyPatch(typeof(SushiBarCustomer), nameof(SushiBarCustomer.Served))]
internal static class SushiCustomerServedPatch
{
    private static bool Prefix(SushiBarCustomer __instance) =>
        SushiBarSyncController.Instance?.OnCustomerServed(__instance) ?? true;
}

[HarmonyPatch(typeof(SushiBarTable), nameof(SushiBarTable.Clean))]
internal static class SushiTableCleanPatch
{
    private static bool Prefix(SushiBarTable __instance) =>
        SushiBarSyncController.Instance?.OnTableCleaned(__instance) ?? true;
}
