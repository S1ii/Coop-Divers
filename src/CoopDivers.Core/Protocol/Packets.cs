using System;
using System.Collections.Generic;

namespace CoopDivers.Core.Protocol;

public interface INetPacket
{
    PacketType Type { get; }
    void Serialize(NetWriter w);
}

public static class PacketFraming
{
    public static byte[] Encode(INetPacket packet)
    {
        var w = new NetWriter(128);
        w.WriteUInt32(ProtocolConstants.Magic);
        w.WriteUInt16(ProtocolConstants.ProtocolVersion);
        w.WriteByte((byte)packet.Type);
        packet.Serialize(w);
        return w.ToArray();
    }

    public static bool TryDecode(ReadOnlySpan<byte> data, out PacketType type, out INetPacket? packet, out string error)
    {
        type = default;
        packet = null;
        error = string.Empty;
        if (data.Length < 7)
        {
            error = "Packet too short";
            return false;
        }
        try
        {
            var r = new NetReader(data);
            var magic = r.ReadUInt32();
            if (magic != ProtocolConstants.Magic)
            {
                error = $"Invalid magic 0x{magic:X8}";
                return false;
            }
            var version = r.ReadUInt16();
            if (version != ProtocolConstants.ProtocolVersion)
            {
                error = $"Protocol version mismatch: got {version}, expected {ProtocolConstants.ProtocolVersion}";
                return false;
            }
            type = (PacketType)r.ReadByte();
            packet = type switch
            {
                PacketType.Hello => HelloPacket.Deserialize(ref r),
                PacketType.HelloAck => HelloAckPacket.Deserialize(ref r),
                PacketType.Disconnect => DisconnectPacket.Deserialize(ref r),
                PacketType.Heartbeat => HeartbeatPacket.Deserialize(ref r),
                PacketType.HeartbeatAck => HeartbeatAckPacket.Deserialize(ref r),
                PacketType.LobbyState => LobbyStatePacket.Deserialize(ref r),
                PacketType.LobbyReady => LobbyReadyPacket.Deserialize(ref r),
                PacketType.LobbyStart => LobbyStartPacket.Deserialize(ref r),
                PacketType.ChatMessage => ChatMessagePacket.Deserialize(ref r),
                PacketType.SaveChunk => SaveChunkPacket.Deserialize(ref r),
                PacketType.SaveAck => SaveAckPacket.Deserialize(ref r),
                PacketType.EconomyDelta => EconomyDeltaPacket.Deserialize(ref r),
                PacketType.IngredientsDelta => IngredientsDeltaPacket.Deserialize(ref r),
                PacketType.SceneTransition => SceneTransitionPacket.Deserialize(ref r),
                PacketType.SceneLoaded => SceneLoadedPacket.Deserialize(ref r),
                PacketType.MapRoadmap => MapRoadmapPacket.Deserialize(ref r),
                PacketType.AdditiveLayers => AdditiveLayersPacket.Deserialize(ref r),
                PacketType.TimeScaleSync => TimeScaleSyncPacket.Deserialize(ref r),
                PacketType.DayStateSync => DayStateSyncPacket.Deserialize(ref r),
                PacketType.DiverTransform => DiverTransformPacket.Deserialize(ref r),
                PacketType.DiverVitals => DiverVitalsPacket.Deserialize(ref r),
                PacketType.DiverWeaponAction => DiverWeaponActionPacket.Deserialize(ref r),
                PacketType.DiverHarpoonEvent => DiverHarpoonEventPacket.Deserialize(ref r),
                PacketType.DiverReviveEvent => DiverReviveEventPacket.Deserialize(ref r),
                PacketType.DiverLootEvent => DiverLootEventPacket.Deserialize(ref r),
                PacketType.DiverVisual => DiverVisualPacket.Deserialize(ref r),
                PacketType.WorldInteractionRequest => WorldInteractionRequestPacket.Deserialize(ref r),
                PacketType.WorldInteractionResult => WorldInteractionResultPacket.Deserialize(ref r),
                PacketType.WorldObjectState => WorldObjectStatePacket.Deserialize(ref r),
                PacketType.FishSnapshotBatch => FishSnapshotBatchPacket.Deserialize(ref r),
                PacketType.FishDamageRequest => FishDamageRequestPacket.Deserialize(ref r),
                PacketType.FishLifecycle => FishLifecyclePacket.Deserialize(ref r),
                PacketType.BossSnapshot => BossSnapshotPacket.Deserialize(ref r),
                PacketType.BossDamageRequest => BossDamageRequestPacket.Deserialize(ref r),
                PacketType.BossEvent => BossEventPacket.Deserialize(ref r),
                PacketType.SushiShiftState => SushiShiftStatePacket.Deserialize(ref r),
                PacketType.SushiCustomerBatch => SushiCustomerBatchPacket.Deserialize(ref r),
                PacketType.SushiOrderQueue => SushiOrderQueuePacket.Deserialize(ref r),
                PacketType.SushiActionRequest => SushiActionRequestPacket.Deserialize(ref r),
                PacketType.SushiActionResult => SushiActionResultPacket.Deserialize(ref r),
                PacketType.StoryEvent => StoryEventPacket.Deserialize(ref r),
                PacketType.DialogueSync => DialogueSyncPacket.Deserialize(ref r),
                PacketType.DialogueChoice => DialogueChoicePacket.Deserialize(ref r),
                PacketType.MissionSync => MissionSyncPacket.Deserialize(ref r),
                PacketType.TimelineSync => TimelineSyncPacket.Deserialize(ref r),
                PacketType.MissionProgress => MissionProgressPacket.Deserialize(ref r),
                PacketType.WorldProgression => WorldProgressionPacket.Deserialize(ref r),
                PacketType.SushiMenuSync => SushiMenuSyncPacket.Deserialize(ref r),
                PacketType.MinigameState => MinigameStatePacket.Deserialize(ref r),
                _ => throw new InvalidOperationException($"Unknown packet type {(byte)type}")
            };
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Diver";
        var trimmed = name.Trim();
        return trimmed.Length > ProtocolConstants.MaxPlayerNameLength
            ? trimmed.Substring(0, ProtocolConstants.MaxPlayerNameLength)
            : trimmed;
    }
}

// ===== 1. Handshake & Session =====

public sealed class HelloPacket : INetPacket
{
    public PacketType Type => PacketType.Hello;
    public string PlayerName { get; set; } = "Diver";
    public ulong SteamId { get; set; }
    public string GameVersion { get; set; } = string.Empty;

    public void Serialize(NetWriter w)
    {
        w.WriteString(PacketFraming.NormalizeName(PlayerName), 128);
        w.WriteUInt64(SteamId);
        w.WriteString(GameVersion, 64);
    }

