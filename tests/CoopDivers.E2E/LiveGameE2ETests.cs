using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using Xunit;

namespace CoopDivers.E2E;

/// <summary>
/// Live End-to-End tests running against a REAL silent/background DaveTheDiver.exe instance
/// exposed via LiveTestBridge (run via tests/CoopDivers.E2E/run-e2e.ps1).
/// </summary>
public sealed class LiveGameE2ETests
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private static string? GetBridgeUrl()
    {
        var port = Environment.GetEnvironmentVariable("COOP_E2E_LIVE_PORT");
        return string.IsNullOrWhiteSpace(port) ? null : $"http://127.0.0.1:{port}";
    }

    [Fact]
    public async Task LiveGame_BootsSilently_BindsAllHarmonyPatches_AndHostsThreePlayerSession()
    {
        var baseUrl = GetBridgeUrl();
        if (baseUrl == null)
        {
            // Skip cleanly when running pure `dotnet test` without the live game launcher.
            return;
        }

        // 1. Verify /health
        var healthJson = await Http.GetStringAsync($"{baseUrl}/health");
        using var healthDoc = JsonDocument.Parse(healthJson);
        var h = healthDoc.RootElement;
        Assert.True(h.GetProperty("ok").GetBoolean(), healthJson);
        Assert.True(h.GetProperty("silent").GetBoolean(), "Game must be running in silent background mode!");
        Assert.Equal(0, h.GetProperty("failedPatchModules").GetInt32());
        Assert.True(h.GetProperty("patchesBound").GetInt32() >= 15, $"Expected >=15 bound Harmony patches, got: {healthJson}");
        Assert.True(h.GetProperty("saBossTypesDiscovered").GetInt32() >= 10, $"Expected >=10 SA boss controllers on Mono, got: {healthJson}");

        // 2. Verify /patches detailed report has zero failures
        var patchesJson = await Http.GetStringAsync($"{baseUrl}/patches");
        using var patchesDoc = JsonDocument.Parse(patchesJson);
        Assert.Equal(0, patchesDoc.RootElement.GetProperty("failed").GetInt32());
        foreach (var mod in patchesDoc.RootElement.GetProperty("modules").EnumerateArray())
        {
            Assert.True(mod.GetProperty("success").GetBoolean(), $"Patch module failed: {mod}");
            Assert.True(mod.GetProperty("count").GetInt32() > 0, $"Patch module bound 0 methods: {mod}");
        }

        // 3. Command the LIVE running Dave the Diver to host a UDP lobby
        var hostResp = await Http.GetStringAsync($"{baseUrl}/host?port=0&name=LiveDaveHost");
        using var hostDoc = JsonDocument.Parse(hostResp);
        Assert.True(hostDoc.RootElement.GetProperty("hosting").GetBoolean());
        int livePort = hostDoc.RootElement.GetProperty("port").GetInt32();
        Assert.True(livePort > 0);

        // 4. Connect TWO real CoopSession UDP clients directly into the LIVE running game!
        using var c1Tr = new UdpMultiPeerTransport();
        using var c2Tr = new UdpMultiPeerTransport();
        using var c1 = new CoopSession(c1Tr);
        using var c2 = new CoopSession(c2Tr);

        c1.StartClient("127.0.0.1", livePort, "BotDiverA");
        c2.StartClient("127.0.0.1", livePort, "BotDiverB");

        var start = DateTime.UtcNow;
        while ((DateTime.UtcNow - start).TotalSeconds < 6.0)
        {
            double now = (DateTime.UtcNow - start).TotalSeconds;
            c1.Update(now);
            c2.Update(now);
            if (c1.IsConnected && c2.IsConnected && c1.Peers.Count == 3 && c2.Peers.Count == 3)
                break;
            await Task.Delay(25);
        }

        Assert.True(c1.IsConnected, "Client 1 failed to connect to live DaveTheDiver.exe host");
        Assert.True(c2.IsConnected, "Client 2 failed to connect to live DaveTheDiver.exe host");
        Assert.Equal(3, c1.Peers.Count);
        Assert.Equal(3, c2.Peers.Count);

        // 5. Verify Ready + Chat + Transform relay through the LIVE game!
        string? receivedChat = null;
        DiverTransformPacket? relayedTransform = null;
        c2.ChatReceived += msg => receivedChat = $"{msg.SenderName}:{msg.Text}";
        c2.PacketReceived += (_, pkt) => { if (pkt is DiverTransformPacket dt) relayedTransform = dt; };

        c1.SetLocalReady(true);
        c2.SetLocalReady(true);
        c1.SendChat("Hello from live E2E test!");
        c1.SendTo(PeerId.Host, new DiverTransformPacket
        {
            PeerId = c1.LocalPeerId.Value,
            SceneName = "A01",
            X = 17.5f,
            Y = -33.25f
        }, DeliveryChannel.Unreliable);

        var waitStart = DateTime.UtcNow;
        while ((DateTime.UtcNow - waitStart).TotalSeconds < 4.0 && (receivedChat == null || relayedTransform == null))
        {
            double now = (DateTime.UtcNow - start).TotalSeconds;
            c1.Update(now);
            c2.Update(now);
            await Task.Delay(20);
        }

        Assert.Equal("BotDiverA:Hello from live E2E test!", receivedChat);
        Assert.NotNull(relayedTransform);
        Assert.Equal(17.5f, relayedTransform!.X);
        Assert.Equal(-33.25f, relayedTransform.Y);

        // 6. Verify live game state reports 3 peers and unpaused Time.timeScale == 1.0
        var stateJson = await Http.GetStringAsync($"{baseUrl}/state");
        using var stateDoc = JsonDocument.Parse(stateJson);
        Assert.Equal("Host", stateDoc.RootElement.GetProperty("role").GetString());
        Assert.Equal(3, stateDoc.RootElement.GetProperty("peerCount").GetInt32());
        Assert.True(stateDoc.RootElement.GetProperty("chatCount").GetInt32() >= 1);
        Assert.True(stateDoc.RootElement.GetProperty("timeScale").GetDouble() >= 0.99);

        await Http.GetStringAsync($"{baseUrl}/stop");
    }
}
