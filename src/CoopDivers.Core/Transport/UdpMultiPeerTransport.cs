using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using CoopDivers.Core.Protocol;

namespace CoopDivers.Core.Transport;

/// <summary>
/// Multi-peer UDP transport supporting 1 Host + up to HardMaxPlayers-1 Clients with
/// per-peer reliable-ordered delivery, ACK/retransmission, and clean disconnect handling.
/// Wire frame: [byte kind: 0=Unreliable, 1=Reliable, 2=Ack, 3=Connect, 4=Disconnect] [uint seq] [payload...]
/// </summary>
public sealed class UdpMultiPeerTransport : ITransport
{
    private const byte FrameUnreliable = 0;
    private const byte FrameReliable = 1;
    private const byte FrameAck = 2;
    private const byte FrameConnect = 3;
    private const byte FrameDisconnect = 4;
    private const int HeaderSize = 5;
    private const double RetransmitInterval = 0.25;
    private const int MaxRetransmits = 24;

    private sealed class PendingReliable
    {
        public uint Seq;
        public byte[] WireFrame = Array.Empty<byte>();
        public double LastSent;
        public int Attempts;
    }

    private sealed class PeerChannel
    {
        public PeerId Id;
        public IPEndPoint EndPoint = null!;
        public uint NextSendSeq = 1;
        public uint ExpectedRecvSeq = 1;
        public double LastHeard;
        public readonly Queue<PendingReliable> InFlight = new();
        public readonly SortedDictionary<uint, byte[]> OutOfOrder = new();
    }

    private UdpClient? _udp;
    private readonly ConcurrentQueue<(IPEndPoint Ep, byte[] Data)> _rawIncoming = new();
    private readonly Queue<TransportEvent> _events = new();
    private readonly Dictionary<PeerId, PeerChannel> _peers = new();
    private readonly Dictionary<string, PeerId> _endpointToPeer = new();
    private ushort _nextPeerId = 2;
    private bool _running;
    private bool _isServer;
    private bool _clientConnected;
    private double _lastConnectAttempt;
    private IPEndPoint? _hostEndpoint;

    public bool IsRunning => _running;
    public bool IsServer => _isServer;
    public string EndpointSummary { get; private set; } = "stopped";
    public int BoundPort { get; private set; }

    public void StartHost(int port)
    {
        Stop();
        _udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
        ConfigureSocket(_udp);
        BoundPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        _isServer = true;
        _running = true;
        _nextPeerId = 2;
        EndpointSummary = $"udp-host:{BoundPort}";
        BeginReceive();
    }

    public void StartClient(string address, int port)
    {
        Stop();
        var ip = IPAddress.TryParse(address, out var parsed)
            ? parsed
            : Dns.GetHostAddresses(address)[0];
        _hostEndpoint = new IPEndPoint(ip, port);
        _udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        ConfigureSocket(_udp);
        BoundPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        _isServer = false;
        _running = true;
        _clientConnected = false;
        _lastConnectAttempt = -10.0;
        EndpointSummary = $"udp-client->{_hostEndpoint}";
        var hostChan = new PeerChannel { Id = PeerId.Host, EndPoint = _hostEndpoint, LastHeard = 0 };
        _peers[PeerId.Host] = hostChan;
        _endpointToPeer[_hostEndpoint.ToString()] = PeerId.Host;
        BeginReceive();
    }

    private static void ConfigureSocket(UdpClient udp)
    {
        try
        {
            // Prevent Windows ICMP Port Unreachable (SIO_UDP_CONNRESET) from killing ReceiveAsync.
            const int SIO_UDP_CONNRESET = -1744830452;
            udp.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
        }
        catch { }
    }

    private void BeginReceive()
    {
        if (!_running || _udp == null) return;
        var udp = _udp;
        udp.ReceiveAsync().ContinueWith(t =>
        {
            if (!_running || udp != _udp) return;
            if (!t.IsFaulted && !t.IsCanceled)
            {
                var res = t.Result;
                if (res.Buffer.Length >= HeaderSize && _rawIncoming.Count < 2048)
                    _rawIncoming.Enqueue((res.RemoteEndPoint, res.Buffer));
            }
            BeginReceive();
        });
    }

    public void Poll(double nowSeconds)
    {
        if (!_running || _udp == null) return;

        if (!_isServer && !_clientConnected && _hostEndpoint != null && nowSeconds - _lastConnectAttempt >= 0.35)
        {
            _lastConnectAttempt = nowSeconds;
            SendRaw(_hostEndpoint, BuildFrame(FrameConnect, 0, Array.Empty<byte>()));
        }

        int processed = 0;
        while (processed++ < 256 && _rawIncoming.TryDequeue(out var item))
            HandleDatagram(item.Ep, item.Data, nowSeconds);

        List<PeerId>? timedOut = null;
        foreach (var ch in _peers.Values)
        {
            if (ch.LastHeard <= 0) ch.LastHeard = nowSeconds;

            foreach (var pending in ch.InFlight)
            {
                if (nowSeconds - pending.LastSent >= RetransmitInterval)
                {
                    if (pending.Attempts >= MaxRetransmits)
                    {
                        timedOut ??= new List<PeerId>();
                        timedOut.Add(ch.Id);
                        break;
                    }
                    pending.LastSent = nowSeconds;
                    pending.Attempts++;
                    SendRaw(ch.EndPoint, pending.WireFrame);
                }
            }
        }

        if (timedOut != null)
        {
            foreach (var peer in timedOut)
                RemovePeer(peer, "Reliable delivery timeout");
        }
    }

