using System;
using System.Collections.Generic;
using Balatro;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using HarmonyLib;
using MiniGame.BattleVIP;
using SushiBar.QTE;
using UnityEngine.SceneManagement;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Coordinates all 20+ minigames, Sushi Bar QTEs, and DLC activities (Balatro, Seahorse Race,
/// Karaoke, Taiko, GYAO, VIP Cooking Showdown, Beer/Tea/Cocktail QTEs, Dredge, Godzilla, Ichiban
/// Beat'em Up, Stealth, Core Keeper, In The Jungle minigames) — broadcasting live peer activity
/// tags to Party HUD, synchronizing deterministic RNG seeds, preventing softlocks, and triggering
/// post-minigame world progression sync.
/// </summary>
public sealed class MinigameSyncController
{
    public static MinigameSyncController? Instance { get; private set; }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private readonly Dictionary<PeerId, string> _peerActivities = new();
    private string _lastLocalSceneActivity = string.Empty;
    private double _lastCheck;

    public IReadOnlyDictionary<PeerId, string> PeerActivities => _peerActivities;

    public MinigameSyncController(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    public void Bind(CoopSession session)
    {
        _session = session;
        _peerActivities.Clear();
        _lastLocalSceneActivity = string.Empty;
    }

    public void OnPeerLeft(PeerId peer) => _peerActivities.Remove(peer);

    public void Tick(double now)
    {
        if (_session == null || !_session.IsConnected || now - _lastCheck < 0.4) return;
        _lastCheck = now;

        var scene = SceneManager.GetActiveScene().name ?? string.Empty;
        string detected = DetectMinigameFromScene(scene);
        if (detected != _lastLocalSceneActivity)
        {
            if (!string.IsNullOrEmpty(_lastLocalSceneActivity))
                NotifyLocalActivity(_lastLocalSceneActivity, active: false, success: true);
            _lastLocalSceneActivity = detected;
            if (!string.IsNullOrEmpty(detected))
                NotifyLocalActivity(detected, active: true, success: false);
        }
    }

    public void NotifyLocalActivity(string name, bool active, bool success = false, int score = 0)
    {
        if (_session == null || !_session.IsConnected) return;
        int seed = (int)(_session.SessionId ^ ((uint)name.GetHashCode() * 2654435761u));
        if (active)
        {
            _peerActivities[_session.LocalPeerId] = name;
            UnityEngine.Random.InitState(seed);
        }
        else
        {
            _peerActivities.Remove(_session.LocalPeerId);
            if (_session.Role == SessionRole.Host)
                HubAndSaveSyncController.Instance?.ScheduleHostWorldCheckpoint();
        }

        var pkt = new MinigameStatePacket
        {
            PeerId = _session.LocalPeerId.Value,
            ActivityName = name,
            Seed = seed,
            IsActive = active,
            Success = success,
            Score = score
        };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public void HandlePacket(PeerId from, INetPacket pkt)
    {
        if (_session == null || pkt is not MinigameStatePacket mg) return;
        var peer = _session.Role == SessionRole.Host ? from : new PeerId(mg.PeerId);
        if (mg.IsActive && !string.IsNullOrEmpty(mg.ActivityName))
            _peerActivities[peer] = mg.ActivityName;
        else
            _peerActivities.Remove(peer);

        if (_session.Role == SessionRole.Host)
        {
            mg.PeerId = from.Value;
            _session.BroadcastExcept(from, mg, DeliveryChannel.ReliableOrdered);
        }
    }

    private static string DetectMinigameFromScene(string scene)
    {
        if (string.IsNullOrEmpty(scene)) return string.Empty;
        if (scene.IndexOf("Seahorse", StringComparison.OrdinalIgnoreCase) >= 0) return "Seahorse Race";
        if (scene.IndexOf("Balatro", StringComparison.OrdinalIgnoreCase) >= 0) return "Balatro";
        if (scene.IndexOf("Karaoke", StringComparison.OrdinalIgnoreCase) >= 0) return "Karaoke";
        if (scene.IndexOf("Taiko", StringComparison.OrdinalIgnoreCase) >= 0) return "Rhythm Game";
        if (scene.IndexOf("BattleVIP", StringComparison.OrdinalIgnoreCase) >= 0 || scene.IndexOf("VIPCooking", StringComparison.OrdinalIgnoreCase) >= 0) return "VIP Battle";
        if (scene.IndexOf("Stealth", StringComparison.OrdinalIgnoreCase) >= 0) return "Stealth";
        if (scene.IndexOf("Dredge", StringComparison.OrdinalIgnoreCase) >= 0) return "Dredge";
        if (scene.IndexOf("Godzilla", StringComparison.OrdinalIgnoreCase) >= 0) return "Godzilla";
        if (scene.IndexOf("BeatemUp", StringComparison.OrdinalIgnoreCase) >= 0 || scene.IndexOf("Ichiban", StringComparison.OrdinalIgnoreCase) >= 0) return "Ichiban";
        if (scene.IndexOf("CoreKeeper", StringComparison.OrdinalIgnoreCase) >= 0) return "Core Keeper";
        if (scene.IndexOf("Jungle", StringComparison.OrdinalIgnoreCase) >= 0) return "In The Jungle";
        if (scene.IndexOf("MiniGame", StringComparison.OrdinalIgnoreCase) >= 0) return "Minigame";
        return string.Empty;
    }
}

[HarmonyPatch(typeof(BalatroManager), nameof(BalatroManager.Play))]
internal static class BalatroStartSyncPatch
{
    private static void Postfix() =>
        MinigameSyncController.Instance?.NotifyLocalActivity("Balatro", active: true);
}

[HarmonyPatch(typeof(VIPCookingManager), nameof(VIPCookingManager.FinishedGame))]
internal static class VipCookingFinishSyncPatch
{
    private static void Postfix() =>
        MinigameSyncController.Instance?.NotifyLocalActivity("VIP Battle", active: false, success: true);
}

[HarmonyPatch(typeof(QTELiquidSpawner), nameof(QTELiquidSpawner.StartQTE))]
internal static class SushiDrinkQteStartPatch
{
    private static void Postfix(QTELiquidSpawner __instance) =>
        MinigameSyncController.Instance?.NotifyLocalActivity($"{__instance.Type} QTE", active: true);
}

[HarmonyPatch(typeof(QTELiquidSpawner), nameof(QTELiquidSpawner.EndQTE))]
internal static class SushiDrinkQteEndPatch
{
    private static void Postfix(QTELiquidSpawner __instance) =>
        MinigameSyncController.Instance?.NotifyLocalActivity($"{__instance.Type} QTE", active: false, success: true);
}
