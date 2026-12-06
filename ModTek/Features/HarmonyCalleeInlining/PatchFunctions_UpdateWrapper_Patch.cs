using System;
using System.Collections.Generic;
using System.Reflection;

namespace ModTek.Features.HarmonyCalleeInlining;

// CoreCLR (Unity 7): a Harmony patch on method B is lost when B is called from a method A whose Harmony replacement was
// compiled before B's first patch. MonoMod marks a method not-inlinable only when it detours that method, which protects
// callers compiled later but never callers compiled earlier. Measured with a callee 8 and 353 IL bytes long: the patch is lost
// unless the callee already carried the no-inlining flag when the caller's replacement compiled. BTA example: CustomUnits
// patches SGLeftNavDrawer.Init before IRTweaks patches SGNavigationWidgetLeft.Init, which it calls, so IRTweaks'
// StreamlinedMainMenu postfix never runs (BTUCU-Internal #67).
//
// Before Harmony builds a patched method's replacement (PatchFunctions.UpdateWrapper, the one place every Patch, PatchAll and
// Unpatch rebuilds a method), this marks every method the original's IL calls as not inlinable, through MonoMod's own
// PlatformTriple.TryDisableInlining. Each original is read once and each callee is marked once; nothing is rebuilt.
// Calls a transpiler adds are not in the original IL and are not marked.
// The hook also feeds HarmonyPatchReport, so it is installed when either option is on; it marks only with
// HarmonyDisableCalleeInlining on CoreCLR, so the report can be taken with the option off for comparison.
[HarmonyPatch]
internal static class PatchFunctions_UpdateWrapper_Patch
{
    private static readonly object Sync = new();
    private static readonly HashSet<MethodBase> Scanned = new();
    private static readonly HashSet<MethodBase> Marked = new();
    private static Func<MethodBase, bool> _tryDisableInlining;
    private static bool? _prepared;
    private static int _markFailed;

    // The original whose replacement is being built on this thread, for HarmonyManipulator_Manipulate_Patch.
    [ThreadStatic]
    internal static MethodBase Building;

    public static bool Prepare()
    {
        return _prepared ??= Setup();
    }

    private static bool Setup()
    {
        if (!ModTek.Enabled || !(ModTek.Config.HarmonyDisableCalleeInlining || ModTek.Config.HarmonyPatchReport))
        {
            return false;
        }
        if (TargetMethod() == null)
        {
            Log.Main.Warning?.Log("HarmonyDisableCalleeInlining/HarmonyPatchReport: HarmonyLib.PatchFunctions.UpdateWrapper not found, disabled");
            return false;
        }
        if (!ModTek.Config.HarmonyDisableCalleeInlining)
        {
            Log.Main.Info?.Log("HarmonyDisableCalleeInlining: off");
        }
        else if (Type.GetType("Mono.Runtime") != null)
        {
            Log.Main.Info?.Log("HarmonyDisableCalleeInlining: Mono runtime, not needed");
        }
        else
        {
            var tripleType = AccessTools.TypeByName("MonoMod.Core.Platforms.PlatformTriple");
            var current = tripleType?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            var method = tripleType?.GetMethod("TryDisableInlining", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(MethodBase) }, null);
            if (current == null || method == null)
            {
                Log.Main.Warning?.Log("HarmonyDisableCalleeInlining: MonoMod PlatformTriple.TryDisableInlining not found, disabled");
            }
            else
            {
                _tryDisableInlining = (Func<MethodBase, bool>)Delegate.CreateDelegate(typeof(Func<MethodBase, bool>), current, method);
                Log.Main.Info?.Log("HarmonyDisableCalleeInlining: enabled");
            }
        }
        return _tryDisableInlining != null || ModTek.Config.HarmonyPatchReport;
    }

    public static MethodBase TargetMethod()
    {
        return AccessTools.TypeByName("HarmonyLib.PatchFunctions")
            ?.GetMethod("UpdateWrapper", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
    }

    public static void Prefix(MethodBase original, PatchInfo patchInfo)
    {
        if (original == null)
        {
            return;
        }
        Building = original;
        lock (Sync)
        {
            HarmonyPatchReport.RecordBuild(original, patchInfo);
            if (!Scanned.Add(original))
            {
                return;
            }
            IEnumerable<KeyValuePair<System.Reflection.Emit.OpCode, object>> body;
            try
            {
                body = PatchProcessor.ReadMethodBody(original);
            }
            catch
            {
                return; // no IL body (extern, abstract) or unreadable: it calls nothing to mark
            }
            if (body == null)
            {
                return;
            }
            var callees = new List<MethodBase>();
            try
            {
                foreach (var instruction in body)
                {
                    if (instruction.Value is not MethodBase callee)
                    {
                        continue;
                    }
                    callees.Add(callee);
                    if (_tryDisableInlining == null || !Marked.Add(callee))
                    {
                        continue;
                    }
                    HarmonyPatchReport.RecordMark(callee);
                    try
                    {
                        if (!_tryDisableInlining(callee))
                        {
                            _markFailed++;
                        }
                    }
                    catch
                    {
                        _markFailed++;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Main.Warning?.Log($"HarmonyDisableCalleeInlining: could not read the IL of {original.FullDescription()}", ex);
            }
            HarmonyPatchReport.RecordCalls(original, callees);
        }
    }

    public static void Finalizer()
    {
        Building = null;
    }

    internal static void LogSummary()
    {
        if (_prepared != true)
        {
            return;
        }
        lock (Sync)
        {
            if (_tryDisableInlining != null)
            {
                Log.Main.Info?.Log($"HarmonyDisableCalleeInlining: patched methods scanned={Scanned.Count} callees marked not inlinable={Marked.Count} failed={_markFailed}");
            }
        }
        WriteReport();
        HarmonyPatchHitCounter.StartFlushing();
    }

    // Under the same lock as Prefix, so a later Harmony build cannot change the report while it is written.
    internal static void WriteReport()
    {
        if (_prepared != true)
        {
            return;
        }
        lock (Sync)
        {
            HarmonyPatchReport.Write();
        }
    }
}
