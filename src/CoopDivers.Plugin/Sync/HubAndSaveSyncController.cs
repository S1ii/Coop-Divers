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
/// Synchronizes Host DR.Save bundles (SHA-256 verified, chunked transfer) into Client memory
/// WITHOUT overwriting the Client's local single-player disk saves, plus real-time synchronization
/// of CommonDefine (Gold/Bei), IngredientsStorage, and pooled remote dive catches (LootBox -> IngredientsStorage).
/// </summary>
public sealed class HubAndSaveSyncController
{
    public static HubAndSaveSyncController? Instance { get; private set; }

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private readonly SaveTransferAssembler _clientAssembler = new();
    private readonly List<(int ItemTid, int Count, int Grade)> _remoteDiveCatches = new();
    private uint _nextTransferId = 1;
    private bool _applyingRemote;

    public string LastSaveSyncStatus { get; private set; } = "Idle";
    public int PooledRemoteCatchCount => _remoteDiveCatches.Count;

    public HubAndSaveSyncController(ManualLogSource log)
    {
        _log = log;
        Instance = this;
    }

    public void Bind(CoopSession session)
    {
        _session = session;
        _clientAssembler.Reset();
        _remoteDiveCatches.Clear();
        LastSaveSyncStatus = "Ready";
    }

    public bool AllowLocalDiskSave()
    {
        // Never overwrite user's real disk saves during automated E2E runs!
        if (Bootstrap.SilentBackgroundMode.IsActive)
            return false;
        // Clients NEVER overwrite their local single-player save files while playing on a Host's campaign!
        if (_session != null && _session.IsConnected && _session.Role == SessionRole.Client)
            return false;
        return true;
    }

    public void SendHostSaveBundleToPeer(PeerId peer)
    {
        if (_session == null || _session.Role != SessionRole.Host) return;
        try
        {
            if (!Singleton<DR.Save.SaveSystem>.hasInstance) return;
            var saveSys = Singleton<DR.Save.SaveSystem>.Instance;
            string gameJson = saveSys.GameDataManager?.GetDataStringFromFile(0, SaveSlotType.Auto) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(gameJson) && saveSys.GameDataManager?.GameSave != null)
            {
                try
                {
                    var jc = Type.GetType("Newtonsoft.Json.JsonConvert, Newtonsoft.Json");
                    var ser = jc?.GetMethod("SerializeObject", new[] { typeof(object) });
                    gameJson = ser?.Invoke(null, new object[] { saveSys.GameDataManager.GameSave }) as string ?? "{}";
                }
                catch { gameJson = "{}"; }
            }
            if (string.IsNullOrWhiteSpace(gameJson)) gameJson = "{}";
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

    private bool ApplyHostSaveInMemory(string gameJson, string playerJson, string photoJson, out string error)
    {
        error = string.Empty;
        try
        {
            if (!Singleton<DR.Save.SaveSystem>.hasInstance)
            {
                error = "SaveSystem not initialized";
                return false;
            }
            var saveSys = Singleton<DR.Save.SaveSystem>.Instance;
            bool loadedGame = false;
            if (!string.IsNullOrWhiteSpace(gameJson) && gameJson != "{}" && saveSys.GameDataManager != null)
            {
                if (saveSys.GameDataManager.TryLoadFromJson(gameJson, out var gData) && gData != null)
                {
                    saveSys.GameDataManager.SetLoadedData(gData);
                    saveSys.GameDataManager.SetLastSavedTurn();
                    loadedGame = true;
                }
            }
            if (!string.IsNullOrWhiteSpace(photoJson) && photoJson != "{}" && saveSys.PhotoDataManager != null)
            {
                if (saveSys.PhotoDataManager.TryLoadFromJson(photoJson, out var phData) && phData != null)
                    saveSys.PhotoDataManager.SetLoadedData(phData);
            }
            if (!string.IsNullOrWhiteSpace(playerJson) && playerJson != "{}" && saveSys.PlayerDataManager != null)
            {
                if (saveSys.PlayerDataManager.TryLoadFromJson(playerJson, out var plData) && plData != null)
                    saveSys.PlayerDataManager.SetLoadedData(plData);
            }
            return loadedGame || gameJson == "{}";
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public void OnLocalIngredientsAdded(int id, int count, Place place)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || count == 0) return;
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

    public void OnLocalGoodsAdded(GoodsType type, int delta)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || delta == 0) return;
        var pkt = new EconomyDeltaPacket
        {
            GoodsType = (int)type,
            Delta = delta,
            AuthoritativeTotal = 0
        };
        if (_session.Role == SessionRole.Host)
            _session.BroadcastAll(pkt, DeliveryChannel.ReliableOrdered);
        else
            _session.SendTo(PeerId.Host, pkt, DeliveryChannel.ReliableOrdered);
    }

