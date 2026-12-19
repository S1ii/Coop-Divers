using System.Linq;
using CoopDivers.Core.Transport;
using CoopDivers.Core.World;
using Xunit;

namespace CoopDivers.Core.Tests;

public sealed class WorldLedgersTests
{
    [Fact]
    public void SceneRoadmapLedger_SplitDepthUnion_ProtectsAllPlayersLayers()
    {
        var ledger = new SceneRoadmapLedger();
        ledger.SetRoadmap(sceneEpoch: 1, new[] { 100, 200, 300, 400, 500 }, fishSpawnSeed: 99);

        // Host at Shallows (100), Client at Depths (400)
        ledger.UpdatePeerActiveLayers(PeerId.Host, new[] { 100 });
        ledger.UpdatePeerActiveLayers(new PeerId(2), new[] { 400 });

        Assert.True(ledger.IsLayerRequiredByAnyPeer(100, neighborPadding: 1));
        Assert.True(ledger.IsLayerRequiredByAnyPeer(200, neighborPadding: 1));
        Assert.True(ledger.IsLayerRequiredByAnyPeer(300, neighborPadding: 1));
        Assert.True(ledger.IsLayerRequiredByAnyPeer(400, neighborPadding: 1));
        Assert.True(ledger.IsLayerRequiredByAnyPeer(500, neighborPadding: 1));

        // Client disconnects -> deep layers can now safely unload!
        ledger.RemovePeer(new PeerId(2));
        Assert.True(ledger.IsLayerRequiredByAnyPeer(100, neighborPadding: 1));
        Assert.True(ledger.IsLayerRequiredByAnyPeer(200, neighborPadding: 1));
        Assert.False(ledger.IsLayerRequiredByAnyPeer(400, neighborPadding: 1));
        Assert.False(ledger.IsLayerRequiredByAnyPeer(500, neighborPadding: 1));
    }

    [Fact]
    public void WorldInteractionLedger_PreventsDoubleLootAndReleasesOnDisconnect()
    {
        var ledger = new WorldInteractionLedger();
        var p1 = PeerId.Host;
        var p2 = new PeerId(2);
        uint chestId = DeterministicId.FromObject("A01", "Root/Chest_01", 10.5f, -22.3f);

        Assert.True(ledger.TryClaimAndConsume(chestId, p1, oneShot: true));
        Assert.False(ledger.TryClaimAndConsume(chestId, p2, oneShot: true));
        Assert.True(ledger.IsConsumed(chestId));

        uint gimmickId = DeterministicId.FromObject("B02", "Root/Switch", 3f, -80f);
        Assert.True(ledger.TryClaimAndConsume(gimmickId, p2, oneShot: false));
        Assert.False(ledger.TryClaimAndConsume(gimmickId, p1, oneShot: false));
        ledger.ReleaseAllForPeer(p2);
        Assert.True(ledger.TryClaimAndConsume(gimmickId, p1, oneShot: false));
    }

    [Fact]
    public void FishAndBossLedgers_EnforceHarpoonLocksAndMultiplayerHpScaling()
    {
        var fish = new FishAuthorityLedger();
        fish.RegisterOrUpdate(1001, 501, 100f, 100f);

        Assert.True(fish.TryAcquireHarpoonHook(1001, new PeerId(2)));
        Assert.False(fish.TryAcquireHarpoonHook(1001, new PeerId(3))); // already hooked by P2!
        Assert.True(fish.TryApplyDamage(1001, 60f, new PeerId(2), out var killed, out var rem));
        Assert.False(killed);
        Assert.Equal(40f, rem);
        Assert.True(fish.TryApplyDamage(1001, 50f, new PeerId(3), out killed, out rem));
        Assert.True(killed);
        Assert.True(fish.TryClaimLoot(1001));
        Assert.False(fish.TryClaimLoot(1001)); // no double loot

        var boss = new BossAuthorityLedger();
        var krono = boss.Register(7001, "BossKronosaurus", baseMaxHp: 1000f, playerCount: 4, scalePerExtraPlayer: 0.5f);
        Assert.Equal(2500f, krono.ScaledMaxHp);
        Assert.True(boss.TryApplyDamage(7001, 2500f, out var bossKilled, out var bossRem));
        Assert.True(bossKilled);
        Assert.Equal(0f, bossRem);
    }