    public static HelloPacket Deserialize(ref NetReader r) => new()
    {
        PlayerName = PacketFraming.NormalizeName(r.ReadString(128)),
        SteamId = r.ReadUInt64(),
        GameVersion = r.ReadString(64)
    };
}

public sealed class HelloAckPacket : INetPacket
{
    public PacketType Type => PacketType.HelloAck;
    public bool Accepted { get; set; }
    public ushort AssignedPeerId { get; set; }
    public string AssignedName { get; set; } = string.Empty;
    public string RejectReason { get; set; } = string.Empty;
    public uint SessionId { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteBool(Accepted);
        w.WriteUInt16(AssignedPeerId);
        w.WriteString(AssignedName, 128);
        w.WriteString(RejectReason, 256);
        w.WriteUInt32(SessionId);
    }

    public static HelloAckPacket Deserialize(ref NetReader r) => new()
    {
        Accepted = r.ReadBool(),
        AssignedPeerId = r.ReadUInt16(),
        AssignedName = r.ReadString(128),
        RejectReason = r.ReadString(256),
        SessionId = r.ReadUInt32()
    };
}

public sealed class DisconnectPacket : INetPacket
{
    public PacketType Type => PacketType.Disconnect;
    public string Reason { get; set; } = string.Empty;

    public void Serialize(NetWriter w) => w.WriteString(Reason, 256);
    public static DisconnectPacket Deserialize(ref NetReader r) => new() { Reason = r.ReadString(256) };
}

public sealed class HeartbeatPacket : INetPacket
{
    public PacketType Type => PacketType.Heartbeat;
    public uint Sequence { get; set; }
    public uint ClientTimeMs { get; set; }

    public void Serialize(NetWriter w) { w.WriteUInt32(Sequence); w.WriteUInt32(ClientTimeMs); }
    public static HeartbeatPacket Deserialize(ref NetReader r) => new() { Sequence = r.ReadUInt32(), ClientTimeMs = r.ReadUInt32() };
}

public sealed class HeartbeatAckPacket : INetPacket
{
    public PacketType Type => PacketType.HeartbeatAck;
    public uint Sequence { get; set; }
    public uint ClientTimeMs { get; set; }

    public void Serialize(NetWriter w) { w.WriteUInt32(Sequence); w.WriteUInt32(ClientTimeMs); }
    public static HeartbeatAckPacket Deserialize(ref NetReader r) => new() { Sequence = r.ReadUInt32(), ClientTimeMs = r.ReadUInt32() };
}

// ===== 2. Lobby & Chat =====

public struct LobbyMemberEntry
{
    public ushort PeerId;
    public string Name;
    public ulong SteamId;
    public bool IsHost;
    public bool IsReady;
    public bool SaveSynced;
    public string CurrentScene;
    public ushort PingMs;
}

public sealed class LobbyStatePacket : INetPacket
{
    public PacketType Type => PacketType.LobbyState;
    public uint SessionId { get; set; }
    public byte MaxPlayers { get; set; } = ProtocolConstants.DefaultMaxPlayers;
    public float BossHpScalePerExtraPlayer { get; set; } = 0.5f;
    public bool AllowSplitHubs { get; set; } = true;
    public bool GameStarted { get; set; }
    public string HostScene { get; set; } = string.Empty;
    public LobbyMemberEntry[] Members { get; set; } = Array.Empty<LobbyMemberEntry>();

    public void Serialize(NetWriter w)
    {
        w.WriteUInt32(SessionId);
        w.WriteByte(MaxPlayers);
        w.WriteSingle(BossHpScalePerExtraPlayer);
        w.WriteBool(AllowSplitHubs);
        w.WriteBool(GameStarted);
        w.WriteString(HostScene, 128);
        var count = Math.Min(Members.Length, ProtocolConstants.HardMaxPlayers);
        w.WriteByte((byte)count);
        for (int i = 0; i < count; i++)
        {
            var m = Members[i];
            w.WriteUInt16(m.PeerId);
            w.WriteString(m.Name, 128);
            w.WriteUInt64(m.SteamId);
            w.WriteBool(m.IsHost);
            w.WriteBool(m.IsReady);
            w.WriteBool(m.SaveSynced);
            w.WriteString(m.CurrentScene, 128);
            w.WriteUInt16(m.PingMs);
        }
    }

    public static LobbyStatePacket Deserialize(ref NetReader r)
    {
        var p = new LobbyStatePacket
        {
            SessionId = r.ReadUInt32(),
            MaxPlayers = r.ReadByte(),
            BossHpScalePerExtraPlayer = r.ReadSingle(),
            AllowSplitHubs = r.ReadBool(),
            GameStarted = r.ReadBool(),
            HostScene = r.ReadString(128)
        };
        var count = Math.Min((int)r.ReadByte(), ProtocolConstants.HardMaxPlayers);
        p.Members = new LobbyMemberEntry[count];
        for (int i = 0; i < count; i++)
        {
            p.Members[i] = new LobbyMemberEntry
            {
                PeerId = r.ReadUInt16(),
                Name = r.ReadString(128),
                SteamId = r.ReadUInt64(),
                IsHost = r.ReadBool(),
                IsReady = r.ReadBool(),
                SaveSynced = r.ReadBool(),
                CurrentScene = r.ReadString(128),
                PingMs = r.ReadUInt16()
            };
        }
        return p;
    }
}

public sealed class LobbyReadyPacket : INetPacket
{
    public PacketType Type => PacketType.LobbyReady;
    public bool IsReady { get; set; }

    public void Serialize(NetWriter w) => w.WriteBool(IsReady);
    public static LobbyReadyPacket Deserialize(ref NetReader r) => new() { IsReady = r.ReadBool() };
}

public sealed class LobbyStartPacket : INetPacket
{
    public PacketType Type => PacketType.LobbyStart;
    public string InitialScene { get; set; } = string.Empty;
    public int SaveSlot { get; set; }

    public void Serialize(NetWriter w) { w.WriteString(InitialScene, 128); w.WriteInt32(SaveSlot); }
    public static LobbyStartPacket Deserialize(ref NetReader r) => new() { InitialScene = r.ReadString(128), SaveSlot = r.ReadInt32() };
}

public sealed class ChatMessagePacket : INetPacket
{
    public PacketType Type => PacketType.ChatMessage;
    public ushort SenderPeerId { get; set; }
    public string SenderName { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;

    public void Serialize(NetWriter w)
    {
        w.WriteUInt16(SenderPeerId);
        w.WriteString(SenderName, 128);
        w.WriteString(Text, ProtocolConstants.MaxChatMessageLength);
    }

    public static ChatMessagePacket Deserialize(ref NetReader r) => new()
    {
        SenderPeerId = r.ReadUInt16(),
        SenderName = r.ReadString(128),
        Text = r.ReadString(ProtocolConstants.MaxChatMessageLength)
    };
}

// ===== 3. Save & Economy =====

public sealed class SaveChunkPacket : INetPacket
{
    public PacketType Type => PacketType.SaveChunk;
    public uint TransferId { get; set; }
    public uint FingerprintHash { get; set; }
    public int TotalBytes { get; set; }
    public ushort ChunkIndex { get; set; }
    public ushort TotalChunks { get; set; }
    public byte[] Data { get; set; } = Array.Empty<byte>();

