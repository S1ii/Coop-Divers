using System;
using System.Collections.Generic;
using CoopDivers.Core.Transport;

namespace CoopDivers.Core.World;

/// <summary>
/// Authoritative ledger for all 35 IInteractionObject types (pickups, chests, oxygen, escape pods, gimmicks),
/// fish combat/harpoon locks, boss HP scaling, diver vitals/revive, and Bancho Sushi order/seat locks.
/// </summary>
public sealed class WorldInteractionLedger
{
    private readonly HashSet<uint> _consumed = new();
    private readonly Dictionary<uint, PeerId> _activeLocks = new();

    public void Reset()
    {
        _consumed.Clear();
        _activeLocks.Clear();
    }

    public bool IsConsumed(uint objectId) => _consumed.Contains(objectId);

    public bool TryClaimAndConsume(uint objectId, PeerId peer, bool oneShot)
    {
        if (objectId == 0 || !peer.IsValid) return false;
        if (_consumed.Contains(objectId)) return false;
        if (_activeLocks.TryGetValue(objectId, out var owner) && owner != peer)
            return false;

        if (oneShot)
        {
            _consumed.Add(objectId);
            _activeLocks.Remove(objectId);
        }
        else
        {
            _activeLocks[objectId] = peer;
        }
        return true;
    }

    public void ReleaseLock(uint objectId, PeerId peer)
    {
        if (_activeLocks.TryGetValue(objectId, out var owner) && owner == peer)
            _activeLocks.Remove(objectId);
    }

    public void ReleaseAllForPeer(PeerId peer)
    {
        var toRemove = new List<uint>();
        foreach (var kv in _activeLocks)
            if (kv.Value == peer) toRemove.Add(kv.Key);
        foreach (var id in toRemove) _activeLocks.Remove(id);
    }
}

public sealed class FishAuthorityLedger
{
    public sealed class FishRecord
    {
        public uint FishId;
        public int FishTid;
        public float Hp;
        public float MaxHp;
        public bool IsDead;
        public bool IsLooted;
        public PeerId HookedBy = PeerId.None;
    }

    private readonly Dictionary<uint, FishRecord> _fish = new();

    public void Clear() => _fish.Clear();

    public FishRecord RegisterOrUpdate(uint fishId, int fishTid, float hp, float maxHp)
    {
        if (!_fish.TryGetValue(fishId, out var rec))
        {
            rec = new FishRecord { FishId = fishId, FishTid = fishTid, Hp = hp, MaxHp = maxHp };
            _fish[fishId] = rec;
        }
        else
        {
            rec.Hp = hp;
            rec.MaxHp = maxHp;
        }
        return rec;
    }

    public bool TryApplyDamage(uint fishId, float damage, PeerId attacker, out bool killedNow, out float remainingHp)
    {
        killedNow = false;
        remainingHp = 0f;
        if (!_fish.TryGetValue(fishId, out var rec) || rec.IsDead || damage <= 0f)
            return false;

        rec.Hp = Math.Max(0f, rec.Hp - damage);
        remainingHp = rec.Hp;
        if (rec.Hp <= 0f)
        {
            rec.IsDead = true;
            rec.HookedBy = PeerId.None;
            killedNow = true;
        }
        return true;
    }

    public bool TryAcquireHarpoonHook(uint fishId, PeerId peer)
    {
        if (!_fish.TryGetValue(fishId, out var rec) || rec.IsDead) return false;
        if (rec.HookedBy.IsValid && rec.HookedBy != peer) return false;
        rec.HookedBy = peer;
        return true;
    }

    public void ReleaseHarpoonHook(uint fishId, PeerId peer)
    {
        if (_fish.TryGetValue(fishId, out var rec) && rec.HookedBy == peer)
            rec.HookedBy = PeerId.None;
    }

    public void ReleaseAllHooksForPeer(PeerId peer)
    {
        foreach (var rec in _fish.Values)
            if (rec.HookedBy == peer) rec.HookedBy = PeerId.None;
    }

    public bool TryClaimLoot(uint fishId)
    {
        if (!_fish.TryGetValue(fishId, out var rec) || !rec.IsDead || rec.IsLooted)
            return false;
        rec.IsLooted = true;
        return true;
    }

