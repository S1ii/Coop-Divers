using System;
using System.Collections.Generic;
using System.IO;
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
/// Full multi-screen Live End-to-End tests running silently &amp; off-screen against the REAL
/// DaveTheDiver.exe via LiveTestBridge, capturing HD PNG screenshots of every major screen
/// (Title + Co-op Lobby UI, Diagnostics, Boat DR_Lobby, Blue Hole Dive, and Bancho Sushi Bar)
/// with live UDP clients rendering multi-sprite remote avatars side-by-side with Dave.
/// </summary>
public sealed class LiveGameE2ETests
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };

    private static string? GetBridgeUrl()
    {
        var port = Environment.GetEnvironmentVariable("COOP_E2E_LIVE_PORT");
        return string.IsNullOrWhiteSpace(port) ? null : $"http://127.0.0.1:{port}";
    }

    private static string GetShotsDir()
    {
        var dir = Environment.GetEnvironmentVariable("COOP_E2E_SHOTS_DIR");
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(AppContext.BaseDirectory, "screenshots");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task<string> GetOkAsync(string url)
    {
        using var resp = await Http.GetAsync(url);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"HTTP {(int)resp.StatusCode} from {url}: {body}");
        return body;
    }

    private static async Task CaptureAndVerifyScreenshotAsync(string baseUrl, string fileName, CoopSession c1, CoopSession c2, DateTime t0)
    {
        var fullPath = Path.Combine(GetShotsDir(), fileName);
        if (File.Exists(fullPath)) File.Delete(fullPath);

        var url = $"{baseUrl}/screenshot?path={Uri.EscapeDataString(fullPath)}";
        var resp = await Http.GetStringAsync(url);
        Assert.Contains("capturing", resp);

        var wait = DateTime.UtcNow;
        while ((DateTime.UtcNow - wait).TotalSeconds < 10.0)
        {
            double now = (DateTime.UtcNow - t0).TotalSeconds;
            c1.Update(now);
            c2.Update(now);
            if (File.Exists(fullPath) && new FileInfo(fullPath).Length > 4096)
                break;
            await Task.Delay(50);
        }

        Assert.True(File.Exists(fullPath), $"Screenshot was not written: {fullPath}");
        Assert.True(new FileInfo(fullPath).Length > 4096, $"Screenshot is suspiciously tiny: {fullPath}");
    }

    private static async Task<JsonElement> WaitForSceneAsync(
        string baseUrl,
        Func<string, bool, bool> predicate,
        CoopSession c1,
        CoopSession c2,
        DateTime t0,
        double timeoutSec = 30.0)
    {
        var wait = DateTime.UtcNow;
        JsonElement last = default;
        while ((DateTime.UtcNow - wait).TotalSeconds < timeoutSec)
        {
            double now = (DateTime.UtcNow - t0).TotalSeconds;
            c1.Update(now);
            c2.Update(now);
            try
            {
                var json = await Http.GetStringAsync($"{baseUrl}/player-info");
                using var doc = JsonDocument.Parse(json);
                last = doc.RootElement.Clone();
                var scene = last.GetProperty("scene").GetString() ?? string.Empty;
                var hasPlayer = last.GetProperty("hasPlayer").GetBoolean();
                if (predicate(scene, hasPlayer))
                    return last;
            }
            catch { }
            await Task.Delay(250);
        }
        return last;
    }

    private static DiverSpriteLayer[] ParseLayers(JsonElement playerInfo)
    {
        if (!playerInfo.TryGetProperty("layers", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return Array.Empty<DiverSpriteLayer>();
        var list = new List<DiverSpriteLayer>();
        foreach (var item in arr.EnumerateArray())
        {
            list.Add(new DiverSpriteLayer
            {
                SpriteHash = item.GetProperty("h").GetUInt32(),
                OffsetX = item.GetProperty("ox").GetSingle(),
                OffsetY = item.GetProperty("oy").GetSingle(),
                OffsetZ = item.GetProperty("oz").GetSingle(),
                RotationDeg = item.GetProperty("r").GetSingle(),
                ScaleX = item.GetProperty("sx").GetSingle(),
                ScaleY = item.GetProperty("sy").GetSingle(),
                FlipX = item.GetProperty("fx").GetBoolean(),
                FlipY = item.GetProperty("fy").GetBoolean(),
                SortingLayerId = item.GetProperty("sl").GetInt32(),
                SortingOrder = item.GetProperty("so").GetInt32()
            });
        }
        return list.ToArray();
    }

    private static async Task MirrorBotBesideLocalPlayerAsync(
        string baseUrl,
        CoopSession bot,
        CoopSession other,
        DateTime t0,
        float offsetX,
        float offsetY,
        bool fireVisualEffects)
    {
        var json = await Http.GetStringAsync($"{baseUrl}/player-info");
        using var doc = JsonDocument.Parse(json);
        var info = doc.RootElement;
        string scene = info.GetProperty("scene").GetString() ?? string.Empty;
        float x = info.GetProperty("x").GetSingle() + offsetX;
        float y = info.GetProperty("y").GetSingle() + offsetY;
        float z = info.GetProperty("z").GetSingle();
        var layers = ParseLayers(info);

        bot.SendTo(PeerId.Host, new SceneLoadedPacket { SceneEpoch = 1, SceneName = scene }, DeliveryChannel.ReliableOrdered);
        other.SendTo(PeerId.Host, new SceneLoadedPacket { SceneEpoch = 1, SceneName = scene }, DeliveryChannel.ReliableOrdered);

        for (int i = 0; i < 6; i++)
        {
            bot.SendTo(PeerId.Host, new DiverTransformPacket
            {
                PeerId = bot.LocalPeerId.Value,
                SceneEpoch = 1,
                SceneName = scene,
                X = x, Y = y, Z = z,
                FlipX = true
            }, DeliveryChannel.Unreliable);

            if (layers.Length > 0)
            {
                bot.SendTo(PeerId.Host, new DiverVisualPacket
                {
                    PeerId = bot.LocalPeerId.Value,
                    SceneName = scene,
                    Layers = layers
                }, DeliveryChannel.Unreliable);
            }

            bool inDiveScene = !scene.StartsWith("DR_", StringComparison.OrdinalIgnoreCase);
            bot.SendTo(PeerId.Host, new DiverVitalsPacket
            {
                PeerId = bot.LocalPeerId.Value,
                Oxygen = 165f, MaxOxygen = 200f,
                WeaponTid = inDiveScene ? 1001 : 0, Ammo = 6, MaxAmmo = 8
            }, DeliveryChannel.Unreliable);

            if (fireVisualEffects && i == 4)
            {
                bot.SendTo(PeerId.Host, new DiverHarpoonEventPacket
                {
                    PeerId = bot.LocalPeerId.Value,
                    HarpoonState = 2,
                    TipX = x + 3.5f,
                    TipY = y - 0.5f
                }, DeliveryChannel.Unreliable);
                bot.SendTo(PeerId.Host, new DiverWeaponActionPacket
                {
                    PeerId = bot.LocalPeerId.Value,
                    ActionKind = 0,
                    WeaponTid = 1001,
                    OriginX = x, OriginY = y,
                    DirX = 1f, DirY = 0.1f
                }, DeliveryChannel.ReliableOrdered);
            }

            double now = (DateTime.UtcNow - t0).TotalSeconds;
            bot.Update(now);
            other.Update(now);
            await Task.Delay(60);
        }
    }

    [Fact]
    public async Task LiveGame_FullMultiSceneCoopWalkthrough_WithScreenshots()
    {
        var baseUrl = GetBridgeUrl();
        if (baseUrl == null)
            return; // Pure `dotnet test` without live game launcher

        var t0 = DateTime.UtcNow;

        // 1. Verify /health & /patches (all 10 modules, 0 failures, >=50 patches, >=10 SA bosses)
        var healthJson = await Http.GetStringAsync($"{baseUrl}/health");
        using var healthDoc = JsonDocument.Parse(healthJson);
        var h = healthDoc.RootElement;
        Assert.True(h.GetProperty("ok").GetBoolean(), healthJson);
        Assert.True(h.GetProperty("silent").GetBoolean(), "Game must run silently off-screen!");
        Assert.Equal(0, h.GetProperty("failedPatchModules").GetInt32());
        Assert.True(h.GetProperty("patchesBound").GetInt32() >= 90, $"Expected >=90 bound patches across 12 modules, got: {healthJson}");
        Assert.True(h.GetProperty("saBossTypesDiscovered").GetInt32() >= 10, $"Expected >=10 SA bosses, got: {healthJson}");

        var patchesJson = await Http.GetStringAsync($"{baseUrl}/patches");
        using var patchesDoc = JsonDocument.Parse(patchesJson);
        Assert.Equal(0, patchesDoc.RootElement.GetProperty("failed").GetInt32());
        foreach (var mod in patchesDoc.RootElement.GetProperty("modules").EnumerateArray())
        {
            Assert.True(mod.GetProperty("success").GetBoolean(), $"Patch module failed: {mod}");
            Assert.True(mod.GetProperty("count").GetInt32() > 0, $"Patch module bound 0 methods: {mod}");
        }

        // 2. Host live 3-player UDP lobby inside DaveTheDiver.exe
        var hostResp = await Http.GetStringAsync($"{baseUrl}/host?port=0&name=LiveDaveHost");
        using var hostDoc = JsonDocument.Parse(hostResp);
        int livePort = hostDoc.RootElement.GetProperty("port").GetInt32();
        Assert.True(livePort > 0);

        using var c1Tr = new UdpMultiPeerTransport();
        using var c2Tr = new UdpMultiPeerTransport();
        using var c1 = new CoopSession(c1Tr);
        using var c2 = new CoopSession(c2Tr);

        c1.StartClient("127.0.0.1", livePort, "BotDiverA");
        c2.StartClient("127.0.0.1", livePort, "BotDiverB");

        var waitConnect = DateTime.UtcNow;
        while ((DateTime.UtcNow - waitConnect).TotalSeconds < 6.0)
        {
            double now = (DateTime.UtcNow - t0).TotalSeconds;
            c1.Update(now);
            c2.Update(now);
            if (c1.IsConnected && c2.IsConnected && c1.Peers.Count == 3 && c2.Peers.Count == 3)
                break;
            await Task.Delay(25);
        }
        Assert.True(c1.IsConnected && c2.IsConnected);
        Assert.Equal(3, c1.Peers.Count);

        // Wait for DR_Title AND SaveSystem + SceneLoader to finish loading completely
        await WaitForSceneAsync(baseUrl, (sc, _) => sc.Contains("Title", StringComparison.OrdinalIgnoreCase), c1, c2, t0, 25.0);
        var titleWait = DateTime.UtcNow;
        while ((DateTime.UtcNow - titleWait).TotalSeconds < 20.0)
        {
            double now = (DateTime.UtcNow - t0).TotalSeconds;
            c1.Update(now); c2.Update(now);
            var pj = await Http.GetStringAsync($"{baseUrl}/player-info");
            using var pdoc = JsonDocument.Parse(pj);
            if (pdoc.RootElement.GetProperty("isSaveLoaded").GetBoolean() && !pdoc.RootElement.GetProperty("isSceneLoading").GetBoolean())
                break;
            await Task.Delay(250);
        }
        await Task.Delay(1500);

        // Verify core multi-domain sync (chat, weapon, anti-double-loot chest lock, sushi wasabi lock, live SHA-256 /sync-save)
        string? receivedChat = null;
        string? receivedMinigame = null;
        var worldResultsC1 = new List<WorldInteractionResultPacket>();
        var sushiResults = new List<SushiActionResultPacket>();
        var saveAssemblerC1 = new SaveTransferAssembler();
        byte[]? assembledSaveC1 = null;
        uint assembledTransferId = 0;
        uint assembledFingerprint = 0;
        c2.ChatReceived += msg => receivedChat = $"{msg.SenderName}:{msg.Text}";
        c1.PacketReceived += (_, pkt) =>
        {
            if (pkt is WorldInteractionResultPacket wr) worldResultsC1.Add(wr);
            if (pkt is SushiActionResultPacket sr) sushiResults.Add(sr);
            if (pkt is MinigameStatePacket mg && mg.IsActive) receivedMinigame = mg.ActivityName;
            if (pkt is SaveChunkPacket sc && saveAssemblerC1.AddChunk(sc, out var buf) && buf != null)
            {
                assembledSaveC1 = buf;
                assembledTransferId = sc.TransferId;
                assembledFingerprint = sc.FingerprintHash;
            }
        };

        c1.SetLocalReady(true);
        c2.SetLocalReady(true);
        c1.SendChat("Visual E2E lobby check!");
        uint testChestId = DeterministicId.FromObject("A01", "Test/Chest_99", 5f, -10f);
        c1.SendTo(PeerId.Host, new WorldInteractionRequestPacket { SceneEpoch = 1, ObjectId = testChestId, Kind = 0 }, DeliveryChannel.ReliableOrdered);
        c2.SendTo(PeerId.Host, new WorldInteractionRequestPacket { SceneEpoch = 1, ObjectId = testChestId, Kind = 0 }, DeliveryChannel.ReliableOrdered);
        c1.SendTo(PeerId.Host, new SushiActionRequestPacket { ActionKind = 5 }, DeliveryChannel.ReliableOrdered);
        c2.SendTo(PeerId.Host, new MinigameStatePacket { PeerId = c2.LocalPeerId.Value, ActivityName = "Balatro", IsActive = true }, DeliveryChannel.ReliableOrdered);
        await GetOkAsync($"{baseUrl}/sync-save");

        var waitSync = DateTime.UtcNow;
        while ((DateTime.UtcNow - waitSync).TotalSeconds < 6.0 &&
               (receivedChat == null || receivedMinigame == null || worldResultsC1.Count < 2 || sushiResults.Count < 1 || assembledSaveC1 == null))
        {
            double now = (DateTime.UtcNow - t0).TotalSeconds;
            c1.Update(now);
            c2.Update(now);
            await Task.Delay(25);
        }
        Assert.Equal("BotDiverA:Visual E2E lobby check!", receivedChat);
        Assert.Equal("Balatro", receivedMinigame);
        Assert.Single(worldResultsC1, r => r.ObjectId == testChestId && r.Approved);
        Assert.Single(worldResultsC1, r => r.ObjectId == testChestId && !r.Approved);
        Assert.Contains(sushiResults, r => r.ActionKind == 5 && r.Approved);
        Assert.NotNull(assembledSaveC1);
        Assert.True(SaveBundleCodec.TryUnpack(assembledSaveC1!, out var gJson, out _, out _, out var saveErr), $"Live save bundle SHA-256 unpack failed: {saveErr}");
        Assert.False(string.IsNullOrWhiteSpace(gJson));
        c1.SendTo(PeerId.Host, new SaveAckPacket { TransferId = assembledTransferId, FingerprintHash = assembledFingerprint, Loaded = true }, DeliveryChannel.ReliableOrdered);
        for (int k = 0; k < 10; k++) { double now = (DateTime.UtcNow - t0).TotalSeconds; c1.Update(now); c2.Update(now); await Task.Delay(20); }

        // Screenshot 0: Native Title Screen with injected "Кооператив" / "Co-op" menu button (modal closed!)
        await Http.GetStringAsync($"{baseUrl}/ui?open=false");
        await Task.Delay(250);
        await CaptureAndVerifyScreenshotAsync(baseUrl, "00_title_native_menu.png", c1, c2, t0);

        // Screenshot 1: Title Screen + Co-op Lobby UI open
        await Http.GetStringAsync($"{baseUrl}/ui?open=true&tab=0");
        await Task.Delay(200);
        await CaptureAndVerifyScreenshotAsync(baseUrl, "01_title_lobby_ui.png", c1, c2, t0);

        // Screenshot 2: Diagnostics Tab showing all 10 patch modules & 52 patches
        await Http.GetStringAsync($"{baseUrl}/ui?open=true&tab=2");
        await Task.Delay(200);
        await CaptureAndVerifyScreenshotAsync(baseUrl, "02_title_diagnostics_ui.png", c1, c2, t0);

        // Close big Lobby window so gameplay scenes are unobstructed (Party HUD stays visible)
        await Http.GetStringAsync($"{baseUrl}/ui?open=false");

        // 3. Continue game from Title -> Boat (DR_Lobby) & verify remote multi-sprite avatar side-by-side!
        await Http.GetStringAsync($"{baseUrl}/continue-game");
        // Wait for DR_Lobby_Entry to settle, skipping any morning dialogue/cutscene if present
        await Task.Delay(3000);
        await Http.GetStringAsync($"{baseUrl}/skip-cutscene");
        var lobbyInfo = await WaitForSceneAsync(baseUrl, (sc, hasP) =>
            sc.Equals("DR_Lobby", StringComparison.OrdinalIgnoreCase) && hasP, c1, c2, t0, 25.0);
        string lobbyScene = lobbyInfo.GetProperty("scene").GetString() ?? "";
        if (!lobbyScene.Equals("DR_Lobby", StringComparison.OrdinalIgnoreCase))
        {
            // Force direct GoToLobbyFromEntry if morning intro cutscene was still active
            await Http.GetStringAsync($"{baseUrl}/skip-cutscene");
            lobbyInfo = await WaitForSceneAsync(baseUrl, (sc, hasP) =>
                sc.Equals("DR_Lobby", StringComparison.OrdinalIgnoreCase) && hasP, c1, c2, t0, 20.0);
            lobbyScene = lobbyInfo.GetProperty("scene").GetString() ?? "";
        }
        Assert.True(lobbyScene.Equals("DR_Lobby", StringComparison.OrdinalIgnoreCase),
            $"Expected DR_Lobby after continue-game, got scene='{lobbyScene}' payload={lobbyInfo}");

        await Task.Delay(1200);
        await MirrorBotBesideLocalPlayerAsync(baseUrl, c1, c2, t0, offsetX: -1.4f, offsetY: 0.0f, fireVisualEffects: false);
        var afterBoat = JsonDocument.Parse(await Http.GetStringAsync($"{baseUrl}/player-info")).RootElement;
        Assert.True(afterBoat.GetProperty("activeRemoteAvatars").GetInt32() >= 1, $"Remote avatar did not spawn on Boat: {afterBoat}");
        Assert.True(afterBoat.GetProperty("timeScale").GetDouble() >= 0.99, "Time.timeScale frozen on Boat!");
        await CaptureAndVerifyScreenshotAsync(baseUrl, "03_boat_lobby_coop.png", c1, c2, t0);

        // 4. Dive into Blue Hole -> verify underwater remote avatar + multi-sprite layers + harpoon/tracer + no freeze!
        await GetOkAsync($"{baseUrl}/go-dive");
        var diveInfo = await WaitForSceneAsync(baseUrl, (sc, hasP) =>
            hasP && !sc.Equals("DR_Lobby", StringComparison.OrdinalIgnoreCase) && !sc.Contains("Title", StringComparison.OrdinalIgnoreCase), c1, c2, t0, 35.0);
        string diveScene = diveInfo.GetProperty("scene").GetString() ?? "";
        Assert.True(!diveScene.Equals("DR_Lobby", StringComparison.OrdinalIgnoreCase) && !diveScene.Contains("Title", StringComparison.OrdinalIgnoreCase),
            $"Expected Blue Hole dive scene, still on '{diveScene}': {diveInfo}");
        Assert.True(diveInfo.GetProperty("hasPlayer").GetBoolean(), $"Blue Hole dive did not spawn PlayerCharacter: {diveInfo}");
        await Task.Delay(1200);
        await GetOkAsync($"{baseUrl}/skip-cutscene");
        // Wait for dive splash-in animation & PlayerCharacter underwater settle so both divers are center-frame
        var diveSettle = DateTime.UtcNow;
        while ((DateTime.UtcNow - diveSettle).TotalSeconds < 6.0)
        {
            double now = (DateTime.UtcNow - t0).TotalSeconds;
            c1.Update(now); c2.Update(now);
            var pj = await GetOkAsync($"{baseUrl}/player-info");
            using var pdoc = JsonDocument.Parse(pj);
            float py = pdoc.RootElement.GetProperty("y").GetSingle();
            int layerCount = pdoc.RootElement.TryGetProperty("layers", out var la) ? la.GetArrayLength() : 0;
            if (py < -2.0f && layerCount >= 2 && (DateTime.UtcNow - diveSettle).TotalSeconds >= 2.5)
                break;
            await Task.Delay(250);
        }
        await GetOkAsync($"{baseUrl}/skip-cutscene");
        await Task.Delay(400);
        await MirrorBotBesideLocalPlayerAsync(baseUrl, c1, c2, t0, offsetX: 2.2f, offsetY: 0.2f, fireVisualEffects: true);

        // Also place BotDiverB 25m to the right so the off-screen teammate arrow indicator renders on-screen!
        var diveMid = JsonDocument.Parse(await GetOkAsync($"{baseUrl}/player-info")).RootElement;
        c2.SendTo(PeerId.Host, new DiverTransformPacket
        {
            PeerId = c2.LocalPeerId.Value,
            SceneEpoch = 1,
            SceneName = diveMid.GetProperty("scene").GetString() ?? "A01_01_01",
            X = diveMid.GetProperty("x").GetSingle() + 25f,
            Y = diveMid.GetProperty("y").GetSingle() - 3f,
            Z = diveMid.GetProperty("z").GetSingle()
        }, DeliveryChannel.Unreliable);
        for (int k = 0; k < 5; k++) { double now = (DateTime.UtcNow - t0).TotalSeconds; c1.Update(now); c2.Update(now); await Task.Delay(30); }

        var afterDive = JsonDocument.Parse(await GetOkAsync($"{baseUrl}/player-info")).RootElement;
        Assert.True(afterDive.GetProperty("activeRemoteAvatars").GetInt32() >= 1, $"Remote avatar did not spawn in Blue Hole: {afterDive}");
        Assert.True(afterDive.GetProperty("timeScale").GetDouble() >= 0.99, "Time.timeScale frozen in Blue Hole!");
        Assert.False(afterDive.GetProperty("isDead").GetBoolean(), $"Local Dave MUST be ALIVE in Blue Hole (not dead/GAME OVER!): {afterDive}");
        Assert.False(afterDive.GetProperty("isDowned").GetBoolean(), $"Local Dave MUST NOT be downed on dive entry: {afterDive}");
        Assert.True(afterDive.GetProperty("oxygen").GetDouble() > 50.0, $"Local Dave oxygen must be healthy (>50) in Blue Hole: {afterDive}");
        await CaptureAndVerifyScreenshotAsync(baseUrl, "04_bluehole_dive_coop.png", c1, c2, t0);

        // 5. Enter Bancho Sushi Bar -> open shift & verify remote waiter side-by-side + no softlock!
        await GetOkAsync($"{baseUrl}/go-sushibar");
        var sushiInfo = await WaitForSceneAsync(baseUrl, (sc, hasP) =>
            sc.Equals("DR_SushiBar", StringComparison.OrdinalIgnoreCase) && hasP, c1, c2, t0, 35.0);
        Assert.True(sushiInfo.GetProperty("scene").GetString()?.Equals("DR_SushiBar", StringComparison.OrdinalIgnoreCase) == true,
            $"SushiBar did not load: {sushiInfo}");
        await Task.Delay(1500);
        await GetOkAsync($"{baseUrl}/skip-cutscene");
        await Task.Delay(500);
        await MirrorBotBesideLocalPlayerAsync(baseUrl, c1, c2, t0, offsetX: -1.6f, offsetY: 0.0f, fireVisualEffects: false);
        var afterSushi = JsonDocument.Parse(await GetOkAsync($"{baseUrl}/player-info")).RootElement;
        Assert.True(afterSushi.GetProperty("activeRemoteAvatars").GetInt32() >= 1, $"Remote waiter did not spawn in Sushi Bar: {afterSushi}");
        Assert.True(afterSushi.GetProperty("timeScale").GetDouble() >= 0.99, "Time.timeScale frozen in Sushi Bar!");
        await CaptureAndVerifyScreenshotAsync(baseUrl, "05_sushibar_coop.png", c1, c2, t0);

        // 6. Visit Otto's Farm (DR_Farm) -> verify Hub multi-sprite remote avatar + zero freeze!
        await GetOkAsync($"{baseUrl}/go-farm");
        var farmInfo = await WaitForSceneAsync(baseUrl, (sc, hasP) =>
            sc.Equals("DR_Farm", StringComparison.OrdinalIgnoreCase) && hasP, c1, c2, t0, 35.0);
        Assert.True(farmInfo.GetProperty("scene").GetString()?.Equals("DR_Farm", StringComparison.OrdinalIgnoreCase) == true,
            $"Farm did not load: {farmInfo}");
        await Task.Delay(1500);
        await GetOkAsync($"{baseUrl}/skip-cutscene");
        await Task.Delay(500);
        await MirrorBotBesideLocalPlayerAsync(baseUrl, c1, c2, t0, offsetX: -1.6f, offsetY: 0.0f, fireVisualEffects: false);
        var afterFarm = JsonDocument.Parse(await GetOkAsync($"{baseUrl}/player-info")).RootElement;
        Assert.True(afterFarm.GetProperty("activeRemoteAvatars").GetInt32() >= 1, $"Remote avatar did not spawn on Farm: {afterFarm}");
        Assert.True(afterFarm.GetProperty("timeScale").GetDouble() >= 0.99, "Time.timeScale frozen on Farm!");
        await CaptureAndVerifyScreenshotAsync(baseUrl, "06_farm_coop.png", c1, c2, t0);

        await Http.GetStringAsync($"{baseUrl}/stop");
    }
}