    public void OnLocalLootBoxAdded(int itemTid, int count, int grade)
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || itemTid <= 0 || count <= 0) return;
        if (_session.Role == SessionRole.Client)
        {
            _session.SendTo(PeerId.Host, new DiverLootEventPacket
            {
                PeerId = _session.LocalPeerId.Value,
                ItemTid = itemTid,
                Count = count,
                Grade = grade
            }, DeliveryChannel.ReliableOrdered);
        }
    }

    public void FlushRemoteCatchesOnDiveResult()
    {
        if (_session == null || _session.Role != SessionRole.Host || _remoteDiveCatches.Count == 0) return;
        if (!SingletonNoMono<LootBox>.hasInstance) return;

        _applyingRemote = true;
        try
        {
            var box = SingletonNoMono<LootBox>.Instance;
            foreach (var (tid, count, grade) in _remoteDiveCatches)
            {
                try { box.AddIgnoreOverloaded(tid, count, grade); } catch { }
            }
            _log.LogInfo($"[SaveSync] Merged {_remoteDiveCatches.Count} remote diver catch entries into Host dive results.");
            _remoteDiveCatches.Clear();
        }
        finally { _applyingRemote = false; }
    }

    public void HandlePacket(PeerId from, INetPacket pkt)
    {
        if (_session == null) return;
        switch (pkt)
        {
            case SaveChunkPacket chunk when _session.Role == SessionRole.Client:
                if (_clientAssembler.AddChunk(chunk, out var bundle) && bundle != null)
                {
                    bool unpacked = SaveBundleCodec.TryUnpack(bundle, out var gJson, out var pJson, out var phJson, out var err);
                    bool applied = unpacked && ApplyHostSaveInMemory(gJson, pJson, phJson, out err);
                    LastSaveSyncStatus = applied
                        ? $"Loaded host save in-memory ({bundle.Length} bytes)"
                        : $"Save sync failed: {err}";
                    _session.SendTo(PeerId.Host, new SaveAckPacket
                    {
                        TransferId = chunk.TransferId,
                        FingerprintHash = chunk.FingerprintHash,
                        Loaded = applied,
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
                ApplyIngredientDelta(ing);
                if (_session.Role == SessionRole.Host)
                    _session.BroadcastExcept(from, ing, DeliveryChannel.ReliableOrdered);
                break;

            case EconomyDeltaPacket econ:
                ApplyEconomyDelta(econ);
                if (_session.Role == SessionRole.Host)
                    _session.BroadcastExcept(from, econ, DeliveryChannel.ReliableOrdered);
                break;

            case DiverLootEventPacket loot when _session.Role == SessionRole.Host:
                _remoteDiveCatches.Add((loot.ItemTid, loot.Count, loot.Grade));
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

    private void ApplyEconomyDelta(EconomyDeltaPacket econ)
    {
        if (!SingletonNoMono<CommonDefine>.hasInstance || econ.Delta == 0) return;
        _applyingRemote = true;
        try
        {
            SingletonNoMono<CommonDefine>.Instance.AddPlayerGoods((GoodsType)econ.GoodsType, econ.Delta);
        }
        catch { }
        finally { _applyingRemote = false; }
    }
}

[HarmonyPatch(typeof(DR.Save.SaveSystem), nameof(DR.Save.SaveSystem.SaveGameData))]
internal static class ClientSaveGameGuardPatch
{
    private static bool Prefix(ref bool __result)
    {
        if (HubAndSaveSyncController.Instance != null && !HubAndSaveSyncController.Instance.AllowLocalDiskSave())
        {
            __result = true;
            return false;
        }
        return true;
    }
}

[HarmonyPatch(typeof(DR.Save.SaveSystem), nameof(DR.Save.SaveSystem.SaveAllData))]
internal static class ClientSaveAllGuardPatch
{
    private static bool Prefix() =>
        HubAndSaveSyncController.Instance?.AllowLocalDiskSave() ?? true;
}

[HarmonyPatch(typeof(IngredientsStorage), nameof(IngredientsStorage.AddIngredients))]
internal static class IngredientsAddSyncPatch
{
    private static void Postfix(int ingredientsID, int count, Place place) =>
        HubAndSaveSyncController.Instance?.OnLocalIngredientsAdded(ingredientsID, count, place);
}

[HarmonyPatch(typeof(IngredientsStorage), nameof(IngredientsStorage.Decrease), new[] { typeof(int), typeof(Place), typeof(int), typeof(bool) })]
internal static class IngredientsDecreaseSyncPatch
{
    private static void Postfix(int ingredientsID, Place place, int count) =>
        HubAndSaveSyncController.Instance?.OnLocalIngredientsAdded(ingredientsID, -count, place);
}

[HarmonyPatch(typeof(CommonDefine), nameof(CommonDefine.AddPlayerGoods))]
internal static class EconomyAddGoodsSyncPatch
{
    private static void Postfix(GoodsType type, int value) =>
        HubAndSaveSyncController.Instance?.OnLocalGoodsAdded(type, value);
}

[HarmonyPatch(typeof(LootBox), nameof(LootBox.Add))]
internal static class LootBoxAddSyncPatch
{
    private static void Postfix(int id, int count, int bonusGrade, bool __result)
    {
        if (__result)
            HubAndSaveSyncController.Instance?.OnLocalLootBoxAdded(id, count, bonusGrade);
    }
}

[HarmonyPatch(typeof(LobbyPostRoutine), "StartDiveResultProcess")]
internal static class LobbyPostRoutineMergePatch
{
    private static void Prefix() =>
        HubAndSaveSyncController.Instance?.FlushRemoteCatchesOnDiveResult();
}
