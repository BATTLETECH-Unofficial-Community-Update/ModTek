using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using HarmonyLib.Public.Patching;
using ModTek.Common;
using MonoMod.Core.Platforms;

namespace ModTek.Features.CoreClrInlining;

// Tracks Harmony wrapper builds during mod loading on CoreCLR so imperative/dynamic patches
// where a caller was patched before its callee can be surgically rebuilt after FinishedLoadingMods.
// Declarative [HarmonyPatch] targets are pre-marked earlier by CoreClrInliningPrescanner in the preloader.
internal static class CoreClrInliningFix
{
    private static readonly Dictionary<MethodBase, int> s_firstPatchSeq = new();
    private static readonly Dictionary<MethodBase, int> s_lastBuildSeq = new();
    private static readonly Dictionary<MethodBase, MethodBase[]> s_calleesOf = new();

    private static Harmony s_trackerHarmony;
    private static int s_seq;

    internal static void Install()
    {
        if (Environment.Version.Major < 5 || !ModTek.Config.HarmonyCoreClrInliningFix || s_trackerHarmony != null)
        {
            return;
        }

        s_trackerHarmony = new Harmony("io.github.mpstark.ModTek.CoreClrCompat");
        s_trackerHarmony.PatchAll(typeof(UpdateWrapperPatch));
    }

    internal static void RebuildAffectedCallers()
    {
        if (s_trackerHarmony == null)
        {
            return;
        }

        // Unhook first so rebuilds don't re-enter the tracker and no permanent hook remains after mod load.
        s_trackerHarmony.UnpatchSelf();
        s_trackerHarmony = null;

        var sw = Stopwatch.StartNew();
        var callersToRebuild = new List<MethodBase>();
        var calleesToDisable = new HashSet<MethodBase>();
        var skippedPreMarkedPairs = 0;

        foreach (var entry in s_calleesOf)
        {
            var caller = entry.Key;
            var callees = entry.Value;
            if (callees.Length == 0 || !s_lastBuildSeq.TryGetValue(caller, out var callerLastSeq))
            {
                continue;
            }

            var needsRebuild = false;
            foreach (var callee in callees)
            {
                if (!s_firstPatchSeq.TryGetValue(callee, out var calleeFirstSeq) || callerLastSeq >= calleeFirstSeq)
                {
                    continue;
                }

                if (CoreClrInliningState.PreMarkedMethods.ContainsKey(callee))
                {
                    skippedPreMarkedPairs++;
                    continue;
                }

                calleesToDisable.Add(callee);
                needsRebuild = true;
            }

            if (needsRebuild)
            {
                callersToRebuild.Add(caller);
            }
        }

        var checkedCallers = s_calleesOf.Count;
        s_firstPatchSeq.Clear();
        s_lastBuildSeq.Clear();
        s_calleesOf.Clear();

        var newlyDisabled = 0;
        foreach (var callee in calleesToDisable)
        {
            if (TryDisableInlining(callee))
            {
                newlyDisabled++;
            }
        }

        var rebuilt = 0;
        var failed = 0;
        if (callersToRebuild.Count > 0)
        {
            var rebuildHarmony = new Harmony("io.github.mpstark.ModTek.CoreClrCallerRebuild");
            foreach (var caller in callersToRebuild)
            {
                try
                {
                    rebuildHarmony.Patch(caller);
                    rebuilt++;
                }
                catch (Exception e)
                {
                    failed++;
                    Log.Main.Warning?.Log($"CoreClrInliningFix: Failed to rebuild caller {caller.DeclaringType?.FullName}.{caller.Name}.", e);
                }
            }
        }

        CoreClrInliningState.PreMarkedMethods.Clear();
        sw.Stop();
        Log.Main.Info?.Log(
            $"CoreClrInliningFix: Checked {checkedCallers} patched caller(s), rebuilt {rebuilt} affected caller(s)" +
            (failed > 0 ? $" ({failed} failed)" : string.Empty) +
            $", marked {newlyDisabled} un-prescanned callee(s), skipped {skippedPreMarkedPairs} pre-marked pair(s) ({sw.ElapsedMilliseconds} ms)."
        );
    }

    private static bool TryDisableInlining(MethodBase method)
    {
        if (method == null
            || method.IsAbstract
            || method.IsGenericMethodDefinition
            || method.DeclaringType?.IsGenericTypeDefinition == true
            || !CoreClrInliningState.PreMarkedMethods.TryAdd(method, 0))
        {
            return false;
        }

        try
        {
            return PlatformTriple.Current.TryDisableInlining(method);
        }
        catch (Exception e)
        {
            Log.Main.Warning?.Log($"CoreClrInliningFix: TryDisableInlining failed for {method.DeclaringType?.FullName}.{method.Name}.", e);
            return false;
        }
    }

    private static class UpdateWrapperPatch
    {
        [HarmonyPatch(typeof(PatchFunctions), nameof(PatchFunctions.UpdateWrapper))]
        [HarmonyPostfix]
        private static void Postfix(MethodBase original)
        {
            if (original == null)
            {
                return;
            }

            var seq = ++s_seq;
            if (!s_firstPatchSeq.ContainsKey(original))
            {
                s_firstPatchSeq[original] = seq;
            }
            s_lastBuildSeq[original] = seq;

            if (!s_calleesOf.ContainsKey(original))
            {
                s_calleesOf[original] = ScanDirectCallees(original);
            }
        }
    }

