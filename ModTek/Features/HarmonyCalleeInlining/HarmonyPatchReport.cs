using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using ModTek.Misc;

namespace ModTek.Features.HarmonyCalleeInlining;

// Writes what went through Harmony up to the end of mod loading, so the patches HarmonyDisableCalleeInlining revives can be
// listed and their behaviour verified. Fed by PatchFunctions_UpdateWrapper_Patch.Prefix; written at FinishedLoadingMods.
//   HarmonyPatchEvents.tsv     every UpdateWrapper call: seq, method, patch counts at that build, owners
//   HarmonyPatchedMethods.tsv  every patched method: first build seq, builds, owners, each patch (kind, owner, method)
//   HarmonyPatchedCallers.tsv  every patched method whose original IL calls another patched method, with both first-build seqs.
//                              lost_without_option=yes when the caller was built before the callee's first patch: on CoreCLR the
//                              callee's patches did not run from that caller unless the callee was already marked not inlinable.
// Limits: patches applied after FinishedLoading are not included; a call through a virtual method is matched only when the
// patched method is the one named in the IL; methods patched before the hook was installed have first_seq 0.
internal static class HarmonyPatchReport
{
    private class Event
    {
        internal int Seq;
        internal MethodBase Method;
        internal string Counts;
        internal string Owners;
    }

    private static readonly List<Event> Events = new();
    private static readonly Dictionary<MethodBase, int> FirstSeq = new();
    private static readonly Dictionary<MethodBase, int> Builds = new();
    private static readonly Dictionary<MethodBase, List<MethodBase>> Calls = new();

    internal static void RecordBuild(MethodBase original, PatchInfo patchInfo)
    {
        if (!ModTek.Config.HarmonyPatchReport)
        {
            return;
        }
        var seq = Events.Count + 1;
        var owners = patchInfo == null ? "" : string.Join(",", AllPatches(patchInfo).Select(p => p.owner).Distinct());
        var counts = patchInfo == null
            ? ""
            : $"{patchInfo.prefixes.Length}\t{patchInfo.postfixes.Length}\t{patchInfo.transpilers.Length}\t{patchInfo.finalizers.Length}\t{patchInfo.ilmanipulators.Length}";
        Events.Add(new Event { Seq = seq, Method = original, Counts = counts, Owners = owners });
        if (!FirstSeq.ContainsKey(original))
        {
            FirstSeq[original] = seq;
        }
        Builds[original] = Builds.TryGetValue(original, out var n) ? n + 1 : 1;
    }

    internal static void RecordCalls(MethodBase original, List<MethodBase> callees)
    {
        if (ModTek.Config.HarmonyPatchReport)
        {
            Calls[original] = callees;
        }
    }

    internal static void Write()
    {
        if (!ModTek.Config.HarmonyPatchReport)
        {
            return;
        }
        try
        {
            var patched = Harmony.GetAllPatchedMethods().ToList();
            foreach (var m in patched)
            {
                if (!FirstSeq.ContainsKey(m))
                {
                    FirstSeq[m] = 0; // patched before the hook was installed
                }
                if (!Calls.ContainsKey(m))
                {
                    Calls[m] = ReadCallees(m);
                }
            }

            var dir = FilePaths.TempModTekDirectory;
            var events = new StringBuilder("seq\tmethod\tprefixes\tpostfixes\ttranspilers\tfinalizers\tilmanipulators\towners\n");
            foreach (var e in Events)
            {
                events.Append($"{e.Seq}\t{Describe(e.Method)}\t{e.Counts}\t{e.Owners}\n");
            }
            File.WriteAllText(Path.Combine(dir, "HarmonyPatchEvents.tsv"), events.ToString());

            var methods = new StringBuilder("method\tfirst_seq\tbuilds\towner_count\towners\tpatches\n");
            var patchedSet = new HashSet<MethodBase>(patched);
            foreach (var m in patched.OrderBy(m => FirstSeq[m]))
            {
                var info = Harmony.GetPatchInfo(m);
                var owners = ((IEnumerable<string>)info?.Owners ?? Array.Empty<string>()).ToList();
                methods.Append($"{Describe(m)}\t{FirstSeq[m]}\t{(Builds.TryGetValue(m, out var b) ? b : 0)}\t{owners.Count}\t{string.Join(",", owners)}\t{DescribePatches(info)}\n");
            }
            File.WriteAllText(Path.Combine(dir, "HarmonyPatchedMethods.tsv"), methods.ToString());

            var pairs = new StringBuilder("caller\tcallee\tcaller_first_seq\tcallee_first_seq\tlost_without_option\tcaller_owners\tcallee_builds\tcallee_patches\n");
            int pairCount = 0, lostCount = 0;
            foreach (var caller in patched.OrderBy(m => FirstSeq[m]))
            {
                foreach (var callee in Calls[caller].Distinct())
                {
                    if (callee == caller || !patchedSet.Contains(callee))
                    {
                        continue;
                    }
                    pairCount++;
                    var lost = FirstSeq[caller] < FirstSeq[callee] ? "yes" : "no";
                    if (lost == "yes")
                    {
                        lostCount++;
                    }
                    var callerInfo = Harmony.GetPatchInfo(caller);
                    var calleeInfo = Harmony.GetPatchInfo(callee);
                    pairs.Append($"{Describe(caller)}\t{Describe(callee)}\t{FirstSeq[caller]}\t{FirstSeq[callee]}\t{lost}\t{string.Join(",", (IEnumerable<string>)callerInfo?.Owners ?? Array.Empty<string>())}\t{(Builds.TryGetValue(callee, out var cb) ? cb : 0)}\t{DescribePatches(calleeInfo)}\n");
                }
            }
            File.WriteAllText(Path.Combine(dir, "HarmonyPatchedCallers.tsv"), pairs.ToString());
            Log.Main.Info?.Log($"HarmonyPatchReport: builds={Events.Count} patched methods={patched.Count} patched caller->patched callee pairs={pairCount} lost_without_option={lostCount}; written to {dir}");
        }
        catch (Exception ex)
        {
            Log.Main.Warning?.Log("HarmonyPatchReport: could not write the report", ex);
        }
    }

    internal static List<MethodBase> ReadCallees(MethodBase method)
    {
        var list = new List<MethodBase>();
        try
        {
            foreach (var instruction in PatchProcessor.ReadMethodBody(method))
            {
                if (instruction.Value is MethodBase callee)
                {
                    list.Add(callee);
                }
            }
        }
        catch
        {
            // no IL body or unreadable
        }
        return list;
    }

    private static IEnumerable<Patch> AllPatches(PatchInfo info)
    {
        return info.prefixes.Concat(info.postfixes).Concat(info.transpilers).Concat(info.finalizers).Concat(info.ilmanipulators);
    }

    private static string DescribePatches(HarmonyLib.Patches info)
    {
        if (info == null)
        {
            return "";
        }
        var parts = new List<string>();
        void Add(string kind, IEnumerable<Patch> patches)
        {
            parts.AddRange(patches.Select(p => $"{kind}:{p.owner}:{p.PatchMethod?.DeclaringType?.FullName}::{p.PatchMethod?.Name}"));
        }
        Add("pre", info.Prefixes);
        Add("post", info.Postfixes);
        Add("trans", info.Transpilers);
        Add("final", info.Finalizers);
        Add("ilm", info.ILManipulators);
        return string.Join(" | ", parts);
    }

    private static string Describe(MethodBase m)
    {
        if (m == null)
        {
            return "";
        }
        var args = string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name));
        return $"{m.DeclaringType?.FullName}::{m.Name}({args})";
    }
}
