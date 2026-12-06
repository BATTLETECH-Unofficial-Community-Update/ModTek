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
//   HarmonyPatchedCallers.tsv  every patched method whose original IL calls another patched method. lost_without_option=yes
//                              when the caller's last build came before the callee's first patch: on CoreCLR that replacement
//                              may have inlined the callee's original. at_risk=yes when, in addition, the callee was not marked
//                              not inlinable by then (HarmonyDisableCalleeInlining off, or marked later).
//   HarmonyPatchVerification.tsv  see HarmonyPatchVerification.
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
    private static readonly Dictionary<MethodBase, int> LastSeq = new();
    private static readonly Dictionary<MethodBase, int> MarkSeq = new();
    private static readonly Dictionary<MethodBase, int> Builds = new();
    private static bool _logged;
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
        LastSeq[original] = seq;
        Builds[original] = Builds.TryGetValue(original, out var n) ? n + 1 : 1;
    }

    // The callee was marked not inlinable during the build with the current seq, before that build's replacement compiled.
    internal static void RecordMark(MethodBase callee)
    {
        if (ModTek.Config.HarmonyPatchReport && !MarkSeq.ContainsKey(callee))
        {
            MarkSeq[callee] = Events.Count;
        }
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
                    LastSeq[m] = 0;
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

            // A caller's live replacement is its last build. If the callee's first patch came after it, that replacement may have
            // inlined the callee's original (lost_without_option), unless the callee was marked not inlinable no later than that
            // build (at_risk=no). A caller patched before the hook has no build seq: unknown.
            var pairs = new StringBuilder("caller\tcallee\tcaller_first_seq\tcaller_last_seq\tcallee_first_seq\tcallee_mark_seq\tlost_without_option\tat_risk\tcaller_owners\tcallee_builds\tcallee_patches\n");
            var risk = new Dictionary<MethodBase, (string risk, string via)>();
            int pairCount = 0, lostCount = 0, riskCount = 0;
            foreach (var caller in patched.OrderBy(m => FirstSeq[m]))
            {
                foreach (var callee in Calls[caller].Distinct())
                {
                    if (callee == caller || !patchedSet.Contains(callee))
                    {
                        continue;
                    }
                    pairCount++;
                    var markSeq = MarkSeq.TryGetValue(callee, out var ms) ? ms : -1;
                    string lost, atRisk;
                    if (LastSeq[caller] == 0)
                    {
                        lost = atRisk = "unknown";
                    }
                    else
                    {
                        lost = LastSeq[caller] < FirstSeq[callee] ? "yes" : "no";
                        atRisk = lost == "yes" && (markSeq < 0 || markSeq > LastSeq[caller]) ? "yes" : "no";
                    }
                    if (lost == "yes")
                    {
                        lostCount++;
                    }
                    if (atRisk == "yes")
                    {
                        riskCount++;
                    }
                    var rank = new Dictionary<string, int> { ["yes"] = 2, ["unknown"] = 1, ["no"] = 0 };
                    if (!risk.TryGetValue(callee, out var prev) || rank[atRisk] > rank[prev.risk])
                    {
                        risk[callee] = (atRisk, atRisk == "no" ? "" : Describe(caller));
                    }
                    var callerInfo = Harmony.GetPatchInfo(caller);
                    var calleeInfo = Harmony.GetPatchInfo(callee);
                    pairs.Append($"{Describe(caller)}\t{Describe(callee)}\t{FirstSeq[caller]}\t{LastSeq[caller]}\t{FirstSeq[callee]}\t{(markSeq < 0 ? "" : markSeq.ToString())}\t{lost}\t{atRisk}\t{string.Join(",", (IEnumerable<string>)callerInfo?.Owners ?? Array.Empty<string>())}\t{(Builds.TryGetValue(callee, out var cb) ? cb : 0)}\t{DescribePatches(calleeInfo)}\n");
                }
            }
            File.WriteAllText(Path.Combine(dir, "HarmonyPatchedCallers.tsv"), pairs.ToString());
            foreach (var m in patched.Where(m => !risk.ContainsKey(m)))
            {
                risk[m] = ("no", "");
            }

            var verification = HarmonyPatchVerification.Write(dir, patched, risk, m => FirstSeq.TryGetValue(m, out var f) ? f.ToString() : "", m => LastSeq.TryGetValue(m, out var l) ? l.ToString() : "", Describe);
            var line = $"HarmonyPatchReport: builds={Events.Count} patched methods={patched.Count} patched caller->patched callee pairs={pairCount} lost_without_option={lostCount} at_risk={riskCount}; verification {verification}; written to {dir}";
            if (!_logged)
            {
                _logged = true;
                Log.Main.Info?.Log(line);
            }
            else
            {
                Log.Main.Debug?.Log(line);
            }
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