    private static MethodBase[] ScanDirectCallees(MethodBase original)
    {
        try
        {
            // Only Harmony's standard managed patcher copies the original IL verbatim. Keep its
            // reader for custom patchers, dynamic methods and generic resolution contexts.
            if (!original.IsGenericMethod
                && original.DeclaringType?.IsGenericType == false
                && !original.Module.Assembly.IsDynamic
                && original.GetMethodPatcher()?.GetType() == typeof(ManagedMethodPatcher)
                && DirectCallReader.TryRead(original, out var directCalls))
            {
                return directCalls;
            }

            var instructions = PatchProcessor.ReadMethodBody(original);
            if (instructions == null)
            {
                return Array.Empty<MethodBase>();
            }

            HashSet<MethodBase> callees = null;
            foreach (var kv in instructions)
            {
                if ((kv.Key == OpCodes.Call || kv.Key == OpCodes.Callvirt || kv.Key == OpCodes.Newobj)
                    && kv.Value is MethodBase callee
                    && callee != original)
                {
                    callees ??= new HashSet<MethodBase>();
                    callees.Add(callee);
                }
            }

            if (callees == null)
            {
                return Array.Empty<MethodBase>();
            }

            var result = new MethodBase[callees.Count];
            callees.CopyTo(result);
            return result;
        }
        catch
        {
            return Array.Empty<MethodBase>();
        }
    }

    // Walks raw CIL bytes directly to extract call/callvirt/newobj targets without allocating a DynamicMethodDefinition
    // and full instruction graph per patched method (~15 ms / 5 MB vs ~490 ms / 200 MB across BTA's ~2,200 targets).
    private static class DirectCallReader
    {
        private const sbyte InvalidOpcode = -1;
        private const sbyte SwitchOpcode = -2;
        private static readonly sbyte[] s_oneByteOperandSizes = new sbyte[256];
        private static readonly sbyte[] s_twoByteOperandSizes = new sbyte[256];

        static DirectCallReader()
        {
            for (var i = 0; i < 256; i++)
            {
                s_oneByteOperandSizes[i] = InvalidOpcode;
                s_twoByteOperandSizes[i] = InvalidOpcode;
            }

            foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (field.FieldType != typeof(OpCode))
                {
                    continue;
                }

                var op = (OpCode)field.GetValue(null);
                if (op.OpCodeType == OpCodeType.Nternal)
                {
                    continue;
                }

                var size = GetOperandSize(op.OperandType);
                var val = (ushort)op.Value;
                if (op.Size == 1)
                {
                    s_oneByteOperandSizes[val & 0xFF] = size;
                }
                else if (op.Size == 2 && (val >> 8) == 0xFE)
                {
                    s_twoByteOperandSizes[val & 0xFF] = size;
                }
            }
        }

        private static sbyte GetOperandSize(OperandType operandType)
        {
            return operandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI
                    or OperandType.InlineMethod or OperandType.InlineSig or OperandType.InlineString
                    or OperandType.InlineTok or OperandType.InlineType or OperandType.ShortInlineR => 4,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => SwitchOpcode,
                _ => InvalidOpcode
            };
        }

        internal static bool TryRead(MethodBase original, out MethodBase[] callees)
        {
            callees = null;
            byte[] il;
            try
            {
                il = original.GetMethodBody()?.GetILAsByteArray();
            }
            catch
            {
                return false;
            }

            if (il == null)
            {
                return false;
            }

            if (il.Length == 0)
            {
                callees = Array.Empty<MethodBase>();
                return true;
            }

            var module = original.Module;
            HashSet<MethodBase> found = null;
            var pos = 0;
            while (pos < il.Length)
            {
                var b = il[pos++];
                sbyte operandSize;
                var isDirectCall = false;
                if (b == 0xFE)
                {
                    if (pos >= il.Length)
                    {
                        return false;
                    }
                    operandSize = s_twoByteOperandSizes[il[pos++]];
                }
                else
                {
                    operandSize = s_oneByteOperandSizes[b];
                    isDirectCall = b is 0x28 or 0x6F or 0x73; // call, callvirt, newobj
                }

                if (operandSize == InvalidOpcode)
                {
                    return false;
                }

                if (operandSize == SwitchOpcode)
                {
                    if (pos + 4 > il.Length)
                    {
                        return false;
                    }
                    var count = ReadInt32(il, pos);
                    pos += 4;
                    if (count < 0 || (long)pos + (long)count * 4 > il.Length)
                    {
                        return false;
                    }
                    pos += count * 4;
                    continue;
                }

                if (pos + operandSize > il.Length)
                {
                    return false;
                }

                if (isDirectCall)
                {
                    var token = ReadInt32(il, pos);
                    MethodBase target;
                    try
                    {
                        target = module.ResolveMethod(token);
                    }
                    catch
                    {
                        return false;
                    }

                    if (target != null && target != original)
                    {
                        found ??= new HashSet<MethodBase>();
                        found.Add(target);
                    }
                }

                pos += operandSize;
            }

            if (found == null)
            {
                callees = Array.Empty<MethodBase>();
                return true;
            }

            callees = new MethodBase[found.Count];
            found.CopyTo(callees);
            return true;
        }

        private static int ReadInt32(byte[] il, int offset)
        {
            return il[offset]
                | (il[offset + 1] << 8)
                | (il[offset + 2] << 16)
                | (il[offset + 3] << 24);
        }
    }
}