    public bool TryGet(uint fishId, out FishRecord record) => _fish.TryGetValue(fishId, out record!);
}

public sealed class BossAuthorityLedger
{
    public sealed class BossRecord
    {
        public uint BossId;
        public string BossTypeName = string.Empty;
        public float BaseMaxHp;
        public float ScaledMaxHp;
        public float CurrentHp;
        public bool IsAngry;
        public bool IsDead;
    }

    private readonly Dictionary<uint, BossRecord> _bosses = new();

    public void Clear() => _bosses.Clear();

    public static float ComputeScaledHp(float baseHp, int playerCount, float scalePerExtraPlayer)
    {
        int extra = Math.Max(0, playerCount - 1);
        float mult = 1f + extra * Math.Max(0f, scalePerExtraPlayer);
        return (float)Math.Round(baseHp * mult);
    }

    public BossRecord Register(uint bossId, string typeName, float baseMaxHp, int playerCount, float scalePerExtraPlayer)
    {
        var scaled = ComputeScaledHp(baseMaxHp, playerCount, scalePerExtraPlayer);
        var rec = new BossRecord
        {
            BossId = bossId,
            BossTypeName = typeName,
            BaseMaxHp = baseMaxHp,
            ScaledMaxHp = scaled,
            CurrentHp = scaled
        };
        _bosses[bossId] = rec;
        return rec;
    }

    public bool TryApplyDamage(uint bossId, float damage, out bool killedNow, out float remainingHp)
    {
        killedNow = false;
        remainingHp = 0f;
        if (!_bosses.TryGetValue(bossId, out var rec) || rec.IsDead || damage <= 0f)
            return false;

        rec.CurrentHp = Math.Max(0f, rec.CurrentHp - damage);
        remainingHp = rec.CurrentHp;
        if (rec.CurrentHp <= 0f)
        {
            rec.IsDead = true;
            killedNow = true;
        }
        return true;
    }

    public bool TryGet(uint bossId, out BossRecord record) => _bosses.TryGetValue(bossId, out record!);
}

public sealed class SushiBarLedger
{
    public sealed class DishOrder
    {
        public uint OrderInstanceId;
        public int RecipeId;
        public bool IsReadyOnCounter;
        public PeerId ClaimedBy = PeerId.None;
    }

    public sealed class SeatState
    {
        public int SeatNumber;
        public int CustomerTid;
        public int OrderedRecipeId;
        public bool WaitingDrink;
        public bool HasTrash;
        public PeerId LockedBy = PeerId.None;
    }

    private uint _nextOrderId = 1;
    private readonly Dictionary<uint, DishOrder> _orders = new();
    private readonly Dictionary<int, SeatState> _seats = new();
    public PeerId WasabiLockedBy { get; private set; } = PeerId.None;
    public float WasabiAmount { get; set; } = 100f;
    public int ServedCount { get; private set; }
    public int TotalRevenue { get; private set; }

    public void ResetShift()
    {
        _orders.Clear();
        _seats.Clear();
        WasabiLockedBy = PeerId.None;
        WasabiAmount = 100f;
        ServedCount = 0;
        TotalRevenue = 0;
        _nextOrderId = 1;
    }

    public DishOrder EnqueueReadyDish(int recipeId)
    {
        var order = new DishOrder
        {
            OrderInstanceId = _nextOrderId++,
            RecipeId = recipeId,
            IsReadyOnCounter = true
        };
        _orders[order.OrderInstanceId] = order;
        return order;
    }

    public SeatState UpsertSeat(int seatNumber, int customerTid, int orderedRecipeId, bool waitingDrink, bool hasTrash)
    {
        if (!_seats.TryGetValue(seatNumber, out var seat))
        {
            seat = new SeatState { SeatNumber = seatNumber };
            _seats[seatNumber] = seat;
        }
        seat.CustomerTid = customerTid;
        seat.OrderedRecipeId = orderedRecipeId;
        seat.WaitingDrink = waitingDrink;
        seat.HasTrash = hasTrash;
        return seat;
    }

    public bool TryClaimDish(uint orderId, PeerId peer)
    {
        if (!_orders.TryGetValue(orderId, out var order) || !order.IsReadyOnCounter) return false;
        if (order.ClaimedBy.IsValid && order.ClaimedBy != peer) return false;
        order.ClaimedBy = peer;
        return true;
    }

