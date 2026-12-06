using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using ModTek.Features.Manifest.Mods;

namespace ModTek.Features.HarmonyCalleeInlining;

// HarmonyPatchVerification.tsv: one row per patch method and target. It joins what mods declare (types carrying
// [HarmonyPatch], read from their assemblies) with what Harmony applied (GetPatchInfo) and how each patch class went when
// PatchAll processed it (PatchClassProcessor.Patch), then adds HarmonyPatchReport's at_risk for the target and, with
// HarmonyPatchHitCounts, how often the target's replacement ran.
//   status applied       the patch is on the target
//          failed        the patch class threw while patching (detail: the error)
//          not-applied   the class was processed but this patch is on no target (Prepare returned false, or no target)
//          not-processed PatchAll never reached the class (the mod patches by hand, or an earlier class threw)
// A patch a mod applies by hand without [HarmonyPatch] has declared=no.
internal static class HarmonyPatchVerification
{
    private class ClassOutcome
    {
        internal int Applied = -1;
        internal string Failure;
        internal MethodBase FailedTarget;
    }

    private static readonly Dictionary<Type, ClassOutcome> Outcomes = new();
    private static List<Type> _declared;

    private static readonly string[] Kinds = { "Prefix", "Postfix", "Transpiler", "Finalizer", "ILManipulator" };

    internal static void RecordApplied(Type type, int count)
    {
        lock (Outcomes)
        {
            Get(type).Applied = count;
        }
    }

    internal static void RecordFailure(Type type, MethodBase target, Exception ex)
    {
        lock (Outcomes)
        {
            var o = Get(type);
            o.Failure ??= FirstLine(ex);
            o.FailedTarget ??= target;
        }
    }

    private static ClassOutcome Get(Type type)
    {
        if (!Outcomes.TryGetValue(type, out var o))
        {
            Outcomes[type] = o = new ClassOutcome();
        }
        return o;
    }

    internal static string Write(string dir, List<MethodBase> patched, Dictionary<MethodBase, (string risk, string via)> risk, Func<MethodBase, string> firstSeq, Func<MethodBase, string> lastSeq, Func<MethodBase, string> describe)
    {
        var hitsOn = HarmonyPatchHitCounter.Enabled;
        var modByAssembly = new Dictionary<Assembly, string>();
        foreach (var mod in ModDefsDatabase.ModsInLoadOrder())
        {
            if (mod.Assembly != null)
            {
                modByAssembly[mod.Assembly] = mod.Name;
            }
        }

        // applied: patch method -> (kind, owner, target)
        var applied = new Dictionary<string, List<(string kind, string owner, MethodBase target, MethodInfo method)>>();
        foreach (var target in patched)
        {
            var info = Harmony.GetPatchInfo(target);
            if (info == null)
            {
                continue;
            }
            void Add(string kind, IEnumerable<Patch> patches)
            {
                foreach (var p in patches)
                {
                    var key = Key(p.PatchMethod);
                    if (!applied.TryGetValue(key, out var list))
                    {
                        applied[key] = list = new List<(string, string, MethodBase, MethodInfo)>();
                    }
                    list.Add((kind, p.owner, target, p.PatchMethod));
                }
            }
            Add("Prefix", info.Prefixes);
            Add("Postfix", info.Postfixes);
            Add("Transpiler", info.Transpilers);
            Add("Finalizer", info.Finalizers);
            Add("ILManipulator", info.ILManipulators);
        }

        Dictionary<Type, ClassOutcome> outcomes;
        lock (Outcomes)
        {
            outcomes = new Dictionary<Type, ClassOutcome>(Outcomes);
        }
        _declared ??= DeclaredPatchClasses(modByAssembly.Keys
            .Concat(applied.Values.SelectMany(l => l).Select(a => a.method?.DeclaringType?.Assembly))
            .Concat(outcomes.Keys.Select(t => t.Assembly))
            .Where(a => a != null && a != typeof(HarmonyPatchVerification).Assembly)
            .Distinct());

        string Mod(Type t) => t == null ? "" : modByAssembly.TryGetValue(t.Assembly, out var n) ? n : t.Assembly.GetName().Name;
        string Hits(MethodBase target)
        {
            if (!hitsOn || target == null)
            {
                return "";
            }
            return HarmonyPatchHitCounter.HitsFor(target)?.ToString() ?? "n/a";
        }

        var sb = new StringBuilder("mod\tharmony_owner\tpatch_class\tpatch_method\tkind\tdeclared\tstatus\ttarget\ttarget_first_seq\ttarget_last_seq\tat_risk\tat_risk_via\thits\tdetail\n");
        var counts = new Dictionary<string, int>();
        int atRisk = 0, zeroHits = 0;
        void Row(Type cls, string owner, string method, string kind, bool declared, string status, MethodBase target, string detail)
        {
            var r = target != null && risk.TryGetValue(target, out var x) ? x : ("", "");
            var hits = Hits(target);
            if (status == "applied")
            {
                if (r.Item1 == "yes")
                {
                    atRisk++;
                }
                if (hits == "0")
                {
                    zeroHits++;
                }
            }
            counts[status] = counts.TryGetValue(status, out var c) ? c + 1 : 1;
            sb.Append($"{Mod(cls)}\t{owner}\t{cls?.FullName}\t{method}\t{kind}\t{(declared ? "yes" : "no")}\t{status}\t{describe(target)}\t{(target == null ? "" : firstSeq(target))}\t{(target == null ? "" : lastSeq(target))}\t{r.Item1}\t{r.Item2}\t{hits}\t{Clean(detail)}\n");
        }

        var covered = new HashSet<string>();
        foreach (var cls in _declared)
        {
            outcomes.TryGetValue(cls, out var outcome);
            foreach (var (method, kind) in PatchMethods(cls))
            {
                var key = Key(method);
                covered.Add(key);
                if (applied.TryGetValue(key, out var targets))
                {
                    foreach (var a in targets)
                    {
                        Row(cls, a.owner, method.Name, a.kind, true, "applied", a.target, "");
                    }
                }
                else if (outcome?.Failure != null)
                {
                    Row(cls, "", method.Name, kind, true, "failed", outcome.FailedTarget, outcome.Failure);
                }
                else if (outcome != null && outcome.Applied >= 0)
                {
                    Row(cls, "", method.Name, kind, true, "not-applied", null, outcome.Applied == 0 ? "class applied nothing: Prepare returned false, or no target" : "class applied other patch methods, not this one");
                }
                else
                {
                    Row(cls, "", method.Name, kind, true, "not-processed", null, "PatchAll never processed this class: patched by hand, never patched, or an earlier class threw");
                }
            }
        }
        foreach (var pair in applied.Where(p => !covered.Contains(p.Key)))
        {
            foreach (var a in pair.Value)
            {
                Row(a.method?.DeclaringType, a.owner, a.method?.Name, a.kind, false, "applied", a.target, "");
            }
        }

        File.WriteAllText(Path.Combine(dir, "HarmonyPatchVerification.tsv"), sb.ToString());
        var summary = string.Join(" ", counts.OrderBy(c => c.Key).Select(c => $"{c.Key}={c.Value}")) + $" applied_at_risk={atRisk}";
        return hitsOn ? summary + $" applied_zero_hits={zeroHits}" : summary;
    }

