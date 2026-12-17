using System;
using System.Collections.Generic;
using System.Threading;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using Xunit;

namespace CoopDivers.Core.Tests;

public sealed class SessionAndTransportTests
{
    private static void PumpAll(double t, params CoopSession[] sessions)
    {
        for (int i = 0; i < 6; i++)
        {
            foreach (var s in sessions)
                s.Update(t + i * 0.05);
        }
    }

    [Fact]
    public void FourPlayerLobby_HandshakeReadyChatAndStart_WorksDeterministically()
    {
        var net = new SimulatedNetwork(seed: 42) { OneWayLatencySeconds = 0.02 };
        using var host = new CoopSession(net.CreateTransport());
        using var c1 = new CoopSession(net.CreateTransport());
        using var c2 = new CoopSession(net.CreateTransport());
        using var c3 = new CoopSession(net.CreateTransport());

        host.Settings.MaxPlayers = 4;
        host.StartHost(0, "Dave");
        c1.StartClient("sim", 0, "Dave"); // duplicate name -> should become "Dave (2)"
        c2.StartClient("sim", 0, "Bancho");
        c3.StartClient("sim", 0, "Cobra");

        PumpAll(1.0, host, c1, c2, c3);

        Assert.Equal(4, host.Peers.Count);
        Assert.Equal("Dave (2)", c1.LocalName);
        Assert.Equal(4, c3.Peers.Count);
        Assert.False(host.AreAllClientsReady());

        c1.SetLocalReady(true);
        c2.SetLocalReady(true);
        c3.SetLocalReady(true);
        PumpAll(2.0, host, c1, c2, c3);

        Assert.True(host.AreAllClientsReady());

        var chatsOnC3 = new List<string>();
        c3.ChatReceived += msg => chatsOnC3.Add($"{msg.SenderName}:{msg.Text}");
        c1.SendChat("Let's dive!");
        PumpAll(3.0, host, c1, c2, c3);
        Assert.Contains("Dave (2):Let's dive!", chatsOnC3);

        var startedOnClients = 0;
        c1.GameStartReceived += _ => startedOnClients++;
        c2.GameStartReceived += _ => startedOnClients++;
        c3.GameStartReceived += _ => startedOnClients++;
        Assert.True(host.StartCoopGame("DR_Lobby", saveSlot: 1));
        PumpAll(4.0, host, c1, c2, c3);

        Assert.Equal(3, startedOnClients);
        Assert.True(c2.GameStarted);
    }

    [Fact]
    public void LobbyFull_RejectsFifthPlayerCleanly()
    {
        var net = new SimulatedNetwork();
        using var host = new CoopSession(net.CreateTransport());
        using var c1 = new CoopSession(net.CreateTransport());
        using var c2 = new CoopSession(net.CreateTransport());

        host.Settings.MaxPlayers = 2;
        host.StartHost(0, "Host");
        c1.StartClient("sim", 0, "P2");
        PumpAll(1.0, host, c1);
        Assert.Equal(2, host.Peers.Count);

        c2.StartClient("sim", 0, "P3");
        PumpAll(2.0, host, c1, c2);
        Assert.Equal(2, host.Peers.Count);
        Assert.False(c2.IsConnected);
    }

    [Fact]
    public void RealUdpMultiPeerTransport_HostAndTwoClients_ExchangeReliableAndUnreliable()
    {
        using var hostTr = new UdpMultiPeerTransport();
        using var c1Tr = new UdpMultiPeerTransport();
        using var c2Tr = new UdpMultiPeerTransport();
        using var host = new CoopSession(hostTr);
        using var c1 = new CoopSession(c1Tr);
        using var c2 = new CoopSession(c2Tr);

        host.StartHost(0, "UdpHost");
        int port = hostTr.BoundPort;
        Assert.True(port > 0);

        c1.StartClient("127.0.0.1", port, "UdpClient1");
        c2.StartClient("127.0.0.1", port, "UdpClient2");

        var start = DateTime.UtcNow;
        while ((DateTime.UtcNow - start).TotalSeconds < 3.0)
        {
            double now = (DateTime.UtcNow - start).TotalSeconds;
            host.Update(now);
            c1.Update(now);
            c2.Update(now);
            if (host.Peers.Count == 3 && c1.IsConnected && c2.IsConnected && c1.Peers.Count == 3 && c2.Peers.Count == 3)
                break;
            Thread.Sleep(15);
        }

        Assert.Equal(3, host.Peers.Count);
        Assert.True(c1.IsConnected);
        Assert.True(c2.IsConnected);

        // Exchange diver transforms over unreliable channel
        DiverTransformPacket? receivedByC2 = null;
        host.PacketReceived += (from, pkt) =>
        {
            if (pkt is DiverTransformPacket dt)
                host.BroadcastExcept(from, dt, DeliveryChannel.Unreliable);
        };
        c2.PacketReceived += (_, pkt) =>
        {
            if (pkt is DiverTransformPacket dt)
                receivedByC2 = dt;
        };

        c1.SendTo(PeerId.Host, new DiverTransformPacket { PeerId = c1.LocalPeerId.Value, SceneName = "A01", X = 42.5f, Y = -18.25f }, DeliveryChannel.Unreliable);
        var txStart = DateTime.UtcNow;
        while ((DateTime.UtcNow - txStart).TotalSeconds < 2.0 && receivedByC2 == null)
        {
            double now = (DateTime.UtcNow - start).TotalSeconds;
            host.Update(now);
            c1.Update(now);
            c2.Update(now);
            Thread.Sleep(10);
        }

        Assert.NotNull(receivedByC2);
        Assert.Equal(42.5f, receivedByC2!.X);
        Assert.Equal(-18.25f, receivedByC2.Y);
    }
}