    private void HandleDatagram(IPEndPoint ep, byte[] data, double nowSeconds)
    {
        var kind = data[0];
        var seq = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1, 4));
        var payloadLen = data.Length - HeaderSize;
        var epKey = ep.ToString();

        if (kind == FrameConnect)
        {
            if (_isServer)
            {
                if (!_endpointToPeer.TryGetValue(epKey, out var peerId))
                {
                    if (_peers.Count >= ProtocolConstants.HardMaxPlayers - 1) return;
                    peerId = new PeerId(_nextPeerId++);
                    _peers[peerId] = new PeerChannel { Id = peerId, EndPoint = ep, LastHeard = nowSeconds };
                    _endpointToPeer[epKey] = peerId;
                    _events.Enqueue(new TransportEvent(TransportEventType.PeerConnected, peerId));
                }
                SendRaw(ep, BuildFrame(FrameConnect, peerId.Value, Array.Empty<byte>()));
            }
            else if (!_clientConnected)
            {
                _clientConnected = true;
                if (_peers.TryGetValue(PeerId.Host, out var hostCh))
                    hostCh.LastHeard = nowSeconds;
                _events.Enqueue(new TransportEvent(TransportEventType.PeerConnected, PeerId.Host));
            }
            return;
        }

        if (!_endpointToPeer.TryGetValue(epKey, out var senderId) || !_peers.TryGetValue(senderId, out var ch))
            return;

        ch.LastHeard = nowSeconds;

        if (kind == FrameDisconnect)
        {
            RemovePeer(senderId, "Remote disconnected");
            return;
        }

        if (kind == FrameAck)
        {
            while (ch.InFlight.Count > 0 && ch.InFlight.Peek().Seq <= seq)
                ch.InFlight.Dequeue();
            return;
        }

        var payload = new byte[payloadLen];
        if (payloadLen > 0)
            Buffer.BlockCopy(data, HeaderSize, payload, 0, payloadLen);

        if (kind == FrameUnreliable)
        {
            _events.Enqueue(new TransportEvent(TransportEventType.DataReceived, senderId, payload));
            return;
        }

        if (kind == FrameReliable)
        {
            if (seq == ch.ExpectedRecvSeq)
            {
                _events.Enqueue(new TransportEvent(TransportEventType.DataReceived, senderId, payload));
                ch.ExpectedRecvSeq++;
                while (ch.OutOfOrder.TryGetValue(ch.ExpectedRecvSeq, out var buffered))
                {
                    ch.OutOfOrder.Remove(ch.ExpectedRecvSeq);
                    _events.Enqueue(new TransportEvent(TransportEventType.DataReceived, senderId, buffered));
                    ch.ExpectedRecvSeq++;
                }
            }
            else if (seq > ch.ExpectedRecvSeq && ch.OutOfOrder.Count < 256)
            {
                ch.OutOfOrder[seq] = payload;
            }
            SendRaw(ch.EndPoint, BuildFrame(FrameAck, ch.ExpectedRecvSeq - 1, Array.Empty<byte>()));
        }
    }

    public void Send(PeerId peer, byte[] payload, DeliveryChannel channel)
    {
        if (!_running || !_peers.TryGetValue(peer, out var ch)) return;
        if (channel == DeliveryChannel.Unreliable)
        {
            SendRaw(ch.EndPoint, BuildFrame(FrameUnreliable, 0, payload));
            return;
        }
        var seq = ch.NextSendSeq++;
        var wire = BuildFrame(FrameReliable, seq, payload);
        ch.InFlight.Enqueue(new PendingReliable { Seq = seq, WireFrame = wire, LastSent = 0, Attempts = 1 });
        SendRaw(ch.EndPoint, wire);
    }

    public void DisconnectPeer(PeerId peer, string reason)
    {
        if (_peers.TryGetValue(peer, out var ch))
            SendRaw(ch.EndPoint, BuildFrame(FrameDisconnect, 0, Array.Empty<byte>()));
        RemovePeer(peer, reason);
    }

    private void RemovePeer(PeerId peer, string reason)
    {
        if (_peers.Remove(peer, out var ch))
        {
            _endpointToPeer.Remove(ch.EndPoint.ToString());
            if (!_isServer && peer == PeerId.Host) _clientConnected = false;
            _events.Enqueue(new TransportEvent(TransportEventType.PeerDisconnected, peer, null, reason));
        }
    }

    public bool TryDequeueEvent(out TransportEvent evt)
    {
        if (_events.Count > 0)
        {
            evt = _events.Dequeue();
            return true;
        }
        evt = default;
        return false;
    }

    private static byte[] BuildFrame(byte kind, uint seq, byte[] payload)
    {
        var frame = new byte[HeaderSize + payload.Length];
        frame[0] = kind;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(1, 4), seq);
        if (payload.Length > 0)
            Buffer.BlockCopy(payload, 0, frame, HeaderSize, payload.Length);
        return frame;
    }

    private void SendRaw(IPEndPoint ep, byte[] frame)
    {
        try { _udp?.Send(frame, frame.Length, ep); } catch { }
    }

    public void Stop()
    {
        _running = false;
        foreach (var ch in _peers.Values)
            SendRaw(ch.EndPoint, BuildFrame(FrameDisconnect, 0, Array.Empty<byte>()));
        _peers.Clear();
        _endpointToPeer.Clear();
        while (_rawIncoming.TryDequeue(out _)) { }
        _events.Clear();
        try { _udp?.Close(); _udp?.Dispose(); } catch { }
        _udp = null;
        _clientConnected = false;
        EndpointSummary = "stopped";
    }

    public void Dispose() => Stop();
}