    public void Serialize(NetWriter w)
    {
        w.WriteUInt32(TransferId);
        w.WriteUInt32(FingerprintHash);
        w.WriteInt32(TotalBytes);
        w.WriteUInt16(ChunkIndex);
        w.WriteUInt16(TotalChunks);
        w.WriteBytes(Data);
    }

    public static SaveChunkPacket Deserialize(ref NetReader r) => new()
    {
        TransferId = r.ReadUInt32(),
        FingerprintHash = r.ReadUInt32(),
        TotalBytes = r.ReadInt32(),
        ChunkIndex = r.ReadUInt16(),
        TotalChunks = r.ReadUInt16(),
        Data = r.ReadBytes(ProtocolConstants.MaxSaveChunkBytes + 64)
    };
}

public sealed class SaveAckPacket : INetPacket
{
    public PacketType Type => PacketType.SaveAck;
    public uint TransferId { get; set; }
    public uint FingerprintHash { get; set; }
    public bool Loaded { get; set; }
    public string Error { get; set; } = string.Empty;

    public void Serialize(NetWriter w)
    {
        w.WriteUInt32(TransferId);
        w.WriteUInt32(FingerprintHash);
        w.WriteBool(Loaded);
        w.WriteString(Error, 256);
    }

    public static SaveAckPacket Deserialize(ref NetReader r) => new()
    {
        TransferId = r.ReadUInt32(),
        FingerprintHash = r.ReadUInt32(),
        Loaded = r.ReadBool(),
        Error = r.ReadString(256)
    };
}

public sealed class EconomyDeltaPacket : INetPacket
{
    public PacketType Type => PacketType.EconomyDelta;
    public int GoodsType { get; set; } // Gold / Bei / ArtisanFlame / etc.
    public int Delta { get; set; }
    public int AuthoritativeTotal { get; set; }

    public void Serialize(NetWriter w) { w.WriteInt32(GoodsType); w.WriteInt32(Delta); w.WriteInt32(AuthoritativeTotal); }
    public static EconomyDeltaPacket Deserialize(ref NetReader r) => new()
    {
        GoodsType = r.ReadInt32(),
        Delta = r.ReadInt32(),
        AuthoritativeTotal = r.ReadInt32()
    };
}

public sealed class IngredientsDeltaPacket : INetPacket
{
    public PacketType Type => PacketType.IngredientsDelta;
    public int IngredientId { get; set; }
    public int Place { get; set; } // Main / Branch
    public int Delta { get; set; }
    public int AuthoritativeCount { get; set; }

    public void Serialize(NetWriter w) { w.WriteInt32(IngredientId); w.WriteInt32(Place); w.WriteInt32(Delta); w.WriteInt32(AuthoritativeCount); }
    public static IngredientsDeltaPacket Deserialize(ref NetReader r) => new()
    {
        IngredientId = r.ReadInt32(),
        Place = r.ReadInt32(),
        Delta = r.ReadInt32(),
        AuthoritativeCount = r.ReadInt32()
    };
}

// ===== 4. Scene, Blue Hole Map Roadmap & Time =====

public sealed class SceneTransitionPacket : INetPacket
{
    public PacketType Type => PacketType.SceneTransition;
    public uint SceneEpoch { get; set; }
    public string SceneName { get; set; } = string.Empty;
    public int SceneType { get; set; }
    public int TransitionType { get; set; }
    public int RandomSeed { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteUInt32(SceneEpoch);
        w.WriteString(SceneName, 128);
        w.WriteInt32(SceneType);
        w.WriteInt32(TransitionType);
        w.WriteInt32(RandomSeed);
    }

    public static SceneTransitionPacket Deserialize(ref NetReader r) => new()
    {
        SceneEpoch = r.ReadUInt32(),
        SceneName = r.ReadString(128),
        SceneType = r.ReadInt32(),
        TransitionType = r.ReadInt32(),
        RandomSeed = r.ReadInt32()
    };
}

public sealed class SceneLoadedPacket : INetPacket
{
    public PacketType Type => PacketType.SceneLoaded;
    public uint SceneEpoch { get; set; }
    public string SceneName { get; set; } = string.Empty;

    public void Serialize(NetWriter w) { w.WriteUInt32(SceneEpoch); w.WriteString(SceneName, 128); }
    public static SceneLoadedPacket Deserialize(ref NetReader r) => new() { SceneEpoch = r.ReadUInt32(), SceneName = r.ReadString(128) };
}

public sealed class MapRoadmapPacket : INetPacket
{
    public PacketType Type => PacketType.MapRoadmap;
    public uint SceneEpoch { get; set; }
    public int[] LayerSceneTids { get; set; } = Array.Empty<int>();
    public int FishSpawnSeed { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteUInt32(SceneEpoch);
        w.WriteInt32(FishSpawnSeed);
        var count = Math.Min(LayerSceneTids.Length, 32);
        w.WriteByte((byte)count);
        for (int i = 0; i < count; i++) w.WriteInt32(LayerSceneTids[i]);
    }

    public static MapRoadmapPacket Deserialize(ref NetReader r)
    {
        var p = new MapRoadmapPacket { SceneEpoch = r.ReadUInt32(), FishSpawnSeed = r.ReadInt32() };
        var count = Math.Min((int)r.ReadByte(), 32);
        p.LayerSceneTids = new int[count];
        for (int i = 0; i < count; i++) p.LayerSceneTids[i] = r.ReadInt32();
        return p;
    }
}

public sealed class AdditiveLayersPacket : INetPacket
{
    public PacketType Type => PacketType.AdditiveLayers;
    public uint SceneEpoch { get; set; }
    public ushort PeerId { get; set; }
    public int[] ActiveLayerTids { get; set; } = Array.Empty<int>();

    public void Serialize(NetWriter w)
    {
        w.WriteUInt32(SceneEpoch);
        w.WriteUInt16(PeerId);
        var count = Math.Min(ActiveLayerTids.Length, 32);
        w.WriteByte((byte)count);
        for (int i = 0; i < count; i++) w.WriteInt32(ActiveLayerTids[i]);
    }