    private static List<Type> DeclaredPatchClasses(IEnumerable<Assembly> assemblies)
    {
        var list = new List<Type>();
        foreach (var assembly in assemblies)
        {
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t != null).ToArray();
            }
            catch
            {
                continue;
            }
            foreach (var t in types)
            {
                try
                {
                    if (HasHarmonyPatch(t) || t.GetMethods(AllDeclared).Any(HasHarmonyPatch))
                    {
                        list.Add(t);
                    }
                }
                catch
                {
                    // a type whose members cannot be loaded patches nothing
                }
            }
        }
        return list;
    }

    private const BindingFlags AllDeclared = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    // By attribute name, so Harmony 1 mods (Harmony.HarmonyPatch through ModTek's shims) count too.
    private static bool HasHarmonyPatch(MemberInfo m)
    {
        return m.GetCustomAttributes(false).Any(a => a.GetType().Name == "HarmonyPatch");
    }

    private static IEnumerable<(MethodInfo method, string kind)> PatchMethods(Type cls)
    {
        MethodInfo[] methods;
        try
        {
            methods = cls.GetMethods(AllDeclared);
        }
        catch
        {
            yield break;
        }
        foreach (var m in methods)
        {
            string kind = null;
            try
            {
                kind = Kinds.FirstOrDefault(k => m.Name == k)
                    ?? m.GetCustomAttributes(false).Select(a => a.GetType().Name).Where(n => n.StartsWith("Harmony")).Select(n => n.Substring("Harmony".Length)).FirstOrDefault(k => Kinds.Contains(k));
            }
            catch
            {
                // unreadable attributes: not a patch method we can classify
            }
            if (kind != null)
            {
                yield return (m, kind);
            }
        }
    }

    private static string Key(MethodInfo m)
    {
        return m == null ? "" : $"{m.DeclaringType?.FullName}::{m.Name}";
    }

    private static string FirstLine(Exception ex)
    {
        var e = ex;
        while (e?.InnerException != null && e is TargetInvocationException)
        {
            e = e.InnerException;
        }
        return e == null ? "" : $"{e.GetType().Name}: {e.Message}";
    }

    private static string Clean(string s)
    {
        return s == null ? "" : s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
    }
}

// Records how each patch class went when Harmony's PatchAll (or CreateClassProcessor(type).Patch()) processed it.
[HarmonyPatch]
internal static class PatchClassProcessor_Patch_Patch
{
    private static readonly AccessTools.FieldRef<PatchClassProcessor, Type> ContainerType = AccessTools.FieldRefAccess<PatchClassProcessor, Type>("containerType");

    public static bool Prepare()
    {
        return ModTek.Enabled && ModTek.Config.HarmonyPatchReport;
    }

    public static MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(PatchClassProcessor), nameof(PatchClassProcessor.Patch));
    }

    public static void Postfix(PatchClassProcessor __instance, List<MethodInfo> __result)
    {
        var type = ContainerType(__instance);
        if (type != null)
        {
            HarmonyPatchVerification.RecordApplied(type, __result?.Count ?? 0);
        }
    }

    public static void Finalizer(PatchClassProcessor __instance, Exception __exception)
    {
        var type = ContainerType(__instance);
        if (__exception != null && type != null)
        {
            HarmonyPatchVerification.RecordFailure(type, null, __exception);
        }
    }
}

// The target of a failed patch: PatchClassProcessor.Patch ends with ReportException(exception, lastOriginal), the exception
// null when the class patched without error.
[HarmonyPatch]
internal static class PatchClassProcessor_ReportException_Patch
{
    private static readonly AccessTools.FieldRef<PatchClassProcessor, Type> ContainerType = AccessTools.FieldRefAccess<PatchClassProcessor, Type>("containerType");

    public static bool Prepare()
    {
        return ModTek.Enabled && ModTek.Config.HarmonyPatchReport && TargetMethod() != null;
    }

    public static MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(PatchClassProcessor), "ReportException");
    }

    public static void Prefix(PatchClassProcessor __instance, Exception __0, MethodBase __1)
    {
        var type = ContainerType(__instance);
        if (__0 != null && type != null)
        {
            HarmonyPatchVerification.RecordFailure(type, __1, __0);
        }
    }
}
