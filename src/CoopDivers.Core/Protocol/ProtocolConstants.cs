namespace CoopDivers.Core.Protocol;

public static class ProtocolConstants
{
    public const uint Magic = 0x44544432; // "DTD2"
    public const ushort ProtocolVersion = 2;
    public const int DefaultMaxPlayers = 4;
    public const int HardMaxPlayers = 8;
    public const int MaxPacketBytes = 1200;
    public const int MaxSaveChunkBytes = 900;
    public const int MaxSaveBundleBytes = 16 * 1024 * 1024;
    public const int MaxPlayerNameLength = 32;
    public const int MaxChatMessageLength = 256;
    public const int DefaultUdpPort = 27777;
    public const float HeartbeatIntervalSeconds = 1.0f;
    public const float PeerTimeoutSeconds = 12.0f;
}