    public static AdditiveLayersPacket Deserialize(ref NetReader r)
    {
        var p = new AdditiveLayersPacket { SceneEpoch = r.ReadUInt32(), PeerId = r.ReadUInt16() };
        var count = Math.Min((int)r.ReadByte(), 32);
        p.ActiveLayerTids = new int[count];
        for (int i = 0; i < count; i++) p.ActiveLayerTids[i] = r.ReadInt32();
        return p;
    }
}

public sealed class TimeScaleSyncPacket : INetPacket
{
    public PacketType Type => PacketType.TimeScaleSync;
    public float Scale { get; set; } = 1f;
    public bool GlobalPaused { get; set; }
    public string Reason { get; set; } = string.Empty;

    public void Serialize(NetWriter w) { w.WriteSingle(Scale); w.WriteBool(GlobalPaused); w.WriteString(Reason, 64); }
    public static TimeScaleSyncPacket Deserialize(ref NetReader r) => new()
    {
        Scale = r.ReadSingle(),
        GlobalPaused = r.ReadBool(),
        Reason = r.ReadString(64)
    };
}

public sealed class DayStateSyncPacket : INetPacket
{
    public PacketType Type => PacketType.DayStateSync;
    public int DayCount { get; set; }
    public int DayTimeState { get; set; }
    public float EveningRemainSeconds { get; set; }

    public void Serialize(NetWriter w) { w.WriteInt32(DayCount); w.WriteInt32(DayTimeState); w.WriteSingle(EveningRemainSeconds); }
    public static DayStateSyncPacket Deserialize(ref NetReader r) => new()
    {
        DayCount = r.ReadInt32(),
        DayTimeState = r.ReadInt32(),
        EveningRemainSeconds = r.ReadSingle()
    };
}

// ===== 5. Diver State, Weapons & Revive =====

public sealed class DiverTransformPacket : INetPacket
{
    public PacketType Type => PacketType.DiverTransform;
    public ushort PeerId { get; set; }
    public uint SceneEpoch { get; set; }
    public string SceneName { get; set; } = string.Empty;
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float Vx { get; set; }
    public float Vy { get; set; }
    public float RotationDeg { get; set; }
    public bool FlipX { get; set; }
    public int AnimStateHash { get; set; }
    public byte ModeFlags { get; set; } // bit0=diving, bit1=dashing, bit2=sushiBar, bit3=holdingDish

    public void Serialize(NetWriter w)
    {
        w.WriteUInt16(PeerId);
        w.WriteUInt32(SceneEpoch);
        w.WriteString(SceneName, 96);
        w.WriteSingle(X); w.WriteSingle(Y); w.WriteSingle(Z);
        w.WriteSingle(Vx); w.WriteSingle(Vy);
        w.WriteSingle(RotationDeg);
        w.WriteBool(FlipX);
        w.WriteInt32(AnimStateHash);
        w.WriteByte(ModeFlags);
    }

    public static DiverTransformPacket Deserialize(ref NetReader r) => new()
    {
        PeerId = r.ReadUInt16(),
        SceneEpoch = r.ReadUInt32(),
        SceneName = r.ReadString(96),
        X = r.ReadSingle(), Y = r.ReadSingle(), Z = r.ReadSingle(),
        Vx = r.ReadSingle(), Vy = r.ReadSingle(),
        RotationDeg = r.ReadSingle(),
        FlipX = r.ReadBool(),
        AnimStateHash = r.ReadInt32(),
        ModeFlags = r.ReadByte()
    };
}

public sealed class DiverVitalsPacket : INetPacket
{
    public PacketType Type => PacketType.DiverVitals;
    public ushort PeerId { get; set; }
    public float Oxygen { get; set; }
    public float MaxOxygen { get; set; }
    public float CargoWeight { get; set; }
    public int WeaponTid { get; set; }
    public int Ammo { get; set; }
    public int MaxAmmo { get; set; }
    public bool IsDowned { get; set; }
    public bool IsDead { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteUInt16(PeerId);
        w.WriteSingle(Oxygen); w.WriteSingle(MaxOxygen);
        w.WriteSingle(CargoWeight);
        w.WriteInt32(WeaponTid); w.WriteInt32(Ammo); w.WriteInt32(MaxAmmo);
        w.WriteBool(IsDowned); w.WriteBool(IsDead);
    }

    public static DiverVitalsPacket Deserialize(ref NetReader r) => new()
    {
        PeerId = r.ReadUInt16(),
        Oxygen = r.ReadSingle(), MaxOxygen = r.ReadSingle(),
        CargoWeight = r.ReadSingle(),
        WeaponTid = r.ReadInt32(), Ammo = r.ReadInt32(), MaxAmmo = r.ReadInt32(),
        IsDowned = r.ReadBool(), IsDead = r.ReadBool()
    };
}

public sealed class DiverWeaponActionPacket : INetPacket
{
    public PacketType Type => PacketType.DiverWeaponAction;
    public ushort PeerId { get; set; }
    public byte ActionKind { get; set; } // 0=GunFire, 1=MeleeSwing, 2=SubHelperUse
    public int WeaponTid { get; set; }
    public float OriginX { get; set; }
    public float OriginY { get; set; }
    public float DirX { get; set; }
    public float DirY { get; set; }
    public int Damage { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteUInt16(PeerId);
        w.WriteByte(ActionKind);
        w.WriteInt32(WeaponTid);
        w.WriteSingle(OriginX); w.WriteSingle(OriginY);
        w.WriteSingle(DirX); w.WriteSingle(DirY);
        w.WriteInt32(Damage);
    }

    public static DiverWeaponActionPacket Deserialize(ref NetReader r) => new()
    {
        PeerId = r.ReadUInt16(),
        ActionKind = r.ReadByte(),
        WeaponTid = r.ReadInt32(),
        OriginX = r.ReadSingle(), OriginY = r.ReadSingle(),
        DirX = r.ReadSingle(), DirY = r.ReadSingle(),
        Damage = r.ReadInt32()
    };
}

public sealed class DiverHarpoonEventPacket : INetPacket
{
    public PacketType Type => PacketType.DiverHarpoonEvent;
    public ushort PeerId { get; set; }
    public byte HarpoonState { get; set; } // HarpoonActionState
    public float OriginX { get; set; }
    public float OriginY { get; set; }
    public float TipX { get; set; }
    public float TipY { get; set; }
    public uint HookedFishId { get; set; }
    public int HarpoonHeadTid { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteUInt16(PeerId);
        w.WriteByte(HarpoonState);
        w.WriteSingle(OriginX); w.WriteSingle(OriginY);
        w.WriteSingle(TipX); w.WriteSingle(TipY);
        w.WriteUInt32(HookedFishId);
        w.WriteInt32(HarpoonHeadTid);
    }

