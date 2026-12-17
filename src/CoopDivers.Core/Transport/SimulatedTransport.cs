using System;
using System.Collections.Generic;

namespace CoopDivers.Core.Transport;

/// <summary>
/// Deterministic in-memory multi-peer network switch for fast, repeatable xUnit testing
/// with configurable latency and unreliable packet loss.
/// </summary>
public sealed class SimulatedNetwork
{
    private readonly struct DelayedPacket
    {
        public readonly SimulatedTransport Target;
        public readonly PeerId FromPeer;
        public readonly byte[] Payload;
        public readonly double DeliverAt;

        public DelayedPacket(SimulatedTransport target, PeerId fromPeer, byte[] payload, double deliverAt)
        {
            Target = target;
            FromPeer = fromPeer;
            Payload = payload;
            DeliverAt = deliverAt;
        }
    }

    private SimulatedTransport? _host;
    private readonly Dictionary<PeerId, SimulatedTransport> _clients = new();
    private readonly List<DelayedPacket> _inFlight = new();
    private ushort _nextPeerId = 2;
    private readonly Random _rng;

    public double OneWayLatencySeconds { get; set; } = 0.02;
    public double UnreliableDropRate { get; set; } = 0.0;

    public SimulatedNetwork(int seed = 1337) => _rng = new Random(seed);

    public SimulatedTransport CreateTransport() => new(this);

    internal void RegisterHost(SimulatedTransport host)
    {
        _host = host;
        _clients.Clear();
        _nextPeerId = 2;
    }

    internal PeerId ConnectClient(SimulatedTransport client)
    {
        if (_host == null || !_host.IsRunning)
            throw new InvalidOperationException("No host running on simulated network");
        var id = new PeerId(_nextPeerId++);
        _clients[id] = client;
        _host.EnqueueEvent(new TransportEvent(TransportEventType.PeerConnected, id));
        client.EnqueueEvent(new TransportEvent(TransportEventType.PeerConnected, PeerId.Host));
        return id;
    }

    internal void Route(SimulatedTransport sender, PeerId targetPeer, byte[] payload, DeliveryChannel channel, double now)
    {
        if (channel == DeliveryChannel.Unreliable && UnreliableDropRate > 0 && _rng.NextDouble() < UnreliableDropRate)
            return;

        SimulatedTransport? dest;
        PeerId fromId;
        if (sender == _host)
        {
            if (!_clients.TryGetValue(targetPeer, out dest)) return;
            fromId = PeerId.Host;
        }
        else
        {
            if (_host == null || targetPeer != PeerId.Host) return;
            dest = _host;
            fromId = sender.LocalClientPeerId;
        }
        var copy = new byte[payload.Length];
        Buffer.BlockCopy(payload, 0, copy, 0, payload.Length);
        _inFlight.Add(new DelayedPacket(dest, fromId, copy, now + OneWayLatencySeconds));
    }

    internal void Disconnect(SimulatedTransport sender, PeerId peer, string reason)
    {
        if (sender == _host && _clients.Remove(peer, out var client))
        {
            _host.EnqueueEvent(new TransportEvent(TransportEventType.PeerDisconnected, peer, null, reason));
            client.EnqueueEvent(new TransportEvent(TransportEventType.PeerDisconnected, PeerId.Host, null, reason));
        }
        else if (sender != _host && _clients.Remove(sender.LocalClientPeerId))
        {
            _host?.EnqueueEvent(new TransportEvent(TransportEventType.PeerDisconnected, sender.LocalClientPeerId, null, reason));
            sender.EnqueueEvent(new TransportEvent(TransportEventType.PeerDisconnected, PeerId.Host, null, reason));
        }
    }

    public void Pump(double nowSeconds)
    {
        for (int i = 0; i < _inFlight.Count;)
        {
            if (_inFlight[i].DeliverAt <= nowSeconds)
            {
                var p = _inFlight[i];
                _inFlight.RemoveAt(i);
                if (p.Target.IsRunning)
                    p.Target.EnqueueEvent(new TransportEvent(TransportEventType.DataReceived, p.FromPeer, p.Payload));
            }
            else i++;
        }
    }
}

public sealed class SimulatedTransport : ITransport
{
    private readonly SimulatedNetwork _net;
    private readonly Queue<TransportEvent> _events = new();
    private double _lastNow;

    internal PeerId LocalClientPeerId { get; private set; }
    public bool IsRunning { get; private set; }
    public bool IsServer { get; private set; }
    public string EndpointSummary => IsServer ? "sim-host" : $"sim-client-{LocalClientPeerId}";

    internal SimulatedTransport(SimulatedNetwork net) => _net = net;

    public void StartHost(int portOrChannel)
    {
        IsServer = true;
        IsRunning = true;
        _net.RegisterHost(this);
    }

    public void StartClient(string address, int portOrChannel)
    {
        IsServer = false;
        IsRunning = true;
        LocalClientPeerId = _net.ConnectClient(this);
    }

    public void Stop()
    {
        if (!IsRunning) return;
        if (!IsServer && LocalClientPeerId.IsValid)
            _net.Disconnect(this, PeerId.Host, "Client stopped");
        IsRunning = false;
        _events.Clear();
    }

    public void Poll(double nowSeconds)
    {
        _lastNow = nowSeconds;
        _net.Pump(nowSeconds);
    }

    internal void EnqueueEvent(TransportEvent evt) => _events.Enqueue(evt);

    public bool TryDequeueEvent(out TransportEvent evt)
    {
        if (_events.Count > 0) { evt = _events.Dequeue(); return true; }
        evt = default;
        return false;
    }

    public void Send(PeerId peer, byte[] payload, DeliveryChannel channel)
    {
        if (!IsRunning) return;
        _net.Route(this, peer, payload, channel, _lastNow);
    }

    public void DisconnectPeer(PeerId peer, string reason) => _net.Disconnect(this, peer, reason);
    public void Dispose() => Stop();
}
