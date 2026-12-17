namespace CoopDivers.Core.Protocol;

public enum PacketType : byte
{
    // 0x01 - 0x0F: Handshake & Session Lifecycle
    Hello = 0x01,
    HelloAck = 0x02,
    Disconnect = 0x03,
    Heartbeat = 0x04,
    HeartbeatAck = 0x05,

    // 0x10 - 0x1F: Lobby, Roster & Chat
    LobbyState = 0x10,
    LobbyReady = 0x11,
    LobbyStart = 0x12,
    ChatMessage = 0x13,

    // 0x20 - 0x2F: Save Bundle & Shared Economy
    SaveChunk = 0x20,
    SaveAck = 0x21,
    EconomyDelta = 0x22,
    IngredientsDelta = 0x23,

    // 0x30 - 0x3F: Scene, Blue Hole Map Roadmap & Time
    SceneTransition = 0x30,
    SceneLoaded = 0x31,
    MapRoadmap = 0x32,
    AdditiveLayers = 0x33,
    TimeScaleSync = 0x34,
    DayStateSync = 0x35,

    // 0x40 - 0x4F: Diver Transform, Visuals, Vitals, Weapons & Revive
    DiverTransform = 0x40,
    DiverVitals = 0x41,
    DiverWeaponAction = 0x42,
    DiverHarpoonEvent = 0x43,
    DiverReviveEvent = 0x44,
    DiverLootEvent = 0x45,
    DiverVisual = 0x46,

    // 0x50 - 0x5F: World Objects, Interactions, Fish & Bosses
    WorldInteractionRequest = 0x50,
    WorldInteractionResult = 0x51,
    WorldObjectState = 0x52,
    FishSnapshotBatch = 0x53,
    FishDamageRequest = 0x54,
    FishLifecycle = 0x55,
    BossSnapshot = 0x56,
    BossDamageRequest = 0x57,
    BossEvent = 0x58,

    // 0x60 - 0x6F: Sushi Bar & Story/Dialogue/Missions
    SushiShiftState = 0x60,
    SushiCustomerBatch = 0x61,
    SushiOrderQueue = 0x62,
    SushiActionRequest = 0x63,
    SushiActionResult = 0x64,
    StoryEvent = 0x65,
    DialogueSync = 0x66,
    DialogueChoice = 0x67,
    MissionSync = 0x68,
    TimelineSync = 0x69,
    MissionProgress = 0x6A,
    WorldProgression = 0x6B,
    SushiMenuSync = 0x6C,
    MinigameState = 0x6D
}