    public static DiverHarpoonEventPacket Deserialize(ref NetReader r) => new()
    {
        PeerId = r.ReadUInt16(),
        HarpoonState = r.ReadByte(),
        OriginX = r.ReadSingle(), OriginY = r.ReadSingle(),
        TipX = r.ReadSingle(), TipY = r.ReadSingle(),
        HookedFishId = r.ReadUInt32(),
        HarpoonHeadTid = r.ReadInt32()
    };
}

public sealed class DiverReviveEventPacket : INetPacket
{
    public PacketType Type => PacketType.DiverReviveEvent;
    public ushort TargetPeerId { get; set; }
    public ushort HelperPeerId { get; set; }
    public byte Phase { get; set; } // 0=Downed, 1=RevivingProgress, 2=Revived, 3=OxygenShared
    public float ProgressOrOxygen { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteUInt16(TargetPeerId);
        w.WriteUInt16(HelperPeerId);
        w.WriteByte(Phase);
        w.WriteSingle(ProgressOrOxygen);
    }

    public static DiverReviveEventPacket Deserialize(ref NetReader r) => new()
    {
        TargetPeerId = r.ReadUInt16(),
        HelperPeerId = r.ReadUInt16(),
        Phase = r.ReadByte(),
        ProgressOrOxygen = r.ReadSingle()
    };
}

public sealed class DiverLootEventPacket : INetPacket
{
    public PacketType Type => PacketType.DiverLootEvent;
    public ushort PeerId { get; set; }
    public int ItemTid { get; set; }
    public int Count { get; set; }
    public int Grade { get; set; }

    public void Serialize(NetWriter w) { w.WriteUInt16(PeerId); w.WriteInt32(ItemTid); w.WriteInt32(Count); w.WriteInt32(Grade); }
    public static DiverLootEventPacket Deserialize(ref NetReader r) => new()
    {
        PeerId = r.ReadUInt16(),
        ItemTid = r.ReadInt32(),
        Count = r.ReadInt32(),
        Grade = r.ReadInt32()
    };
}

public struct DiverSpriteLayer
{
    public uint SpriteHash;
    public float OffsetX;
    public float OffsetY;
    public float OffsetZ;
    public float RotationDeg;
    public float ScaleX;
    public float ScaleY;
    public bool FlipX;
    public bool FlipY;
    public int SortingLayerId;
    public int SortingOrder;
}

public sealed class DiverVisualPacket : INetPacket
{
    public PacketType Type => PacketType.DiverVisual;
    public ushort PeerId { get; set; }
    public string SceneName { get; set; } = string.Empty;
    public DiverSpriteLayer[] Layers { get; set; } = Array.Empty<DiverSpriteLayer>();

    public void Serialize(NetWriter w)
    {
        w.WriteUInt16(PeerId);
        w.WriteString(SceneName, 96);
        var count = Math.Min(Layers.Length, 24);
        w.WriteByte((byte)count);
        for (int i = 0; i < count; i++)
        {
            var l = Layers[i];
            w.WriteUInt32(l.SpriteHash);
            w.WriteSingle(l.OffsetX); w.WriteSingle(l.OffsetY); w.WriteSingle(l.OffsetZ);
            w.WriteSingle(l.RotationDeg);
            w.WriteSingle(l.ScaleX); w.WriteSingle(l.ScaleY);
            w.WriteBool(l.FlipX); w.WriteBool(l.FlipY);
            w.WriteInt32(l.SortingLayerId);
            w.WriteInt32(l.SortingOrder);
        }
    }

    public static DiverVisualPacket Deserialize(ref NetReader r)
    {
        var p = new DiverVisualPacket
        {
            PeerId = r.ReadUInt16(),
            SceneName = r.ReadString(96)
        };
        var count = Math.Min((int)r.ReadByte(), 24);
        p.Layers = new DiverSpriteLayer[count];
        for (int i = 0; i < count; i++)
        {
            p.Layers[i] = new DiverSpriteLayer
            {
                SpriteHash = r.ReadUInt32(),
                OffsetX = r.ReadSingle(), OffsetY = r.ReadSingle(), OffsetZ = r.ReadSingle(),
                RotationDeg = r.ReadSingle(),
                ScaleX = r.ReadSingle(), ScaleY = r.ReadSingle(),
                FlipX = r.ReadBool(), FlipY = r.ReadBool(),
                SortingLayerId = r.ReadInt32(),
                SortingOrder = r.ReadInt32()
            };
        }
        return p;
    }
}

// ===== 6. World Interactions, Fish & Bosses =====

public sealed class WorldInteractionRequestPacket : INetPacket
{
    public PacketType Type => PacketType.WorldInteractionRequest;
    public uint SceneEpoch { get; set; }
    public uint ObjectId { get; set; }
    public byte Kind { get; set; } // 0=Pickup, 1=Chest, 2=EscapePod, 3=EscapeMirror, 4=Gimmick, 5=Generic
    public bool IsSubInteract { get; set; }

    public void Serialize(NetWriter w) { w.WriteUInt32(SceneEpoch); w.WriteUInt32(ObjectId); w.WriteByte(Kind); w.WriteBool(IsSubInteract); }
    public static WorldInteractionRequestPacket Deserialize(ref NetReader r) => new()
    {
        SceneEpoch = r.ReadUInt32(),
        ObjectId = r.ReadUInt32(),
        Kind = r.ReadByte(),
        IsSubInteract = r.ReadBool()
    };
}

public sealed class WorldInteractionResultPacket : INetPacket
{
    public PacketType Type => PacketType.WorldInteractionResult;
    public uint SceneEpoch { get; set; }
    public uint ObjectId { get; set; }
    public ushort GrantedPeerId { get; set; }
    public bool Approved { get; set; }
    public bool Consumed { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteUInt32(SceneEpoch);
        w.WriteUInt32(ObjectId);
        w.WriteUInt16(GrantedPeerId);
        w.WriteBool(Approved);
        w.WriteBool(Consumed);
    }

    public static WorldInteractionResultPacket Deserialize(ref NetReader r) => new()
    {
        SceneEpoch = r.ReadUInt32(),
        ObjectId = r.ReadUInt32(),
        GrantedPeerId = r.ReadUInt16(),
        Approved = r.ReadBool(),
        Consumed = r.ReadBool()
    };
}

public sealed class WorldObjectStatePacket : INetPacket
{
    public PacketType Type => PacketType.WorldObjectState;
    public uint SceneEpoch { get; set; }
    public uint ObjectId { get; set; }
    public int StateValue { get; set; }
    public bool Active { get; set; }

