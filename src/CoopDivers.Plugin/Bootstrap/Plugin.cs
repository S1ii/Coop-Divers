using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.Mono;
using CoopDivers.Plugin.Sync;
using UnityEngine;

namespace CoopDivers.Plugin.Bootstrap;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public sealed class Plugin : BaseUnityPlugin
{
    public const string PluginGuid = "dev.coopdivers.v2";
    public const string PluginName = "Coop Divers v2 (Unity 6 Mono)";
    public const string PluginVersion = "2.0.0";

    private ConfigEntry<string> _playerNameConfig = null!;
    private HarmonyPatchRegistry _patchRegistry = null!;

    private void Awake()
    {
        SilentBackgroundMode.DetectAndInitialize();
        Application.runInBackground = true;

        _playerNameConfig = Config.Bind("General", "PlayerName", string.Empty,
            "Display name in co-op lobby (blank uses Steam persona name)");

        _patchRegistry = new HarmonyPatchRegistry(PluginGuid, Logger);
        _patchRegistry.ApplyModule("Time",
            typeof(TimeManagerStopPatch),
            typeof(TimeManagerSetScalePatch));
        _patchRegistry.ApplyModule("Scene",
            typeof(SceneContextUnloadablePatch),
            typeof(SceneContextBuildMapPatch),
            typeof(SceneLoaderChangeScenePatch),
            typeof(SceneLoaderGoToLevelPatch),
            typeof(LobbyDiveStartGuardPatch),
            typeof(InGameGoToLobbySyncPatch),
            typeof(SceneLoaderGoToBossPatch),
            typeof(ScenarioCutsceneSceneMovePatch),
            typeof(MoveSceneElementClickGatePatch),
            typeof(SaveLoadPopupCellMouseLoadPatch),
            typeof(SaveLoadPopupOkButtonMousePatch));
        _patchRegistry.ApplyModule("Diver",
            typeof(GunWeaponFireSyncPatch),
            typeof(HarpoonHookSyncPatch),
            typeof(HarpoonChangeStateSyncPatch),
            typeof(HarpoonFinishRecallSyncPatch),
            typeof(HarpoonResetSyncPatch),
            typeof(PlayerCoopDownedInterceptPatch),
            typeof(MeleeWeaponSwingSyncPatch),
            typeof(SubHelperUseSyncPatch),
            typeof(LiftDroneAppearSyncPatch));
        _patchRegistry.ApplyModule("World",
            typeof(PickupInteractSyncPatch),
            typeof(EscapePodSyncPatch),
            typeof(EscapeMirrorSyncPatch),
            typeof(PuzzleSaveSyncPatch),
            typeof(BreakableLootDieSyncPatch),
            typeof(MiningSuccessSyncPatch));
        _patchRegistry.ApplyModule("Fish",
            typeof(FishAllocatorSeedPatch),
            typeof(FishAllocatorSpawnRegisterPatch),
            typeof(FishDamageSyncPatch),
            typeof(FishSetDeadForceSyncPatch),
            typeof(FishCapturedSyncPatch),
            typeof(FishDisappearSyncPatch),
            typeof(AutoActivatorMultiplayerRangePatch));
        _patchRegistry.ApplyModule("Boss.Classic",
            typeof(ClassicBossDamagePatch),
            typeof(ClassicBossDiePatch),
            typeof(ClassicBossHpGuardPatch));
        _patchRegistry.ApplyModule("SushiBar",
            typeof(SushiBarOpenedSyncPatch),
            typeof(SushiBarLastSpurtSyncPatch),
            typeof(SushiBarFinishSyncPatch),
            typeof(SushiOrderQueueAddPatch),
            typeof(SushiOrderQueueRemovePatch),
            typeof(SushiCustomerServedPatch),
            typeof(SushiCustomerServedDrinkPatch),
            typeof(SushiTableCleanPatch),
            typeof(SushiTableTrashSyncPatch),
            typeof(SushiCustomerOrderSyncPatch),
            typeof(SushiCustomerSpawnGuardPatch),
            typeof(SushiWasabiRefillSyncPatch),
            typeof(SushiMenuAddSyncPatch),
            typeof(SushiMenuRemoveSyncPatch),
            typeof(SushiNextPhaseSyncPatch));
        _patchRegistry.ApplyModule("SaveAndEconomy",
            typeof(ClientSaveGameGuardPatch),
            typeof(ClientSaveAllGuardPatch),
            typeof(IngredientsAddSyncPatch),
            typeof(IngredientsDecreaseSyncPatch),
            typeof(EconomyAddGoodsSyncPatch),
            typeof(LootBoxAddSyncPatch),
            typeof(LobbyPostRoutineMergePatch),
            typeof(FarmBuyShopSyncPatch),
            typeof(FarmSellStorageSyncPatch));
        _patchRegistry.ApplyModule("Story",
            typeof(DayManagerProceedPatch),
            typeof(DialogueContinueSyncPatch),
            typeof(DialogueSkipSyncPatch),
            typeof(ScenarioStartSyncPatch),
            typeof(MissionAcceptSyncPatch),
            typeof(TutorialProceedSyncPatch),
            typeof(ChoiceDialogueWrapPatch),
            typeof(TimelinePlaySyncPatch),
            typeof(TimelinePlayControllerSyncPatch),
            typeof(TimelineSkipSyncPatch),
            typeof(StealthGameOverSyncPatch),
            typeof(StealthRestartSyncPatch));
        _patchRegistry.ApplyModule("Progression",
            typeof(MissionUpdateProgressSyncPatch),
            typeof(MissionSetConditionSyncPatch),
            typeof(UnlockMissionTaskSyncPatch),
            typeof(UnlockSnsGradeSyncPatch),
            typeof(CookstaLikesSyncPatch),
            typeof(WeatherChangeSyncPatch),
            typeof(GlobalSignalSendSyncPatch),
            typeof(GlobalSignalRemoveSyncPatch));
        _patchRegistry.ApplyModule("Minigames",
            typeof(BalatroStartSyncPatch),
            typeof(VipCookingFinishSyncPatch),
            typeof(SushiDrinkQteStartPatch),
            typeof(SushiDrinkQteEndPatch));

        var hostObj = new GameObject("CoopDivers_Runtime");
        hostObj.hideFlags = HideFlags.HideAndDontSave;
        DontDestroyOnLoad(hostObj);
        var runtime = hostObj.AddComponent<CoopRuntimeBehaviour>();
        runtime.Initialize(Logger, _patchRegistry, _playerNameConfig.Value);

        Logger.LogInfo($"{PluginName} v{PluginVersion} loaded! Unity {Application.unityVersion} | Patches bound: {_patchRegistry.TotalPatchedMethods} (failed modules: {_patchRegistry.FailedModules})");
    }

    private void OnDestroy()
    {
        _patchRegistry?.UnpatchAll();
    }
}