    [Fact]
    public void SushiBarLedger_MultiWaiterLocks_PreventConflicts()
    {
        var sushi = new SushiBarLedger();
        var dish = sushi.EnqueueReadyDish(recipeId: 2001);
        sushi.UpsertSeat(seatNumber: 2, customerTid: 10, orderedRecipeId: 2001, waitingDrink: false, hasTrash: true);

        Assert.True(sushi.TryClaimDish(dish.OrderInstanceId, new PeerId(2)));
        Assert.False(sushi.TryClaimDish(dish.OrderInstanceId, PeerId.Host)); // P2 already holds plate
        Assert.True(sushi.TryServeDish(dish.OrderInstanceId, seatNumber: 2, new PeerId(2), price: 320));
        Assert.Equal(1, sushi.ServedCount);
        Assert.Equal(320, sushi.TotalRevenue);

        Assert.True(sushi.TryLockWasabi(PeerId.Host));
        Assert.False(sushi.TryLockWasabi(new PeerId(2)));
        sushi.CompleteGrateWasabi(PeerId.Host, 100f);
        Assert.True(sushi.TryLockWasabi(new PeerId(2)));
    }

    [Fact]
    public void DiverLedger_NearestAliveDiverAndRevive_Works()
    {
        var divers = new DiverLedger();
        var d1 = divers.GetOrCreate(PeerId.Host);
        d1.SceneName = "A01"; d1.X = 0; d1.Y = -10; d1.Oxygen = 0; d1.MaxOxygen = 200; d1.IsDowned = true;
        var d2 = divers.GetOrCreate(new PeerId(2));
        d2.SceneName = "A01"; d2.X = 15; d2.Y = -10; d2.Oxygen = 150; d2.MaxOxygen = 200;

        Assert.True(divers.TryFindNearestAliveDiver("A01", 1, -10, out var nearest));
        Assert.Equal(new PeerId(2), nearest!.PeerId); // skips downed host!

        Assert.True(divers.AdvanceRevive(PeerId.Host, 0.5f, 0.4f, out var revived));
        Assert.False(revived);
        Assert.True(divers.AdvanceRevive(PeerId.Host, 0.5f, 0.4f, out revived));
        Assert.True(revived);
        Assert.False(d1.IsDowned);
        Assert.Equal(80f, d1.Oxygen);
    }

    [Fact]
    public void SaveBundleCodec_PackChunkReassembleAndDetectTamper()
    {
        var bigGameJson = "{\"day\":14,\"gold\":9999,\"pad\":\"" + new string('A', 4000) + "\"}";
        var playerJson = "{\"gun\":101}";
        var photoJson = "{\"photos\":[1,2,3]}";

        var bundle = SaveBundleCodec.Pack(bigGameJson, playerJson, photoJson);
        var chunks = SaveBundleCodec.SplitIntoChunks(transferId: 55, bundle);
        Assert.True(chunks.Count >= 5);

        var assembler = new SaveTransferAssembler();
        byte[]? completed = null;
        // Deliver out of order!
        foreach (var chunk in Enumerable.Reverse(chunks))
            assembler.AddChunk(chunk, out completed);

        Assert.NotNull(completed);
        Assert.True(SaveBundleCodec.TryUnpack(completed!, out var g, out var p, out var ph, out var err), err);
        Assert.Equal(bigGameJson, g);
        Assert.Equal(playerJson, p);
        Assert.Equal(photoJson, ph);

        // Flip 1 bit -> SHA-256 must reject!
        completed![completed.Length - 1] ^= 0x01;
        Assert.False(SaveBundleCodec.TryUnpack(completed, out _, out _, out _, out var tamperErr));
        Assert.Contains("SHA-256", tamperErr);
    }
}