    public void Serialize(NetWriter w) { w.WriteUInt32(SceneEpoch); w.WriteUInt32(ObjectId); w.WriteInt32(StateValue); w.WriteBool(Active); }
    public static WorldObjectStatePacket Deserialize(ref NetReader r) => new()
    {
        SceneEpoch = r.ReadUInt32(),
        ObjectId = r.ReadUInt32(),
        StateValue = r.ReadInt32(),
        Active = r.ReadBool()
    };
}

public struct FishSnapshotEntry
{
    public uint FishId;
    public int FishTid;
    public float X;
    public float Y;
    public float Vx;
    public float Vy;
    public float RotationDeg;
    public bool FlipX;
    public float Hp;
    public float MaxHp;
    public byte Flags; // bit0=dead, bit1=corpse, bit2=hooked, bit3=captured
    public ushort HookedByPeerId;
}

public sealed class FishSnapshotBatchPacket : INetPacket
{
    public PacketType Type => PacketType.FishSnapshotBatch;
    public uint SceneEpoch { get; set; }
    public uint Tick { get; set; }
    public FishSnapshotEntry[] Entries { get; set; } = Array.Empty<FishSnapshotEntry>();

    public void Serialize(NetWriter w)
    {
        w.WriteUInt32(SceneEpoch);
        w.WriteUInt32(Tick);
        var count = Math.Min(Entries.Length, 24);
        w.WriteByte((byte)count);
        for (int i = 0; i < count; i++)
        {
            var e = Entries[i];
            w.WriteUInt32(e.FishId);
            w.WriteInt32(e.FishTid);
            w.WriteSingle(e.X); w.WriteSingle(e.Y);
            w.WriteSingle(e.Vx); w.WriteSingle(e.Vy);
            w.WriteSingle(e.RotationDeg);
            w.WriteBool(e.FlipX);
            w.WriteSingle(e.Hp); w.WriteSingle(e.MaxHp);
            w.WriteByte(e.Flags);
            w.WriteUInt16(e.HookedByPeerId);
        }
    }

    public static FishSnapshotBatchPacket Deserialize(ref NetReader r)
    {
        var p = new FishSnapshotBatchPacket { SceneEpoch = r.ReadUInt32(), Tick = r.ReadUInt32() };
        var count = Math.Min((int)r.ReadByte(), 24);
        p.Entries = new FishSnapshotEntry[count];
        for (int i = 0; i < count; i++)
        {
            p.Entries[i] = new FishSnapshotEntry
            {
                FishId = r.ReadUInt32(),
                FishTid = r.ReadInt32(),
                X = r.ReadSingle(), Y = r.ReadSingle(),
                Vx = r.ReadSingle(), Vy = r.ReadSingle(),
                RotationDeg = r.ReadSingle(),
                FlipX = r.ReadBool(),
                Hp = r.ReadSingle(), MaxHp = r.ReadSingle(),
                Flags = r.ReadByte(),
                HookedByPeerId = r.ReadUInt16()
            };
        }
        return p;
    }
}

public sealed class FishDamageRequestPacket : INetPacket
{
    public PacketType Type => PacketType.FishDamageRequest;
    public uint SceneEpoch { get; set; }
    public uint FishId { get; set; }
    public float Damage { get; set; }
    public int AttackType { get; set; }
    public int WeaponTid { get; set; }
    public bool IsHarpoonHook { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteUInt32(SceneEpoch);
        w.WriteUInt32(FishId);
        w.WriteSingle(Damage);
        w.WriteInt32(AttackType);
        w.WriteInt32(WeaponTid);
        w.WriteBool(IsHarpoonHook);
    }

    public static FishDamageRequestPacket Deserialize(ref NetReader r) => new()
    {
        SceneEpoch = r.ReadUInt32(),
        FishId = r.ReadUInt32(),
        Damage = r.ReadSingle(),
        AttackType = r.ReadInt32(),
        WeaponTid = r.ReadInt32(),
        IsHarpoonHook = r.ReadBool()
    };
}

public sealed class FishLifecyclePacket : INetPacket
{
    public PacketType Type => PacketType.FishLifecycle;
    public uint SceneEpoch { get; set; }
    public uint FishId { get; set; }
    public byte EventKind { get; set; } // 0=Died, 1=Looted, 2=CapturedNet, 3=Despawned
    public ushort ActorPeerId { get; set; }
    public int Grade { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteUInt32(SceneEpoch);
        w.WriteUInt32(FishId);
        w.WriteByte(EventKind);
        w.WriteUInt16(ActorPeerId);
        w.WriteInt32(Grade);
    }

    public static FishLifecyclePacket Deserialize(ref NetReader r) => new()
    {
        SceneEpoch = r.ReadUInt32(),
        FishId = r.ReadUInt32(),
        EventKind = r.ReadByte(),
        ActorPeerId = r.ReadUInt16(),
        Grade = r.ReadInt32()
    };
}

public sealed class BossSnapshotPacket : INetPacket
{
    public PacketType Type => PacketType.BossSnapshot;
    public uint SceneEpoch { get; set; }
    public uint BossId { get; set; }
    public string BossTypeName { get; set; } = string.Empty;
    public float X { get; set; }
    public float Y { get; set; }
    public float RotationDeg { get; set; }
    public float Hp { get; set; }
    public float MaxHp { get; set; }
    public int StateHash { get; set; }
    public bool IsAngry { get; set; }
    public bool IsDead { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteUInt32(SceneEpoch);
        w.WriteUInt32(BossId);
        w.WriteString(BossTypeName, 96);
        w.WriteSingle(X); w.WriteSingle(Y); w.WriteSingle(RotationDeg);
        w.WriteSingle(Hp); w.WriteSingle(MaxHp);
        w.WriteInt32(StateHash);
        w.WriteBool(IsAngry); w.WriteBool(IsDead);
    }

    public static BossSnapshotPacket Deserialize(ref NetReader r) => new()
    {
        SceneEpoch = r.ReadUInt32(),
        BossId = r.ReadUInt32(),
        BossTypeName = r.ReadString(96),
        X = r.ReadSingle(), Y = r.ReadSingle(), RotationDeg = r.ReadSingle(),
        Hp = r.ReadSingle(), MaxHp = r.ReadSingle(),
        StateHash = r.ReadInt32(),
        IsAngry = r.ReadBool(), IsDead = r.ReadBool()
    };
}

public sealed class BossDamageRequestPacket : INetPacket
{
    public PacketType Type => PacketType.BossDamageRequest;
    public uint SceneEpoch { get; set; }
    public uint BossId { get; set; }
    public float Damage { get; set; }
    public int AttackType { get; set; }
    public string WeakPointName { get; set; } = string.Empty;

    public void Serialize(NetWriter w)
    {
        w.WriteUInt32(SceneEpoch);
        w.WriteUInt32(BossId);
        w.WriteSingle(Damage);
        w.WriteInt32(AttackType);
        w.WriteString(WeakPointName, 64);
    }

