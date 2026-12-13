using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

// Executed checks for SettingsOverridesFeature.Apply: positive control, repeat-zero control, conflict order,
// missing and disabled targets and sources, restore, and a file changed while it was overridden.
public static class Program
{
    private static Type s_modDefType;
    private static MethodInfo s_apply;
    private static string s_root;
    private static int s_fails;

    private const string TargetSettings = """{"a":1,"nested":{"x":1,"y":2},"list":[1,2]}""";
    // a BOM and CRLF, so a restore must give the bytes back, not a re-serialization
    private static readonly byte[] DataFile = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("{\r\n  // comment\r\n  \"k\": { \"p\": 1, \"q\": 2 },\r\n  \"arr\": [1]\r\n}\r\n")).ToArray();

    // args: <lib folder with the built ModTek.dll> <lib/coreclr10> <BattleTech_Data/Managed>
    public static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            foreach (var d in args) { var p = Path.Combine(d, name.Name + ".dll"); if (File.Exists(p)) return ctx.LoadFromAssemblyPath(p); }
            return null;
        };
        var modTek = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(Path.Combine(args[0], "ModTek.dll")));
        PatchNotInUnity(modTek);
        s_modDefType = modTek.GetType("ModTek.ModDefEx", true);
        s_apply = modTek.GetType("ModTek.Features.SettingsOverrides.SettingsOverridesFeature", true).GetMethod("Apply", BindingFlags.Static | BindingFlags.NonPublic);
        s_root = Path.Combine(Path.GetTempPath(), "ModTekSettingsOverridesTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            Positive();
            RepeatZero();
            ConflictOrder();
            MissingAndDisabled();
            RestoreAndUserEdit();
            LogPaths();
        }
        finally
        {
            Directory.Delete(s_root, true);
        }
        Console.WriteLine(s_fails == 0 ? "ALL PASS" : s_fails + " FAILED");
        return s_fails;
    }

    private static void Positive()
    {
        var mods = NewMods("positive");
        var target = Mod(mods, "Target", $$"""{"Name":"Target","Settings":{{TargetSettings}}}""", DataFile);
        var source = Mod(mods, "Source", """
            {"Name":"Source","SettingsOverrides":{"Target":{
              "Settings":{"nested":{"y":9},"list":[3],"unknown":true,"a":null},
              "Files":{"data.json":{"k":{"q":5},"arr":[7,8]}}}}}
            """);
        Apply(mods, [target, source], [target, source]);
        Check("positive: settings", Settings(target), """{"a":1,"nested":{"x":1,"y":9},"list":[3],"unknown":true}""");
        Check("positive: data file", Json(Path.Combine(mods, "Target", "data.json")), """{"k":{"p":1,"q":5},"arr":[7,8]}""");
        Check("positive: original kept byte for byte", File.ReadAllBytes(Path.Combine(mods, "state", "Original", "Target", "data.json")).SequenceEqual(DataFile), true);
    }

    private static void RepeatZero()
    {
        var mods = NewMods("repeat-zero");
        var target = Mod(mods, "Target", $$"""{"Name":"Target","Settings":{{TargetSettings}}}""", DataFile);
        var other = Mod(mods, "Other", """{"Name":"Other","Settings":{"b":2}}""");
        var before = Settings(target);
        Apply(mods, [target, other], [target, other]);
        Check("repeat-zero: settings byte-identical", Settings(target), before);
        Check("repeat-zero: data file untouched", File.ReadAllBytes(Path.Combine(mods, "Target", "data.json")).SequenceEqual(DataFile), true);
        Check("repeat-zero: no state written", Directory.Exists(Path.Combine(mods, "state")), false);
    }

    private static void ConflictOrder()
    {
        foreach (var firstWins in new[] { false, true })
        {
            var mods = NewMods("conflict-" + firstWins);
            var target = Mod(mods, "Target", $$"""{"Name":"Target","Settings":{{TargetSettings}}}""", DataFile);
            var one = Mod(mods, "One", """{"Name":"One","SettingsOverrides":{"Target":{"Settings":{"nested":{"y":1}},"Files":{"data.json":{"k":{"q":1}}}}}}""");
            var two = Mod(mods, "Two", """{"Name":"Two","SettingsOverrides":{"Target":{"Settings":{"nested":{"y":2,"z":2}},"Files":{"data.json":{"k":{"q":2}}}}}}""");
            object[] order = firstWins ? [target, two, one] : [target, one, two];
            Apply(mods, order, order);
            var winner = firstWins ? "1" : "2";
            Check($"conflict {string.Join(",", order.Select(Name))}: settings", Settings(target), $$"""{"a":1,"nested":{"x":1,"y":{{winner}},"z":2},"list":[1,2]}""");
            Check($"conflict {string.Join(",", order.Select(Name))}: data file", Json(Path.Combine(mods, "Target", "data.json")), $$"""{"k":{"p":1,"q":{{winner}}},"arr":[1]}""");
        }
    }

    private static void MissingAndDisabled()
    {
        var mods = NewMods("missing-disabled");
        var target = Mod(mods, "Target", $$"""{"Name":"Target","Settings":{{TargetSettings}}}""", DataFile);
        var disabled = Mod(mods, "Disabled", $$"""{"Name":"Disabled","Enabled":false,"Settings":{{TargetSettings}}}""", DataFile);
        var source = Mod(mods, "Source", """
            {"Name":"Source","SettingsOverrides":{
              "Missing":{"Settings":{"a":2}},
              "Disabled":{"Settings":{"a":2},"Files":{"data.json":{"arr":[]}}},
              "Target":{"Files":{"../Disabled/data.json":{"arr":[]},"absent.json":{"arr":[]}}}}}
            """);
        var disabledSource = Mod(mods, "DisabledSource", """{"Name":"DisabledSource","SettingsOverrides":{"Target":{"Settings":{"a":3}}}}""");
        s_modDefType.GetProperty("FailReason").SetValue(disabled, "disabled for the test");
        var before = Settings(target);
        Apply(mods, [target, source], [target, disabled, source, disabledSource]);
        Check("missing/disabled: target settings unchanged", Settings(target), before);
        Check("missing/disabled: disabled settings unchanged", Settings(disabled), before);
        Check("missing/disabled: disabled data file untouched", File.ReadAllBytes(Path.Combine(mods, "Disabled", "data.json")).SequenceEqual(DataFile), true);
        Check("missing/disabled: absent file not created", File.Exists(Path.Combine(mods, "Target", "absent.json")), false);
        Check("missing/disabled: no state written", Directory.Exists(Path.Combine(mods, "state")), false);
    }

    private static void RestoreAndUserEdit()
    {
        var mods = NewMods("restore");
        var data = Path.Combine(mods, "Target", "data.json");
        const string sourceJson = """{"Name":"Source","SettingsOverrides":{"Target":{"Files":{"data.json":{"k":{"q":5}}}}}}""";
        object Target() => Mod(mods, "Target", """{"Name":"Target"}""");

        var target = Target();
        var source = Mod(mods, "Source", sourceJson);
        File.WriteAllBytes(data, DataFile);
        Apply(mods, [target, source], [target, source]);
        Apply(mods, [target, source], [target, source]); // a second start merges onto the kept original, not onto its own output
        Check("restore: second start same result", Json(data), """{"k":{"p":1,"q":5},"arr":[1]}""");

        Apply(mods, [target], [target, source]); // the source is disabled
        Check("restore: original bytes back", File.ReadAllBytes(data).SequenceEqual(DataFile), true);
        Check("restore: state removed", Directory.GetFiles(Path.Combine(mods, "state"), "*", SearchOption.AllDirectories).Length, 0);

        Apply(mods, [target, source], [target, source]);
        File.WriteAllText(data, """{"k":{"p":4,"q":2},"new":1}"""); // an update of the target mod replaces the file
        Apply(mods, [target, source], [target, source]);
        Check("user edit: the changed file is the new base", Json(data), """{"k":{"p":4,"q":5},"new":1}""");
        Apply(mods, [target], [target, source]);
        Check("user edit: restore gives the changed file", Json(data), """{"k":{"p":4,"q":2},"new":1}""");
    }

    // outside the game ModTek logs nothing; its in-game check would call into the Unity engine, which is not loaded here.
    // A method of its own, so 0Harmony resolves after Main has set up the resolver.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PatchNotInUnity(Assembly modTek)
    {
        new Harmony("SettingsOverridesTest").Patch(
            modTek.GetType("ModTek.Util.MTUnityUtils", true).GetMethod("CheckIsInUnity", BindingFlags.Static | BindingFlags.NonPublic),
            new HarmonyMethod(typeof(Program).GetMethod(nameof(NotInUnity), BindingFlags.Static | BindingFlags.NonPublic))
        );
    }

    private static bool NotInUnity(ref bool __result)
    {
        __result = false;
        return false;
    }

    // the conflict lines of ModTek.log name leaf paths relative to the override, and a key replaced by a later mod
    private static void LogPaths()
    {
        var source = Mod(NewMods("log-paths"), "Source", """{"Name":"Source","SettingsOverrides":{"Target":{"Settings":{"nested":{"y":9,"e":{}},"list":[3],"n":null,"a.b":1}}}}""");
        var overrides = (IDictionary)s_modDefType.GetProperty("SettingsOverrides").GetValue(source);
        var settings = (JObject)overrides["Target"].GetType().GetProperty("Settings").GetValue(overrides["Target"]);
        var feature = s_apply.DeclaringType;
        var leaves = ((IEnumerable<string>)feature.GetMethod("Leaves", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, [settings])).ToList();
        Check("log: leaf paths", string.Join(" ", leaves), "nested.y list ['a.b']");
        var overlaps = feature.GetMethod("Overlaps", BindingFlags.Static | BindingFlags.NonPublic);
        bool Overlaps(string a, string b) => (bool)overlaps.Invoke(null, [a, b]);
        Check("log: same key overlaps", Overlaps("nested.y", "nested.y"), true);
        Check("log: parent overlaps child", Overlaps("nested", "nested.y") && Overlaps("list[0]", "list"), true);
        Check("log: sibling and prefix-named key do not overlap", Overlaps("nested.y", "nested.z") || Overlaps("nested", "nestedX"), false);
    }

    private static string NewMods(string name)
    {
        var mods = Path.Combine(s_root, name);
        Directory.CreateDirectory(mods);
        return mods;
    }

    private static object Mod(string mods, string folder, string json, byte[] dataFile = null)
    {
        var dir = Path.Combine(mods, folder);
        Directory.CreateDirectory(dir);
        if (dataFile != null)
        {
            File.WriteAllBytes(Path.Combine(dir, "data.json"), dataFile);
        }
        var modDef = JsonConvert.DeserializeObject(json, s_modDefType);
        s_modDefType.GetProperty("Directory").SetValue(modDef, dir);
        return modDef;
    }

    private static void Apply(string mods, object[] loadOrder, object[] all)
    {
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(s_modDefType));
        foreach (var m in loadOrder) list.Add(m);
        var dict = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string), s_modDefType));
        foreach (var m in all) dict.Add(Name(m), m);
        s_apply.Invoke(null, [list, dict, mods, Path.Combine(mods, "state")]);
    }

    private static string Name(object modDef) => (string)s_modDefType.GetProperty("Name").GetValue(modDef);
    private static string Settings(object modDef) => ((JObject)s_modDefType.GetProperty("Settings").GetValue(modDef)).ToString(Formatting.None);
    private static string Json(string path) => JObject.Parse(File.ReadAllText(path)).ToString(Formatting.None);

    private static void Check<T>(string label, T actual, T expected)
    {
        var pass = EqualityComparer<T>.Default.Equals(actual, expected);
        Console.WriteLine((pass ? "PASS " : "FAIL ") + label + (pass ? "" : $": got {actual}, expected {expected}"));
        if (!pass) s_fails++;
    }
}
