using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using UnityEngine;

namespace ModTek.Features.HarmonyCalleeInlining;

// Counts how often each patched method's Harmony replacement runs (HarmonyPatchHitCounts). The replacement holds every patch
// on the method, so a count above 0 proves its patches ran; a patch lost behind a caller compiled before it runs only from
// other call paths, and one never reached stays at 0. A postfix on HarmonyManipulator.Manipulate, which writes each
// replacement's IL, puts a call to Hit(id) at its start before it compiles. That is not a Harmony patch: mods do not see it in
// GetPatchInfo, and it is not in the report's patch lists. Counts go into HarmonyPatchVerification.tsv.
public static class HarmonyPatchHitCounter
{
    private const int Capacity = 1 << 16;
    private static readonly long[] Hits = new long[Capacity];
    private static readonly Dictionary<MethodBase, int> Ids = new();
    private static readonly object Sync = new();
    private static Timer _timer;

    internal static bool Enabled => ModTek.Enabled && ModTek.Config.HarmonyPatchReport && ModTek.Config.HarmonyPatchHitCounts;

    // Called from every instrumented replacement: keep it a single increment.
    public static void Hit(int id)
    {
        Interlocked.Increment(ref Hits[id]);
    }

    internal static int IdFor(MethodBase original)
    {
        lock (Sync)
        {
            if (Ids.TryGetValue(original, out var id))
            {
                return id;
            }
            if (Ids.Count >= Capacity)
            {
                return -1;
            }
            id = Ids.Count;
            Ids[original] = id;
            return id;
        }
    }

    // null: not instrumented (patched before the hook was installed, or past capacity).
    internal static long? HitsFor(MethodBase original)
    {
        lock (Sync)
        {
            return Ids.TryGetValue(original, out var id) ? Interlocked.Read(ref Hits[id]) : null;
        }
    }

    internal static void StartFlushing()
    {
        if (!Enabled || _timer != null)
        {
            return;
        }
        _timer = new Timer(_ => PatchFunctions_UpdateWrapper_Patch.WriteReport(), null, 60_000, 60_000);
        Application.quitting += PatchFunctions_UpdateWrapper_Patch.WriteReport;
    }
}

[HarmonyPatch]
internal static class HarmonyManipulator_Manipulate_Patch
{
    private static readonly MethodInfo HitMethod = AccessTools.Method(typeof(HarmonyPatchHitCounter), nameof(HarmonyPatchHitCounter.Hit));
    private static bool _warned;

    public static bool Prepare()
    {
        return HarmonyPatchHitCounter.Enabled && TargetMethod() != null;
    }

    public static MethodBase TargetMethod()
    {
        return AccessTools.Method("HarmonyLib.Public.Patching.HarmonyManipulator:Manipulate", new[] { typeof(MethodBase), typeof(PatchInfo), typeof(ILContext) });
    }

    public static void Postfix(MethodBase __0, ILContext __2)
    {
        // Only the replacements PatchFunctions.UpdateWrapper builds; Manipulate also writes reverse patches.
        if (__0 == null || __0 != PatchFunctions_UpdateWrapper_Patch.Building)
        {
            return;
        }
        var id = HarmonyPatchHitCounter.IdFor(__0);
        if (id < 0)
        {
            return;
        }
        try
        {
            var cursor = new ILCursor(__2);
            cursor.Emit(OpCodes.Ldc_I4, id);
            cursor.Emit(OpCodes.Call, HitMethod);
        }
        catch (Exception ex)
        {
            if (!_warned)
            {
                _warned = true;
                Log.Main.Warning?.Log($"HarmonyPatchHitCounts: could not instrument {__0.FullDescription()}", ex);
            }
        }
    }
}
