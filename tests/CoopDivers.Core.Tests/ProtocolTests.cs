using System;
using CoopDivers.Core.Protocol;
using Xunit;

namespace CoopDivers.Core.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public void AllMajorPackets_RoundTripCleanly()
    {
        INetPacket[] samples =
        {
            new HelloPacket { PlayerName = "CaptainDave", SteamId = 76561198000000001UL, GameVersion = "6000.0.83f1" },
            new HelloAckPacket { Accepted = true, AssignedPeerId = 2, AssignedName = "CaptainDave", SessionId = 999 },
            new LobbyStatePacket
            {
                SessionId = 42, MaxPlayers = 4, BossHpScalePerExtraPlayer = 0.5f, AllowSplitHubs = true,
                GameStarted = true, HostScene = "DR_Lobby",
                Members = new[]
                {
                    new LobbyMemberEntry { PeerId = 1, Name = "Host", IsHost = true, IsReady = true, SaveSynced = true, CurrentScene = "DR_Lobby", PingMs = 0 },
                    new LobbyMemberEntry { PeerId = 2, Name = "Friend", IsHost = false, IsReady = true, SaveSynced = true, CurrentScene = "DR_Farm", PingMs = 24 }
                }
            },
            new MapRoadmapPacket { SceneEpoch = 3, FishSpawnSeed = 777, LayerSceneTids = new[] { 101, 202, 303, 404 } },
            new AdditiveLayersPacket { SceneEpoch = 3, PeerId = 2, ActiveLayerTids = new[] { 202, 303 } },
            new DiverTransformPacket { PeerId = 2, SceneEpoch = 3, SceneName = "A01", X = 12.5f, Y = -45.2f, Z = 0f, Vx = 1.2f, Vy = -0.5f, RotationDeg = 30f, FlipX = true, AnimStateHash = 55, ModeFlags = 1 },
            new DiverVitalsPacket { PeerId = 2, Oxygen = 180f, MaxOxygen = 220f, CargoWeight = 24.5f, WeaponTid = 1001, Ammo = 6, MaxAmmo = 8, IsDowned = false, IsDead = false },
            new DiverVisualPacket
            {
                PeerId = 2, SceneName = "A01",
                Layers = new[]
                {
                    new DiverSpriteLayer { SpriteHash = 123456u, OffsetX = 0.1f, OffsetY = 0.2f, OffsetZ = 0f, RotationDeg = 15f, ScaleX = 1f, ScaleY = 1f, FlipX = true, FlipY = false, SortingLayerId = 0, SortingOrder = 10 }
                }
            },
            new DiverHarpoonEventPacket { PeerId = 2, HarpoonState = 4, TipX = 14f, TipY = -44f, HookedFishId = 888, HarpoonHeadTid = 3001 },
            new FishSnapshotBatchPacket
            {
                SceneEpoch = 3, Tick = 120,
                Entries = new[]
                {
                    new FishSnapshotEntry { FishId = 888, FishTid = 5001, X = 15f, Y = -44f, Vx = 2f, Vy = 0f, RotationDeg = 10f, FlipX = false, Hp = 60f, MaxHp = 100f, Flags = 4, HookedByPeerId = 2 }
                }
            },
            new BossSnapshotPacket { SceneEpoch = 4, BossId = 9001, BossTypeName = "BossKronosaurus", X = 0f, Y = -10f, RotationDeg = 0f, Hp = 750f, MaxHp = 1500f, StateHash = 7, IsAngry = true, IsDead = false },
            new SushiCustomerBatchPacket
            {
                Seats = new[]
                {
                    new SushiCustomerEntry { SeatNumber = 3, CustomerTid = 104, State = 3, OrderedRecipeId = 2005, OrderedDrinkQte = 1, ServingPeerId = 2, HasTrash = false }
                }
            },
            new SushiOrderQueuePacket
            {
                Orders = new[]
                {
                    new SushiOrderItem { OrderInstanceId = 10, RecipeId = 2005, Status = 2, ClaimedByPeerId = 2 }
                }
            },
            new DialogueSyncPacket { BundleId = "Ch1_Intro", NodeIndex = 4, Action = 1, ChoiceIndex = 0 },
            new TimelineSyncPacket { TimelineTid = 7701, Action = 0 }
        };

        foreach (var pkt in samples)
        {
            var bytes = PacketFraming.Encode(pkt);
            Assert.True(PacketFraming.TryDecode(bytes, out var type, out var decoded, out var err), $"Failed decoding {pkt.Type}: {err}");
            Assert.Equal(pkt.Type, type);
            Assert.NotNull(decoded);
            Assert.Equal(bytes, PacketFraming.Encode(decoded!));
        }
    }

    [Fact]
    public void BadMagicOrTruncatedPacket_IsRejectedSafely()
    {
        var valid = PacketFraming.Encode(new HeartbeatPacket { Sequence = 1, ClientTimeMs = 100 });
        valid[0] ^= 0xFF;
        Assert.False(PacketFraming.TryDecode(valid, out _, out _, out var err));
        Assert.Contains("magic", err, StringComparison.OrdinalIgnoreCase);

        Assert.False(PacketFraming.TryDecode(new byte[] { 1, 2, 3 }, out _, out _, out _));
    }

    [Fact]
    public void NonFiniteFloats_AreSanitizedToZero()
    {
        var pkt = new DiverTransformPacket { X = float.NaN, Y = float.PositiveInfinity, Z = -5f };
        var bytes = PacketFraming.Encode(pkt);
        Assert.True(PacketFraming.TryDecode(bytes, out _, out var decoded, out _));
        var t = Assert.IsType<DiverTransformPacket>(decoded);
        Assert.Equal(0f, t.X);
        Assert.Equal(0f, t.Y);
        Assert.Equal(-5f, t.Z);
    }

    [Fact]
    public void DiverVisualPacket_MaxMultiSpriteLayers_RoundTripsExactGeometry()
    {
        var layers = new DiverSpriteLayer[12];
        for (int i = 0; i < layers.Length; i++)
        {
            layers[i] = new DiverSpriteLayer
            {
                SpriteHash = 0x1000u + (uint)i * 37u,
                OffsetX = i * 0.125f,
                OffsetY = -i * 0.25f,
                OffsetZ = i * 0.01f,
                RotationDeg = i * 15f,
                ScaleX = (i % 2 == 0) ? 1f : -1f,
                ScaleY = 1.5f,
                FlipX = (i % 2) == 1,
                FlipY = (i % 3) == 0,
                SortingLayerId = i * 10,
                SortingOrder = 100 + i
            };
        }

        var pkt = new DiverVisualPacket { PeerId = 3, SceneName = "A01_01_01", Layers = layers };
        var encoded = PacketFraming.Encode(pkt);
        Assert.True(PacketFraming.TryDecode(encoded, out var type, out var decoded, out var err), err);
        Assert.Equal(PacketType.DiverVisual, type);
        var vis = Assert.IsType<DiverVisualPacket>(decoded);
        Assert.Equal(12, vis.Layers.Length);
        Assert.Equal("A01_01_01", vis.SceneName);
        for (int i = 0; i < layers.Length; i++)
        {
            Assert.Equal(layers[i].SpriteHash, vis.Layers[i].SpriteHash);
            Assert.Equal(layers[i].OffsetX, vis.Layers[i].OffsetX);
            Assert.Equal(layers[i].ScaleX, vis.Layers[i].ScaleX);
            Assert.Equal(layers[i].FlipX, vis.Layers[i].FlipX);
            Assert.Equal(layers[i].SortingOrder, vis.Layers[i].SortingOrder);
        }
    }

    [Fact]
    public void ExtendedGameplayPackets_RoundTripCleanly()
    {
        INetPacket[] samples =
        {
            new DialogueChoicePacket { ChoiceIndex = 1, IsAdvanceVote = false },
            new IngredientsDeltaPacket { IngredientId = 40012, Place = 0, Delta = -3, AuthoritativeCount = 17 },
            new EconomyDeltaPacket { GoodsType = 1, Delta = 500, AuthoritativeTotal = 2500 },
            new SushiActionResultPacket { ActorPeerId = 1, ActionKind = 6, SeatNumber = 42, Approved = true },
            new FishLifecyclePacket { SceneEpoch = 2, FishId = 999111u, EventKind = 0, ActorPeerId = 2 },
            new SaveAckPacket { TransferId = 7, FingerprintHash = 0xABCD1234u, Loaded = true, Error = "" },
            new MissionProgressPacket { ClearType = 3, Target = 2001, Count = 2, IsSet = false },
            new WorldProgressionPacket { Kind = 4, IntParam1 = 12, IntParam2 = 1 },
            new SushiMenuSyncPacket { SlotId = 2, RecipeId = 5003, Place = 0, Amount = 4, IsRemove = false },
            new MinigameStatePacket { PeerId = 3, ActivityName = "Balatro", Seed = 777123, IsActive = true, Success = false, Score = 450 }
        };

        foreach (var pkt in samples)
        {
            var encoded = PacketFraming.Encode(pkt);
            Assert.True(PacketFraming.TryDecode(encoded, out var type, out var decoded, out var err), $"Failed {pkt.Type}: {err}");
            Assert.Equal(pkt.Type, type);
            Assert.Equal(encoded, PacketFraming.Encode(decoded!));
        }
    }
}