    public static BossDamageRequestPacket Deserialize(ref NetReader r) => new()
    {
        SceneEpoch = r.ReadUInt32(),
        BossId = r.ReadUInt32(),
        Damage = r.ReadSingle(),
        AttackType = r.ReadInt32(),
        WeakPointName = r.ReadString(64)
    };
}

public sealed class BossEventPacket : INetPacket
{
    public PacketType Type => PacketType.BossEvent;
    public uint SceneEpoch { get; set; }
    public uint BossId { get; set; }
    public byte EventKind { get; set; } // 0=PhaseChanged, 1=AnimatorTrigger, 2=Died, 3=Retry
    public string TriggerName { get; set; } = string.Empty;

    public void Serialize(NetWriter w) { w.WriteUInt32(SceneEpoch); w.WriteUInt32(BossId); w.WriteByte(EventKind); w.WriteString(TriggerName, 64); }
    public static BossEventPacket Deserialize(ref NetReader r) => new()
    {
        SceneEpoch = r.ReadUInt32(),
        BossId = r.ReadUInt32(),
        EventKind = r.ReadByte(),
        TriggerName = r.ReadString(64)
    };
}

// ===== 7. Sushi Bar & Story =====

public sealed class SushiShiftStatePacket : INetPacket
{
    public PacketType Type => PacketType.SushiShiftState;
    public byte Phase { get; set; } // 0=Prep, 1=Open, 2=LastSpurt, 3=Closed
    public float WasabiAmount { get; set; }
    public int TotalRevenue { get; set; }
    public int ServedCount { get; set; }

    public void Serialize(NetWriter w) { w.WriteByte(Phase); w.WriteSingle(WasabiAmount); w.WriteInt32(TotalRevenue); w.WriteInt32(ServedCount); }
    public static SushiShiftStatePacket Deserialize(ref NetReader r) => new()
    {
        Phase = r.ReadByte(),
        WasabiAmount = r.ReadSingle(),
        TotalRevenue = r.ReadInt32(),
        ServedCount = r.ReadInt32()
    };
}

public struct SushiCustomerEntry
{
    public int SeatNumber;
    public int CustomerTid;
    public byte State;
    public int OrderedRecipeId;
    public int OrderedDrinkQte;
    public ushort ServingPeerId;
    public bool HasTrash;
}

public sealed class SushiCustomerBatchPacket : INetPacket
{
    public PacketType Type => PacketType.SushiCustomerBatch;
    public SushiCustomerEntry[] Seats { get; set; } = Array.Empty<SushiCustomerEntry>();

    public void Serialize(NetWriter w)
    {
        var count = Math.Min(Seats.Length, 20);
        w.WriteByte((byte)count);
        for (int i = 0; i < count; i++)
        {
            var s = Seats[i];
            w.WriteInt32(s.SeatNumber);
            w.WriteInt32(s.CustomerTid);
            w.WriteByte(s.State);
            w.WriteInt32(s.OrderedRecipeId);
            w.WriteInt32(s.OrderedDrinkQte);
            w.WriteUInt16(s.ServingPeerId);
            w.WriteBool(s.HasTrash);
        }
    }

    public static SushiCustomerBatchPacket Deserialize(ref NetReader r)
    {
        var count = Math.Min((int)r.ReadByte(), 20);
        var p = new SushiCustomerBatchPacket { Seats = new SushiCustomerEntry[count] };
        for (int i = 0; i < count; i++)
        {
            p.Seats[i] = new SushiCustomerEntry
            {
                SeatNumber = r.ReadInt32(),
                CustomerTid = r.ReadInt32(),
                State = r.ReadByte(),
                OrderedRecipeId = r.ReadInt32(),
                OrderedDrinkQte = r.ReadInt32(),
                ServingPeerId = r.ReadUInt16(),
                HasTrash = r.ReadBool()
            };
        }
        return p;
    }
}

public struct SushiOrderItem
{
    public uint OrderInstanceId;
    public int RecipeId;
    public byte Status; // 0=Queued, 1=Cooking, 2=ReadyOnCounter, 3=PickedUp
    public ushort ClaimedByPeerId;
}

public sealed class SushiOrderQueuePacket : INetPacket
{
    public PacketType Type => PacketType.SushiOrderQueue;
    public SushiOrderItem[] Orders { get; set; } = Array.Empty<SushiOrderItem>();

    public void Serialize(NetWriter w)
    {
        var count = Math.Min(Orders.Length, 24);
        w.WriteByte((byte)count);
        for (int i = 0; i < count; i++)
        {
            w.WriteUInt32(Orders[i].OrderInstanceId);
            w.WriteInt32(Orders[i].RecipeId);
            w.WriteByte(Orders[i].Status);
            w.WriteUInt16(Orders[i].ClaimedByPeerId);
        }
    }

    public static SushiOrderQueuePacket Deserialize(ref NetReader r)
    {
        var count = Math.Min((int)r.ReadByte(), 24);
        var p = new SushiOrderQueuePacket { Orders = new SushiOrderItem[count] };
        for (int i = 0; i < count; i++)
        {
            p.Orders[i] = new SushiOrderItem
            {
                OrderInstanceId = r.ReadUInt32(),
                RecipeId = r.ReadInt32(),
                Status = r.ReadByte(),
                ClaimedByPeerId = r.ReadUInt16()
            };
        }
        return p;
    }
}

public sealed class SushiActionRequestPacket : INetPacket
{
    public PacketType Type => PacketType.SushiActionRequest;
    public byte ActionKind { get; set; } // 0=ClaimDish, 1=ServeDish, 2=StartDrinkQte, 3=CompleteDrinkQte, 4=CleanTable, 5=GrateWasabi, 6=DiscardDish
    public uint OrderInstanceId { get; set; }
    public int SeatNumber { get; set; }
    public int QualityScore { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteByte(ActionKind);
        w.WriteUInt32(OrderInstanceId);
        w.WriteInt32(SeatNumber);
        w.WriteInt32(QualityScore);
    }

    public static SushiActionRequestPacket Deserialize(ref NetReader r) => new()
    {
        ActionKind = r.ReadByte(),
        OrderInstanceId = r.ReadUInt32(),
        SeatNumber = r.ReadInt32(),
        QualityScore = r.ReadInt32()
    };
}

public sealed class SushiActionResultPacket : INetPacket
{
    public PacketType Type => PacketType.SushiActionResult;
    public ushort ActorPeerId { get; set; }
    public byte ActionKind { get; set; }
    public uint OrderInstanceId { get; set; }
    public int SeatNumber { get; set; }
    public bool Approved { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteUInt16(ActorPeerId);
        w.WriteByte(ActionKind);
        w.WriteUInt32(OrderInstanceId);
        w.WriteInt32(SeatNumber);
        w.WriteBool(Approved);
    }

