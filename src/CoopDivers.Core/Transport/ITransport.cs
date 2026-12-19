using System;

namespace CoopDivers.Core.Transport;

public readonly struct PeerId : IEquatable<PeerId>, IComparable<PeerId>
{
    public static readonly PeerId None = new(0);
    public static readonly PeerId Host = new(1);

    public ushort Value { get; }

    public PeerId(ushort value) => Value = value;
    public bool IsValid => Value != 0;
    public bool Equals(PeerId other) => Value == other.Value;
    public int CompareTo(PeerId other) => Value.CompareTo(other.Value);
    public override bool Equals(object? obj) => obj is PeerId other && Equals(other);
    public override int GetHashCode() => Value;
    public override string ToString() => $"Peer#{Value}";
    public static bool operator ==(PeerId left, PeerId right) => left.Value == right.Value;
    public static bool operator !=(PeerId left, PeerId right) => left.Value != right.Value;
}

public enum DeliveryChannel : byte
{
    Unreliable = 0,
    ReliableOrdered = 1
}

public enum TransportEventType : byte
{
    PeerConnected,
    PeerDisconnected,
    DataReceived
}

public readonly struct TransportEvent
{
    public TransportEventType Type { get; }
    public PeerId PeerId { get; }
    public byte[] Payload { get; }
    public string Reason { get; }

    public TransportEvent(TransportEventType type, PeerId peerId, byte[]? payload = null, string? reason = null)
    {
        Type = type;
        PeerId = peerId;
        Payload = payload ?? Array.Empty<byte>();
        Reason = reason ?? string.Empty;
    }
}

public interface ITransport : IDisposable
{
    bool IsRunning { get; }
    bool IsServer { get; }
    string EndpointSummary { get; }

    void StartHost(int portOrChannel);
    void StartClient(string address, int portOrChannel);
    void Stop();
    void Poll(double nowSeconds);
    bool TryDequeueEvent(out TransportEvent evt);
    void Send(PeerId peer, byte[] payload, DeliveryChannel channel);
    void DisconnectPeer(PeerId peer, string reason);
}
