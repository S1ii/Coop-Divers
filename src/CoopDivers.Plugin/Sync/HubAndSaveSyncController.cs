using System;
using System.Collections.Generic;
using BepInEx.Logging;
using CoopDivers.Core.Protocol;
using CoopDivers.Core.Session;
using CoopDivers.Core.Transport;
using CoopDivers.Core.World;
using DR.Save;
using HarmonyLib;
using SushiBar;

namespace CoopDivers.Plugin.Sync;

/// <summary>
/// Synchronizes Host DR.Save bundles (SHA-256 verified, chunked transfer) to joining Clients
/// and replicates shared IngredientsStorage deltas in real time.
/// </summary>
public sealed class HubAndSaveSyncController
{
    public static HubAndSaveSyncController? Instance { get; private set; }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private readonly SaveTransferAssembler _clientAssembler = new();
    private uint _nextTransferId = 1;
    private bool _applyingRemote;

    public string LastSaveSyncStatus { get; private set; } = "Idle";

    public HubAndSaveSyncController(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    public void Bind(CoopSession session)
    {
        _session = session;
        _clientAssembler.Reset();
        LastSaveSyncStatus = "Ready";
    }

    public void SendHostSaveBundleToPeer(PeerId peer)
    {
        if (_session == null || _session.Role != SessionRole.Host) return;
        try
        {
            if (!Singleton<DR.Save.SaveSystem>.hasInstance) return;
            var saveSys = Singleton<DR.Save.SaveSystem>.Instance;
            string gameJson = saveSys.GameDataManager?.GetDataStringFromFile(0, SaveSlotType.Auto) ?? "{}";
            string playerJson = saveSys.PlayerDataManager?.GetDataStringFromFile(0, SaveSlotType.Auto) ?? "{}";
            string photoJson = saveSys.PhotoDataManager?.GetDataStringFromFile(0, SaveSlotType.Auto) ?? "{}";

            var bundle = SaveBundleCodec.Pack(gameJson, playerJson, photoJson);
            var chunks = SaveBundleCodec.SplitIntoChunks(_nextTransferId++, bundle);
            foreach (var chunk in chunks)
                _session.SendTo(peer, chunk, DeliveryChannel.ReliableOrdered);

            LastSaveSyncStatus = $"Sent {bundle.Length} bytes ({chunks.Count} chunks) to {peer}";
            _log.LogInfo($"[SaveSync] {LastSaveSyncStatus}");
        }
        catch (Exception ex)
        {
            LastSaveSyncStatus = $"Host save pack failed: {ex.Message}";
            _log.LogWarning($"[SaveSync] {LastSaveSyncStatus}");
        }
    }

    public void OnLocalIngredientsAdded(int id, int count, Place place)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected) return;
        int total = SingletonNoMono<IngredientsStorage>.hasInstance
            ? SingletonNoMono<IngredientsStorage>.Instance.GetPlaceIngredientsCount(id, place)
            : count;

        var pkt = new IngredientsDeltaPacket
        {
            IngredientId = id,
            Place = (int)place,
            Delta = count,
            AuthoritativeCount = total
        };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public void HandlePacket(PeerId from, INetPacket pkt)
    {
        if (_session == null) return;
        switch (pkt)
        {
            case SaveChunkPacket chunk when _session.Role == SessionRole.Client:
                if (_clientAssembler.AddChunk(chunk, out var bundle) && bundle != null)
                {
                    bool ok = SaveBundleCodec.TryUnpack(bundle, out _, out _, out _, out var err);
                    LastSaveSyncStatus = ok ? $"Verified host save ({bundle.Length} bytes)" : $"Save verify failed: {err}";
                    _session.SendTo(PeerId.Host, new SaveAckPacket
                    {
                        TransferId = chunk.TransferId,
                        FingerprintHash = chunk.FingerprintHash,
                        Loaded = ok,
                        Error = err
                    }, DeliveryChannel.ReliableOrdered);
                    _log.LogInfo($"[SaveSync] {LastSaveSyncStatus}");
                }
                break;

            case SaveAckPacket ack when _session.Role == SessionRole.Host:
                _session.SetPeerSaveSynced(from, ack.Loaded);
                LastSaveSyncStatus = ack.Loaded ? $"{from} save synced" : $"{from} save rejected: {ack.Error}";
                break;

            case IngredientsDeltaPacket ing:
                if (_session.Role == SessionRole.Host)
                {
                    ApplyIngredientDelta(ing);
                    _session.BroadcastExcept(from, ing, DeliveryChannel.ReliableOrdered);
                }
                else
                {
                    ApplyIngredientDelta(ing);
                }
                break;
        }
    }

    private void ApplyIngredientDelta(IngredientsDeltaPacket ing)
    {
        if (!SingletonNoMono<IngredientsStorage>.hasInstance || ing.Delta == 0) return;
        _applyingRemote = true;
        try
        {
            var storage = SingletonNoMono<IngredientsStorage>.Instance;
            if (ing.Delta > 0)
                storage.AddIngredients(ing.IngredientId, ing.Delta, (Place)ing.Place);
            else
                storage.Decrease(ing.IngredientId, (Place)ing.Place, -ing.Delta, dontChangeNew: true);
        }
        catch { }
        finally { _applyingRemote = false; }
    }
}

[HarmonyPatch(typeof(IngredientsStorage), nameof(IngredientsStorage.AddIngredients))]
internal static class IngredientsAddSyncPatch
{
    private static void Postfix(int ingredientsID, int count, Place place) =>
        HubAndSaveSyncController.Instance?.OnLocalIngredientsAdded(ingredientsID, count, place);
}
