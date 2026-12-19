using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace CoopDivers.Plugin.Bootstrap;

public sealed class PatchModuleReport
{
    public string ModuleName { get; set; } = string.Empty;
    public bool Success { get; set; }
    public int PatchCount { get; set; }
    public string Error { get; set; } = string.Empty;
    public List<string> Targets { get; } = new();
}

public sealed class HarmonyPatchRegistry
{
    private readonly Harmony _harmony;
    private readonly ManualLogSource _log;
    private readonly List<PatchModuleReport> _reports = new();

    public IReadOnlyList<PatchModuleReport> Reports => _reports;
    public int TotalPatchedMethods { get; private set; }
    public int FailedModules { get; private set; }

    public HarmonyPatchRegistry(string harmonyId, ManualLogSource log)
    {
        _harmony = new Harmony(harmonyId);
        _log = log;
    }

    public void ApplyModule(string moduleName, params Type[] patchTypes)
    {
        var report = new PatchModuleReport { ModuleName = moduleName, Success = true };
        try
        {
            foreach (var type in patchTypes)
            {
                var processor = _harmony.CreateClassProcessor(type);
                var methods = processor.Patch();
                if (methods != null)
                {
                    foreach (var m in methods)
                    {
                        if (m == null) continue;
                        report.PatchCount++;
                        report.Targets.Add($"{m.DeclaringType?.Name}.{m.Name}");
                    }
                }
            }
            TotalPatchedMethods += report.PatchCount;
            _log.LogInfo($"[Patches:{moduleName}] Applied {report.PatchCount} patch(es).");
        }
        catch (Exception ex)
        {
            report.Success = false;
            report.Error = $"{ex.GetType().Name}: {ex.Message}";
            FailedModules++;
            _log.LogError($"[Patches:{moduleName}] FAILED: {ex}");
        }
        _reports.Add(report);
    }

    public void ApplyDynamicPatch(string moduleName, MethodBase target, HarmonyMethod? prefix = null, HarmonyMethod? postfix = null)
    {
        var report = _reports.Find(r => r.ModuleName == moduleName);
        if (report == null)
        {
            report = new PatchModuleReport { ModuleName = moduleName, Success = true };
            _reports.Add(report);
        }
        try
        {
            _harmony.Patch(target, prefix: prefix, postfix: postfix);
            report.PatchCount++;
            report.Targets.Add($"{target.DeclaringType?.Name}.{target.Name}");
            TotalPatchedMethods++;
        }
        catch (Exception ex)
        {
            report.Success = false;
            report.Error = $"{ex.GetType().Name}: {ex.Message}";
            FailedModules++;
            _log.LogError($"[Patches:{moduleName}] Dynamic patch {target.DeclaringType?.Name}.{target.Name} FAILED: {ex.Message}");
        }
    }

    public void UnpatchAll()
    {
        try { _harmony.UnpatchSelf(); } catch { }
    }
}
