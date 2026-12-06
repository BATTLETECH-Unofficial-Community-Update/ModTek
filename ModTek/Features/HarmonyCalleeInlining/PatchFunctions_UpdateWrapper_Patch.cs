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
[HarmonyPatch]
internal static class PatchFunctions_UpdateWrapper_Patch
{
    private static readonly object Sync = new();
    private static readonly HashSet<MethodBase> Scanned = new();
    private static readonly HashSet<MethodBase> Marked = new();
    private static Func<MethodBase, bool> _tryDisableInlining;
    private static bool? _prepared;
    private static int _markFailed;

    public static bool Prepare()
    {
        return _prepared ??= Setup();
    }

    private static bool Setup()
    {
        if (!ModTek.Enabled || !ModTek.Config.HarmonyDisableCalleeInlining)
        {
            return false;
        }
        if (Type.GetType("Mono.Runtime") != null)
        {
            Log.Main.Info?.Log("HarmonyDisableCalleeInlining: Mono runtime, not needed");
            return false;
        }
        var tripleType = AccessTools.TypeByName("MonoMod.Core.Platforms.PlatformTriple");
        var current = tripleType?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
        var method = tripleType?.GetMethod("TryDisableInlining", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(MethodBase) }, null);
        if (current == null || method == null || TargetMethod() == null)
        {
            Log.Main.Warning?.Log("HarmonyDisableCalleeInlining: MonoMod PlatformTriple.TryDisableInlining or HarmonyLib.PatchFunctions.UpdateWrapper not found, disabled");
            return false;
        }
        _tryDisableInlining = (Func<MethodBase, bool>)Delegate.CreateDelegate(typeof(Func<MethodBase, bool>), current, method);
        Log.Main.Info?.Log("HarmonyDisableCalleeInlining: enabled");
        return true;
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
                    if (!Marked.Add(callee))
                    {
                        continue;
                    }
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

    internal static void LogSummary()
    {
        if (_prepared != true)
        {
            return;
        }
        lock (Sync)
        {
            Log.Main.Info?.Log($"HarmonyDisableCalleeInlining: patched methods scanned={Scanned.Count} callees marked not inlinable={Marked.Count} failed={_markFailed}");
            HarmonyPatchReport.Write();
        }
    }
}
