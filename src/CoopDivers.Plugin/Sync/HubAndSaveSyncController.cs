using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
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
/// Synchronizes Host DR.Save world/story/mission/sushi/farm/branch bundles (SHA-256 verified, chunked)
/// into Client memory WITHOUT overwriting the Client's local single-player disk saves, while
/// PRESERVING each Client's personal iDiver upgrades, crafted weapons, inventory, charms, costumes,
/// and personal wallet (with per-campaign client profile persistence under BepInEx/config/CoopDivers_Profiles).
/// Also syncs shared IngredientsStorage, shared positive income (personal spending stays personal!),
/// Farm actions, and pooled remote dive catches (LootBox -> IngredientsStorage).
/// </summary>
public sealed class HubAndSaveSyncController
{
    public static HubAndSaveSyncController? Instance { get; private set; }

    private static readonly string[] PersonalSaveDataFields =
    {
        "m_EquipSlotSave",
        "m_InventoryItemSlotData",
        "m_SubEquipmentData",
        "m_MVInvenItemDataDict",
        "m_KeyringSave",
        "m_GyaoSaveData"
    };

    private static readonly string[] PersonalPlayerInfoFields =
    {
        "m_Gold",
        "m_Bei",
        "m_EquipedCostumes"
    };

    private readonly ManualLogSource _log;
    private CoopSession? _session;
    private readonly SaveTransferAssembler _clientAssembler = new();
    private readonly List<(int ItemTid, int Count, int Grade)> _remoteDiveCatches = new();
    private uint _nextTransferId = 1;
    private bool _applyingRemote;
    private bool _clientHasLoadedCampaignOnce;
    private bool _hostCheckpointDirty;
    private double _hostCheckpointRequestedAt;
    private double _lastHostCheckpointSentAt = -10.0;

