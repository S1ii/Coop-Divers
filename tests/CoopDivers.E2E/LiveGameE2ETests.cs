using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using CoopDivers.Core.World;
using Xunit;

namespace CoopDivers.E2E;

/// <summary>
/// Live End-to-End tests running against a REAL silent, off-screen DaveTheDiver.exe instance
/// exposed via LiveTestBridge (launched with zero CLI args via tests/CoopDivers.E2E/run-e2e.ps1
/// so Steam never shows a custom-parameters popup).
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
    public async Task LiveGame_BootsSilently_BindsAllPatches_AndVerifiesFullMultiDomainSync()
    {
        var baseUrl = GetBridgeUrl();
        if (baseUrl == null)
            return; // Pure `dotnet test` without live game launcher

        // 1. Verify /health
        var healthJson = await Http.GetStringAsync($"{baseUrl}/health");
        using var healthDoc = JsonDocument.Parse(healthJson);
        var h = healthDoc.RootElement;
        Assert.True(h.GetProperty("ok").GetBoolean(), healthJson);
        Assert.True(h.GetProperty("silent").GetBoolean(), "Game must be running in silent off-screen mode!");
        Assert.Equal(0, h.GetProperty("failedPatchModules").GetInt32());
        Assert.True(h.GetProperty("patchesBound").GetInt32() >= 45, $"Expected >=45 bound Harmony patches, got: {healthJson}");
        Assert.True(h.GetProperty("saBossTypesDiscovered").GetInt32() >= 10, $"Expected >=10 SA boss controllers, got: {healthJson}");

        // 2. Verify /patches detailed report has zero failed modules across all 10 domains
        var patchesJson = await Http.GetStringAsync($"{baseUrl}/patches");
        using var patchesDoc = JsonDocument.Parse(patchesJson);
        Assert.Equal(0, patchesDoc.RootElement.GetProperty("failed").GetInt32());
        int moduleCount = 0;
        foreach (var mod in patchesDoc.RootElement.GetProperty("modules").EnumerateArray())
        {
            moduleCount++;
            Assert.True(mod.GetProperty("success").GetBoolean(), $"Patch module failed: {mod}");
            Assert.True(mod.GetProperty("count").GetInt32() > 0, $"Patch module bound 0 methods: {mod}");
        }
        Assert.True(moduleCount >= 10, $"Expected >=10 patch modules, got {moduleCount}: {patchesJson}");

        // 3. Command LIVE Dave the Diver to host a UDP lobby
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

        // 5. Verify Chat + DiverTransform + WeaponAction + WorldInteraction anti-double-loot + SushiLock
        string? receivedChat = null;
        DiverTransformPacket? relayedTransform = null;
        DiverWeaponActionPacket? relayedWeapon = null;
        var worldResultsC1 = new List<WorldInteractionResultPacket>();
        var worldResultsC2 = new List<WorldInteractionResultPacket>();
        var sushiResults = new List<SushiActionResultPacket>();

        c2.ChatReceived += msg => receivedChat = $"{msg.SenderName}:{msg.Text}";
        c1.PacketReceived += (_, pkt) =>
        {
            if (pkt is WorldInteractionResultPacket wr) worldResultsC1.Add(wr);
            if (pkt is SushiActionResultPacket sr) sushiResults.Add(sr);
        };
        c2.PacketReceived += (_, pkt) =>
        {
            if (pkt is DiverTransformPacket dt) relayedTransform = dt;
            if (pkt is DiverWeaponActionPacket wa) relayedWeapon = wa;
            if (pkt is WorldInteractionResultPacket wr) worldResultsC2.Add(wr);
        };

        c1.SetLocalReady(true);
        c2.SetLocalReady(true);
        c1.SendChat("Full domain E2E check!");
        c1.SendTo(PeerId.Host, new DiverTransformPacket
        {
            PeerId = c1.LocalPeerId.Value, SceneName = "A01", X = 17.5f, Y = -33.25f
        }, DeliveryChannel.Unreliable);
        c1.SendTo(PeerId.Host, new DiverWeaponActionPacket
        {
            PeerId = c1.LocalPeerId.Value, ActionKind = 0, WeaponTid = 1001, OriginX = 17.5f, OriginY = -33.25f, DirX = 1f, DirY = 0f
        }, DeliveryChannel.ReliableOrdered);

        // Both clients race for the exact same chest ObjectId -> live Host must approve ONLY ONE!
        uint testChestId = DeterministicId.FromObject("A01", "Test/Chest_99", 5f, -10f);
        c1.SendTo(PeerId.Host, new WorldInteractionRequestPacket { SceneEpoch = 1, ObjectId = testChestId, Kind = 0 }, DeliveryChannel.ReliableOrdered);
        c2.SendTo(PeerId.Host, new WorldInteractionRequestPacket { SceneEpoch = 1, ObjectId = testChestId, Kind = 0 }, DeliveryChannel.ReliableOrdered);

        // Client 1 requests Wasabi lock on live Host
        c1.SendTo(PeerId.Host, new SushiActionRequestPacket { ActionKind = 5 }, DeliveryChannel.ReliableOrdered);

        var waitStart = DateTime.UtcNow;
        while ((DateTime.UtcNow - waitStart).TotalSeconds < 5.0 &&
               (receivedChat == null || relayedTransform == null || relayedWeapon == null || worldResultsC1.Count < 2 || sushiResults.Count < 1))
        {
            double now = (DateTime.UtcNow - start).TotalSeconds;
            c1.Update(now);
            c2.Update(now);
            await Task.Delay(20);
        }

        Assert.Equal("BotDiverA:Full domain E2E check!", receivedChat);
        Assert.NotNull(relayedTransform);
        Assert.Equal(17.5f, relayedTransform!.X);
        Assert.NotNull(relayedWeapon);
        Assert.Equal(1001, relayedWeapon!.WeaponTid);

        // Exactly 1 approved and 1 denied for the contested chest!
        Assert.Equal(2, worldResultsC1.Count);
        Assert.Single(worldResultsC1, r => r.ObjectId == testChestId && r.Approved);
        Assert.Single(worldResultsC1, r => r.ObjectId == testChestId && !r.Approved);

        // Wasabi lock granted!
        Assert.Contains(sushiResults, r => r.ActionKind == 5 && r.Approved);

        // 6. Verify live game state reports 3 peers and unpaused Time.timeScale == 1.0
        var stateJson = await Http.GetStringAsync($"{baseUrl}/state");
        using var stateDoc = JsonDocument.Parse(stateJson);
        Assert.Equal("Host", stateDoc.RootElement.GetProperty("role").GetString());
        Assert.Equal(3, stateDoc.RootElement.GetProperty("peerCount").GetInt32());
        Assert.True(stateDoc.RootElement.GetProperty("timeScale").GetDouble() >= 0.99);

        await Http.GetStringAsync($"{baseUrl}/stop");
    }
}
