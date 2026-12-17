using System;
using System.Collections.Generic;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using CoopDivers.Core.World;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Synchronizes scene transitions, deterministic Blue Hole additive roadmap (SceneContext),
/// and split-depth union layer retention so Host never unloads a depth layer containing another diver.
/// </summary>
public sealed class SceneSyncController
{
    public static SceneSyncController? Instance { get; private set; }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private string _lastReportedScene = string.Empty;
    private double _lastLayerReportTime;
    private bool _applyingRemoteTransition;

    public SceneRoadmapLedger Roadmap { get; } = new();
    public string ActiveSceneName => SceneManager.GetActiveScene().name ?? string.Empty;
    public bool IsApplyingRemoteTransition => _applyingRemoteTransition;

    public SceneSyncController(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    public void Bind(CoopSession session)
    {
        _session = session;
        _lastReportedScene = string.Empty;
        Roadmap.Clear();
    }

    public void OnPeerLeft(PeerId peer) => Roadmap.RemovePeer(peer);

    public void Tick(double now)
    {
        if (_session == null || !_session.IsConnected) return;

        var current = ActiveSceneName;
        if (!string.IsNullOrEmpty(current) && current != _lastReportedScene)
        {
            _lastReportedScene = current;
            if (_session.Role == SessionRole.Host)
            {
                _session.SetPeerScene(PeerId.Host, current);
                TryBroadcastCurrentBlueHoleRoadmap();
            }
            else if (_session.Role == SessionRole.Client)
            {
                _session.SendTo(PeerId.Host, new SceneLoadedPacket
                {
                    SceneEpoch = _session.SceneEpoch,
                    SceneName = current
                }, DeliveryChannel.ReliableOrdered);
            }
        }

        // Report active loaded additive scene layers every 0.5s for split-depth protection
        if (now - _lastLayerReportTime >= 0.5)
        {
            _lastLayerReportTime = now;
            ReportActiveAdditiveLayers();
        }
    }

    private void ReportActiveAdditiveLayers()
    {
        if (_session == null || !_session.IsConnected) return;
        var tids = CollectLoadedSceneTids();
        if (tids.Length == 0) return;

        if (_session.Role == SessionRole.Host)
        {
            Roadmap.UpdatePeerActiveLayers(PeerId.Host, tids);
        }
        else if (_session.Role == SessionRole.Client && _session.LocalPeerId.IsValid)
        {
            _session.SendTo(PeerId.Host, new AdditiveLayersPacket
            {
                SceneEpoch = _session.SceneEpoch,
                PeerId = _session.LocalPeerId.Value,
                ActiveLayerTids = tids
            }, DeliveryChannel.Unreliable);
        }
    }

    private static int[] CollectLoadedSceneTids()
    {
        var list = new List<int>();
        try
        {
            if (!Singleton<DataManager>.hasInstance) return Array.Empty<int>();
            var dm = Singleton<DataManager>.Instance;
            int count = SceneManager.sceneCount;
            for (int i = 0; i < count; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (!sc.isLoaded) continue;
                int tid = dm.GetSceneTID(sc.name);
                if (tid > 0 && !list.Contains(tid)) list.Add(tid);
            }
        }
        catch { }
        return list.ToArray();
    }

    private void TryBroadcastCurrentBlueHoleRoadmap()
    {
        if (_session == null || _session.Role != SessionRole.Host) return;
        try
        {
            if (!SingletonNoMono<SceneContext>.hasInstance) return;
            var ctx = SingletonNoMono<SceneContext>.Instance;
            var cached = ctx.GetSelectedMapLayerCached;
            if (cached == null || cached.Count == 0) return;

            var tids = new List<int>();
            foreach (var layer in cached)
            {
                if (layer != null && layer.SceneID > 0)
                    tids.Add(layer.SceneID);
            }
            if (tids.Count == 0) return;

            int seed = (int)(_session.SessionId ^ (_session.SceneEpoch * 2654435761u));
            Roadmap.SetRoadmap(_session.SceneEpoch, tids, seed);
            _session.BroadcastAll(new MapRoadmapPacket
            {
                SceneEpoch = _session.SceneEpoch,
                LayerSceneTids = tids.ToArray(),
                FishSpawnSeed = seed
            }, DeliveryChannel.ReliableOrdered);
            _log.LogInfo($"[SceneSync] Broadcast Blue Hole roadmap ({tids.Count} layers, seed={seed}).");
        }
        catch (Exception ex)
        {
            _log.LogWarning($"[SceneSync] Roadmap broadcast skipped: {ex.Message}");
        }
    }

    public void OnHostInitiatedSceneChange(string sceneName, SceneTransitionType transitionType)
    {
        if (_session == null || _session.Role != SessionRole.Host || !_session.IsConnected || _applyingRemoteTransition)
            return;
        if (string.IsNullOrEmpty(sceneName) || sceneName == SceneLoader.k_SceneName_EmptyScene)
            return;

        // If split hubs are allowed, do not force-pull clients between peaceful hubs
        if (_session.Settings.AllowSplitHubs && IsPeacefulHubScene(sceneName))
            return;

        uint epoch = _session.AdvanceSceneEpoch();
        int seed = (int)(_session.SessionId ^ (epoch * 16777619u));
        _session.BroadcastAll(new SceneTransitionPacket
        {
            SceneEpoch = epoch,
            SceneName = sceneName,
            TransitionType = (int)transitionType,
            RandomSeed = seed
        }, DeliveryChannel.ReliableOrdered);
        _log.LogInfo($"[SceneSync] Host commanding scene transition -> {sceneName} (epoch={epoch})");
    }

    public static bool IsPeacefulHubScene(string sceneName) =>
        sceneName == SceneLoader.k_SceneName_LobbyMain
        || sceneName == SceneLoader.k_SceneName_Farm
        || sceneName == SceneLoader.k_SceneName_FishFarm
        || sceneName == SceneLoader.k_SceneName_SushiBar_Branch;

    public void HandlePacket(PeerId from, INetPacket pkt)
    {
        if (_session == null) return;
        switch (pkt)
        {
            case SceneLoadedPacket loaded when _session.Role == SessionRole.Host:
                _session.SetPeerScene(from, loaded.SceneName);
                break;

            case AdditiveLayersPacket layers when _session.Role == SessionRole.Host:
                Roadmap.UpdatePeerActiveLayers(from, layers.ActiveLayerTids);
                break;

            case MapRoadmapPacket rm when _session.Role == SessionRole.Client:
                Roadmap.SetRoadmap(rm.SceneEpoch, rm.LayerSceneTids, rm.FishSpawnSeed);
                UnityEngine.Random.InitState(rm.FishSpawnSeed);
                _log.LogInfo($"[SceneSync] Received Host Blue Hole roadmap ({rm.LayerSceneTids.Length} layers, seed={rm.FishSpawnSeed}).");
                break;

            case SceneTransitionPacket tr when _session.Role == SessionRole.Client:
                ApplyClientSceneTransition(tr);
                break;
        }
    }

    private void ApplyClientSceneTransition(SceneTransitionPacket tr)
    {
        if (string.IsNullOrEmpty(tr.SceneName) || tr.SceneName == ActiveSceneName)
            return;
        try
        {
            var loader = UnityEngine.Object.FindFirstObjectByType<SceneLoader>();
            if (loader == null) return;
            _applyingRemoteTransition = true;
            UnityEngine.Random.InitState(tr.RandomSeed);
            loader.ChangeSceneAsync(tr.SceneName, (SceneTransitionType)tr.TransitionType);
            _log.LogInfo($"[SceneSync] Client transitioning to {tr.SceneName} (epoch={tr.SceneEpoch})");
        }
        catch (Exception ex)
        {
            _log.LogWarning($"[SceneSync] Client transition failed: {ex.Message}");
        }
        finally
        {
            _applyingRemoteTransition = false;
        }
    }

    public bool ShouldBlockUnload(int sceneTid)
    {
        if (_session == null || !_session.IsConnected) return false;
        return Roadmap.IsLayerRequiredByAnyPeer(sceneTid, neighborPadding: 1);
    }
}

[HarmonyPatch(typeof(SceneContext), nameof(SceneContext.IsUnloadable))]
internal static class SceneContextUnloadablePatch
{
    private static void Postfix(int sceneId, ref bool __result)
    {
        if (!__result) return;
        var ctrl = SceneSyncController.Instance;
        if (ctrl != null && ctrl.ShouldBlockUnload(sceneId))
            __result = false;
    }
}

[HarmonyPatch(typeof(SceneLoader), nameof(SceneLoader.ChangeSceneAsync))]
internal static class SceneLoaderChangeScenePatch
{
    private static void Prefix(string sceneName, SceneTransitionType sceneTranstionType)
    {
        SceneSyncController.Instance?.OnHostInitiatedSceneChange(sceneName, sceneTranstionType);
    }
}

[HarmonyPatch(typeof(SceneLoader), nameof(SceneLoader.GoToLevelScene), new[] { typeof(string), typeof(SceneTransitionType) })]
internal static class SceneLoaderGoToLevelPatch
{
    private static void Prefix(string sceneName, SceneTransitionType transtionType)
    {
        SceneSyncController.Instance?.OnHostInitiatedSceneChange(sceneName, transtionType);
    }
}