    public string LastSaveSyncStatus { get; private set; } = "Idle";
    public int PooledRemoteCatchCount => _remoteDiveCatches.Count;
    public bool PersonalGearPreserved { get; private set; }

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
        _clientHasLoadedCampaignOnce = false;
        _hostCheckpointDirty = false;
        PersonalGearPreserved = false;
        LastSaveSyncStatus = "Ready";
    }

    public void Tick(double now)
    {
        if (_session == null || !_session.IsConnected || _session.Role != SessionRole.Host)
            return;
        if (_hostCheckpointDirty && now - _hostCheckpointRequestedAt >= 2.5 && now - _lastHostCheckpointSentAt >= 5.0)
        {
            _hostCheckpointDirty = false;
            _lastHostCheckpointSentAt = now;
            foreach (var peer in _session.Peers.Keys)
                if (peer != PeerId.Host)
                    SendHostSaveBundleToPeer(peer);
        }
    }

    public void ScheduleHostWorldCheckpoint()
    {
        if (_applyingRemote || _session == null || !_session.IsConnected || _session.Role != SessionRole.Host)
            return;
        if (_session.Peers.Count <= 1) return;
        _hostCheckpointDirty = true;
        _hostCheckpointRequestedAt = UnityEngine.Time.unscaledTimeAsDouble;
    }

    public bool AllowLocalDiskSave()
    {
        // Never overwrite user's real disk saves during automated E2E runs!
        if (Bootstrap.SilentBackgroundMode.IsActive)
            return false;
        // Clients NEVER overwrite their local single-player save files while playing on a Host's campaign!
        // Instead, persist ONLY their personal co-op character profile under BepInEx/config/CoopDivers_Profiles.
        if (_session != null && _session.IsConnected && _session.Role == SessionRole.Client)
        {
            TrySaveClientPersonalProfile();
            return false;
        }
        return true;
    }

    private string? GetClientProfilePath()
    {
        if (_session == null || _session.SessionId == 0 || Bootstrap.SilentBackgroundMode.IsActive)
            return null;
        string name = _session.Peers.TryGetValue(_session.LocalPeerId, out var me) ? me.Name : "Diver";
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        var dir = Path.Combine(Paths.ConfigPath, "CoopDivers_Profiles");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"campaign_{_session.SessionId:X8}_{name}.json");
    }

    private static string? SerializeWithNewtonsoft(object obj)
    {
        try
        {
            var jc = Type.GetType("Newtonsoft.Json.JsonConvert, Newtonsoft.Json");
            var ser = jc?.GetMethod("SerializeObject", new[] { typeof(object) });
            return ser?.Invoke(null, new[] { obj }) as string;
        }
        catch { return null; }
    }

    private void TrySaveClientPersonalProfile()
    {
        try
        {
            var path = GetClientProfilePath();
            if (path == null || !Singleton<DR.Save.SaveSystem>.hasInstance) return;
            var save = Singleton<DR.Save.SaveSystem>.Instance.GameDataManager?.GameSave;
            if (save == null) return;
            var json = SaveDataBase.Serialize(save);
            if (!string.IsNullOrEmpty(json))
                File.WriteAllText(path, json);
        }
        catch { }
    }

    private static Dictionary<string, object?> CapturePersonalFields(SaveData source)
    {
        var bag = new Dictionary<string, object?>();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        foreach (var fname in PersonalSaveDataFields)
        {
            var f = typeof(SaveData).GetField(fname, flags);
            if (f != null) bag[fname] = f.GetValue(source);
        }
        if (source.playerInfo != null)
        {
            foreach (var pfname in PersonalPlayerInfoFields)
            {
                var pf = typeof(PlayerInfoSave).GetField(pfname, flags);
                if (pf != null) bag["pi." + pfname] = pf.GetValue(source.playerInfo);
            }
        }
        return bag;
    }

    private static void RestorePersonalFields(SaveData target, Dictionary<string, object?> bag)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        foreach (var fname in PersonalSaveDataFields)
        {
            if (bag.TryGetValue(fname, out var val) && val != null)
                typeof(SaveData).GetField(fname, flags)?.SetValue(target, val);
        }
        if (target.playerInfo != null)
        {
            foreach (var pfname in PersonalPlayerInfoFields)
            {
                if (bag.TryGetValue("pi." + pfname, out var val) && val != null)
                    typeof(PlayerInfoSave).GetField(pfname, flags)?.SetValue(target.playerInfo, val);
            }
        }
    }

    public void SendHostSaveBundleToAllClients()
    {
        if (_session == null || !_session.IsConnected || _session.Role != SessionRole.Host)
            return;
        _hostCheckpointDirty = false;
        _lastHostCheckpointSentAt = UnityEngine.Time.unscaledTimeAsDouble;
        foreach (var peer in _session.Peers.Keys)
            if (peer != PeerId.Host)
                SendHostSaveBundleToPeer(peer);
    }

    public void SendHostSaveBundleToPeer(PeerId peer)
    {
        if (_session == null || _session.Role != SessionRole.Host) return;
        try
        {
            if (!Singleton<DR.Save.SaveSystem>.hasInstance) return;
            var saveSys = Singleton<DR.Save.SaveSystem>.Instance;
            // Always serialize live in-memory SaveData on Host using Dave the Diver's native SaveDataBase.Serialize
            // (preserving ObscuredInt/ObscuredString converters and NEVER sending encrypted disk strings!)
            string gameJson = "{}";
            if (saveSys.GameDataManager?.GameSave != null)
            {
                var s = SaveDataBase.Serialize(saveSys.GameDataManager.GameSave);
                if (!string.IsNullOrWhiteSpace(s) && s.TrimStart().StartsWith("{")) gameJson = s;
            }

            string playerJson = "{}";
            try
            {
                var pData = Traverse.Create(saveSys.PlayerDataManager).Property("Data").GetValue<SavePlayerData>();
                if (pData != null)
                {
                    var s = SaveDataBase.Serialize(pData);
                    if (!string.IsNullOrWhiteSpace(s) && s.TrimStart().StartsWith("{")) playerJson = s;
                }
            }
            catch { }

            string photoJson = "{}";
            try
            {
                var phData = Traverse.Create(saveSys.PhotoDataManager).Property("Data").GetValue<SavePhotoData>();
                if (phData != null)
                {
                    var s = SaveDataBase.Serialize(phData);
                    if (!string.IsNullOrWhiteSpace(s) && s.TrimStart().StartsWith("{")) photoJson = s;
                }
            }
            catch { }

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
                // Preserve Client's personal iDiver upgrades, crafted weapons, charms, costumes, inventory & wallet!
                // CRITICAL: Only preserve after the Client has actually loaded a real initialized campaign save
                // (never preserve uninitialized Title defaults like m_Gold == -100 or null costumes!).
                Dictionary<string, object?>? preservedPersonal = null;
                if (_clientHasLoadedCampaignOnce && saveSys.GameDataManager.GameSave != null
                    && saveSys.GameDataManager.GameSave.GameInfo?.IntroChecked == true)
                {
                    preservedPersonal = CapturePersonalFields(saveSys.GameDataManager.GameSave);
                }
                else
                {
                    var profilePath = GetClientProfilePath();
                    if (profilePath != null && File.Exists(profilePath))
                    {
                        try
                        {
                            var profJson = File.ReadAllText(profilePath);
                            if (!string.IsNullOrWhiteSpace(profJson) && profJson.TrimStart().StartsWith("{"))
                            {
                                var profData = SaveDataBase.Deserialize<SaveData>(SaveDataType.GameData, profJson);
                                if (profData != null && profData.GameInfo?.IntroChecked == true)
                                    preservedPersonal = CapturePersonalFields(profData);
                            }
                        }
                        catch { }
                    }
                }

                // Deserialize directly via SaveDataBase.Deserialize (bypasses Dave's TryLoadFromJson bug where
                // !converted XOR-encrypts already-decrypted JSON and throws JsonReaderException '<' / '+')!
                var gData = SaveDataBase.Deserialize<SaveData>(SaveDataType.GameData, gameJson);
                if (gData != null)
                {
                    // Guard: never overwrite an already-initialized campaign save with a blank Title default!
                    if (_clientHasLoadedCampaignOnce && gData.GameInfo?.IntroChecked != true)
                    {
                        _log.LogInfo("[SaveSync] Ignored uninitialized Title save overwrite on active campaign.");
                        return true;
                    }
                    if (preservedPersonal != null)
                    {
                        RestorePersonalFields(gData, preservedPersonal);
                        PersonalGearPreserved = true;
                        _log.LogInfo("[SaveSync] Merged Host world/story checkpoint while preserving Client personal gear & inventory.");
                    }
                    saveSys.GameDataManager.SetLoadedData(gData);
                    saveSys.GameDataManager.SetLastSavedTurn();
                    if (gData.GameInfo?.IntroChecked == true)
                        _clientHasLoadedCampaignOnce = true;
                    loadedGame = true;
                }
            }
            if (!string.IsNullOrWhiteSpace(photoJson) && photoJson != "{}" && photoJson.TrimStart().StartsWith("{") && saveSys.PhotoDataManager != null)
            {
                var phData = SaveDataBase.Deserialize<SavePhotoData>(SaveDataType.PhotoData, photoJson);
                if (phData != null)
                    saveSys.PhotoDataManager.SetLoadedData(phData);
            }
            if (!string.IsNullOrWhiteSpace(playerJson) && playerJson != "{}" && playerJson.TrimStart().StartsWith("{") && saveSys.PlayerDataManager != null)
            {
                var plData = SaveDataBase.Deserialize<SavePlayerData>(SaveDataType.PlayerData, playerJson);
                if (plData != null)
                    saveSys.PlayerDataManager.SetLoadedData(plData);
            }

            if (loadedGame)
            {
                // Re-initialize game runtime managers from the loaded save so CostumeManager,
                // Dialogue/Scenario, TutorialManager, DayManager, and MissionCanvas never stay uninitialized!
                try { AccessTools.Method(AccessTools.TypeByName("SOSingletonFacade"), "Init")?.Invoke(null, null); } catch { }
                try { if (SingletonNoMono<DayManager>.hasInstance) SingletonNoMono<DayManager>.Instance.ReloadSaveData(); } catch { }
                try { if (SingletonNoMono<TutorialManager>.hasInstance) SingletonNoMono<TutorialManager>.Instance.RefreshTutorialHandler(); } catch { }
                try { if (Singleton<MissionManager>.hasInstance) Singleton<MissionManager>.Instance.RefreshMissionsByZone(ZoneType.Bluehole, isSkipRefresh: false); } catch { }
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
        // Per-player personal economy rule:
        // - Positive income (Sushi Bar shift revenue, mission rewards, selling shared farm/fish) is SHARED to all players!
        // - Negative spending (upgrading YOUR own iDiver suit/tank, crafting YOUR own gun, buying charms) stays PERSONAL!
        if (delta < 0) return;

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

    private static void Postfix() =>
        HubAndSaveSyncController.Instance?.ScheduleHostWorldCheckpoint();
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

[HarmonyPatch(typeof(Farm.FarmCore), nameof(Farm.FarmCore.BuyShopItem))]
internal static class FarmBuyShopSyncPatch
{
    private static void Postfix() =>
        HubAndSaveSyncController.Instance?.ScheduleHostWorldCheckpoint();
}

[HarmonyPatch(typeof(Farm.FarmCore), nameof(Farm.FarmCore.SellItemInStorage))]
internal static class FarmSellStorageSyncPatch
{
    private static void Postfix() =>
        HubAndSaveSyncController.Instance?.ScheduleHostWorldCheckpoint();
}