    public bool TryServeDish(uint orderId, int seatNumber, PeerId peer, int price)
    {
        if (!_orders.TryGetValue(orderId, out var order) || order.ClaimedBy != peer) return false;
        if (!_seats.TryGetValue(seatNumber, out var seat) || seat.OrderedRecipeId != order.RecipeId) return false;
        _orders.Remove(orderId);
        seat.OrderedRecipeId = 0;
        seat.LockedBy = PeerId.None;
        ServedCount++;
        TotalRevenue += Math.Max(0, price);
        return true;
    }

    public bool TryLockSeatAction(int seatNumber, PeerId peer)
    {
        if (!_seats.TryGetValue(seatNumber, out var seat)) return false;
        if (seat.LockedBy.IsValid && seat.LockedBy != peer) return false;
        seat.LockedBy = peer;
        return true;
    }

    public void CompleteCleanTable(int seatNumber, PeerId peer)
    {
        if (_seats.TryGetValue(seatNumber, out var seat) && (seat.LockedBy == peer || !seat.LockedBy.IsValid))
        {
            seat.HasTrash = false;
            seat.LockedBy = PeerId.None;
        }
    }

    public bool TryLockWasabi(PeerId peer)
    {
        if (WasabiLockedBy.IsValid && WasabiLockedBy != peer) return false;
        WasabiLockedBy = peer;
        return true;
    }

    public void CompleteGrateWasabi(PeerId peer, float newAmount)
    {
        if (WasabiLockedBy == peer || !WasabiLockedBy.IsValid)
        {
            WasabiAmount = Math.Clamp(newAmount, 0f, 100f);
            WasabiLockedBy = PeerId.None;
        }
    }

    public void ReleasePeerLocks(PeerId peer)
    {
        if (WasabiLockedBy == peer) WasabiLockedBy = PeerId.None;
        foreach (var o in _orders.Values)
            if (o.ClaimedBy == peer) o.ClaimedBy = PeerId.None;
        foreach (var s in _seats.Values)
            if (s.LockedBy == peer) s.LockedBy = PeerId.None;
    }
}

public sealed class DiverLedger
{
    public sealed class DiverState
    {
        public PeerId PeerId;
        public string SceneName = string.Empty;
        public float X, Y, Z;
        public float Oxygen;
        public float MaxOxygen;
        public float CargoWeight;
        public int WeaponTid;
        public int Ammo;
        public bool IsDowned;
        public bool IsDead;
        public float ReviveProgress;
    }

    private readonly Dictionary<PeerId, DiverState> _divers = new();
    public IReadOnlyDictionary<PeerId, DiverState> Divers => _divers;

    public DiverState GetOrCreate(PeerId peer)
    {
        if (!_divers.TryGetValue(peer, out var state))
        {
            state = new DiverState { PeerId = peer };
            _divers[peer] = state;
        }
        return state;
    }

    public void Remove(PeerId peer) => _divers.Remove(peer);
    public void Clear() => _divers.Clear();

    public bool TryFindNearestAliveDiver(string sceneName, float x, float y, out DiverState? nearest)
    {
        nearest = null;
        float bestDistSq = float.MaxValue;
        foreach (var d in _divers.Values)
        {
            if (d.IsDead || d.IsDowned) continue;
            if (!string.Equals(d.SceneName, sceneName, StringComparison.Ordinal)) continue;
            float dx = d.X - x;
            float dy = d.Y - y;
            float distSq = dx * dx + dy * dy;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                nearest = d;
            }
        }
        return nearest != null;
    }

    public bool AdvanceRevive(PeerId target, float deltaProgress, float restoredOxygenRatio, out bool revivedNow)
    {
        revivedNow = false;
        if (!_divers.TryGetValue(target, out var state) || !state.IsDowned || state.IsDead)
            return false;
        state.ReviveProgress = Math.Clamp(state.ReviveProgress + deltaProgress, 0f, 1f);
        if (state.ReviveProgress >= 1f)
        {
            state.IsDowned = false;
            state.ReviveProgress = 0f;
            state.Oxygen = Math.Max(1f, state.MaxOxygen * Math.Clamp(restoredOxygenRatio, 0.1f, 1f));
            revivedNow = true;
        }
        return true;
    }
}