    public static SushiActionResultPacket Deserialize(ref NetReader r) => new()
    {
        ActorPeerId = r.ReadUInt16(),
        ActionKind = r.ReadByte(),
        OrderInstanceId = r.ReadUInt32(),
        SeatNumber = r.ReadInt32(),
        Approved = r.ReadBool()
    };
}

public sealed class StoryEventPacket : INetPacket
{
    public PacketType Type => PacketType.StoryEvent;
    public byte Kind { get; set; } // 0=ScenarioStart, 1=ScenarioFinish, 2=TutorialSkip
    public string BundleId { get; set; } = string.Empty;

    public void Serialize(NetWriter w) { w.WriteByte(Kind); w.WriteString(BundleId, 128); }
    public static StoryEventPacket Deserialize(ref NetReader r) => new() { Kind = r.ReadByte(), BundleId = r.ReadString(128) };
}

public sealed class DialogueSyncPacket : INetPacket
{
    public PacketType Type => PacketType.DialogueSync;
    public string BundleId { get; set; } = string.Empty;
    public int NodeIndex { get; set; }
    public byte Action { get; set; } // 0=Start, 1=Advance, 2=ChoiceSelected, 3=Skip, 4=Finish
    public int ChoiceIndex { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteString(BundleId, 128);
        w.WriteInt32(NodeIndex);
        w.WriteByte(Action);
        w.WriteInt32(ChoiceIndex);
    }

    public static DialogueSyncPacket Deserialize(ref NetReader r) => new()
    {
        BundleId = r.ReadString(128),
        NodeIndex = r.ReadInt32(),
        Action = r.ReadByte(),
        ChoiceIndex = r.ReadInt32()
    };
}

public sealed class DialogueChoicePacket : INetPacket
{
    public PacketType Type => PacketType.DialogueChoice;
    public string BundleId { get; set; } = string.Empty;
    public int ChoiceIndex { get; set; }
    public bool IsAdvanceVote { get; set; }

    public void Serialize(NetWriter w) { w.WriteString(BundleId, 128); w.WriteInt32(ChoiceIndex); w.WriteBool(IsAdvanceVote); }
    public static DialogueChoicePacket Deserialize(ref NetReader r) => new()
    {
        BundleId = r.ReadString(128),
        ChoiceIndex = r.ReadInt32(),
        IsAdvanceVote = r.ReadBool()
    };
}

public sealed class MissionSyncPacket : INetPacket
{
    public PacketType Type => PacketType.MissionSync;
    public int MissionTid { get; set; }
    public int State { get; set; }
    public int ProgressValue { get; set; }

    public void Serialize(NetWriter w) { w.WriteInt32(MissionTid); w.WriteInt32(State); w.WriteInt32(ProgressValue); }
    public static MissionSyncPacket Deserialize(ref NetReader r) => new()
    {
        MissionTid = r.ReadInt32(),
        State = r.ReadInt32(),
        ProgressValue = r.ReadInt32()
    };
}

public sealed class TimelineSyncPacket : INetPacket
{
    public PacketType Type => PacketType.TimelineSync;
    public int TimelineTid { get; set; }
    public byte Action { get; set; } // 0=Play, 1=Finish, 2=Skip

    public void Serialize(NetWriter w) { w.WriteInt32(TimelineTid); w.WriteByte(Action); }
    public static TimelineSyncPacket Deserialize(ref NetReader r) => new() { TimelineTid = r.ReadInt32(), Action = r.ReadByte() };
}

public sealed class MissionProgressPacket : INetPacket
{
    public PacketType Type => PacketType.MissionProgress;
    public int ClearType { get; set; }
    public int Target { get; set; }
    public int Count { get; set; }
    public bool IsSet { get; set; }

    public void Serialize(NetWriter w) { w.WriteInt32(ClearType); w.WriteInt32(Target); w.WriteInt32(Count); w.WriteBool(IsSet); }
    public static MissionProgressPacket Deserialize(ref NetReader r) => new()
    {
        ClearType = r.ReadInt32(),
        Target = r.ReadInt32(),
        Count = r.ReadInt32(),
        IsSet = r.ReadBool()
    };
}

public sealed class WorldProgressionPacket : INetPacket
{
    public PacketType Type => PacketType.WorldProgression;
    // 0=UnlockMissionTask, 1=UnlockSnsGrade, 2=CookstaLikes, 3=WeatherChange, 4=GlobalSignalSend, 5=GlobalSignalRemove
    public byte Kind { get; set; }
    public int IntParam1 { get; set; }
    public int IntParam2 { get; set; }

    public void Serialize(NetWriter w) { w.WriteByte(Kind); w.WriteInt32(IntParam1); w.WriteInt32(IntParam2); }
    public static WorldProgressionPacket Deserialize(ref NetReader r) => new()
    {
        Kind = r.ReadByte(),
        IntParam1 = r.ReadInt32(),
        IntParam2 = r.ReadInt32()
    };
}

public sealed class SushiMenuSyncPacket : INetPacket
{
    public PacketType Type => PacketType.SushiMenuSync;
    public int SlotId { get; set; }
    public int RecipeId { get; set; }
    public int Place { get; set; }
    public int Amount { get; set; }
    public bool IsRemove { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteInt32(SlotId);
        w.WriteInt32(RecipeId);
        w.WriteInt32(Place);
        w.WriteInt32(Amount);
        w.WriteBool(IsRemove);
    }

    public static SushiMenuSyncPacket Deserialize(ref NetReader r) => new()
    {
        SlotId = r.ReadInt32(),
        RecipeId = r.ReadInt32(),
        Place = r.ReadInt32(),
        Amount = r.ReadInt32(),
        IsRemove = r.ReadBool()
    };
}

public sealed class MinigameStatePacket : INetPacket
{
    public PacketType Type => PacketType.MinigameState;
    public ushort PeerId { get; set; }
    public string ActivityName { get; set; } = string.Empty;
    public int Seed { get; set; }
    public bool IsActive { get; set; }
    public bool Success { get; set; }
    public int Score { get; set; }

    public void Serialize(NetWriter w)
    {
        w.WriteUInt16(PeerId);
        w.WriteString(ActivityName, 48);
        w.WriteInt32(Seed);
        w.WriteBool(IsActive);
        w.WriteBool(Success);
        w.WriteInt32(Score);
    }

    public static MinigameStatePacket Deserialize(ref NetReader r) => new()
    {
        PeerId = r.ReadUInt16(),
        ActivityName = r.ReadString(48),
        Seed = r.ReadInt32(),
        IsActive = r.ReadBool(),
        Success = r.ReadBool(),
        Score = r.ReadInt32()
    };
}
