using System;
using System.Collections.Generic;
using System.Linq;
using CoopDivers.Core.Transport;

namespace CoopDivers.Core.World;

/// <summary>
/// Tracks the Blue Hole vertical additive scene stack (A -> B -> C -> ...) and computes
/// the union of additive layers required by all active divers so SceneContext.IsUnloadable
/// never unloads a depth layer containing another player.
/// </summary>
public sealed class SceneRoadmapLedger
{
    private readonly List<int> _orderedLayers = new();
    private readonly Dictionary<PeerId, HashSet<int>> _peerActiveLayers = new();

    public uint SceneEpoch { get; private set; }
    public int FishSpawnSeed { get; private set; }
    public IReadOnlyList<int> OrderedLayers => _orderedLayers;

    public void SetRoadmap(uint sceneEpoch, IEnumerable<int> layerSceneTids, int fishSpawnSeed)
    {
        SceneEpoch = sceneEpoch;
        FishSpawnSeed = fishSpawnSeed;
        _orderedLayers.Clear();
        _peerActiveLayers.Clear();
        foreach (var tid in layerSceneTids)
        {
            if (tid != 0 && !_orderedLayers.Contains(tid))
                _orderedLayers.Add(tid);
        }
    }

    public void UpdatePeerActiveLayers(PeerId peer, IEnumerable<int> activeLayerTids)
    {
        if (!_peerActiveLayers.TryGetValue(peer, out var set))
        {
            set = new HashSet<int>();
            _peerActiveLayers[peer] = set;
        }
        set.Clear();
        foreach (var tid in activeLayerTids)
        {
            if (tid != 0) set.Add(tid);
        }
    }

    public void RemovePeer(PeerId peer) => _peerActiveLayers.Remove(peer);

    /// <summary>
    /// Returns true if the given additive scene TID is currently needed by ANY connected diver
    /// (including immediate neighbors in the vertical roadmap so transitions stay seamless).
    /// </summary>
    public bool IsLayerRequiredByAnyPeer(int sceneTid, int neighborPadding = 1)
    {
        if (sceneTid == 0) return false;
        int targetIdx = _orderedLayers.IndexOf(sceneTid);
        foreach (var peerLayers in _peerActiveLayers.Values)
        {
            if (peerLayers.Contains(sceneTid))
                return true;
            if (targetIdx >= 0 && neighborPadding > 0)
            {
                foreach (var activeTid in peerLayers)
                {
                    int activeIdx = _orderedLayers.IndexOf(activeTid);
                    if (activeIdx >= 0 && Math.Abs(activeIdx - targetIdx) <= neighborPadding)
                        return true;
                }
            }
        }
        return false;
    }

    public int[] GetUnionRequiredLayers(int neighborPadding = 1)
    {
        var result = new HashSet<int>();
        foreach (var peerLayers in _peerActiveLayers.Values)
        {
            foreach (var tid in peerLayers)
            {
                result.Add(tid);
                int idx = _orderedLayers.IndexOf(tid);
                if (idx >= 0)
                {
                    for (int d = -neighborPadding; d <= neighborPadding; d++)
                    {
                        int n = idx + d;
                        if (n >= 0 && n < _orderedLayers.Count)
                            result.Add(_orderedLayers[n]);
                    }
                }
            }
        }
        return result.OrderBy(x => x).ToArray();
    }

    public void Clear()
    {
        _orderedLayers.Clear();
        _peerActiveLayers.Clear();
        SceneEpoch = 0;
        FishSpawnSeed = 0;
    }
}
