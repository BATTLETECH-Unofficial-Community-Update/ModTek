using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ModTek.Features.SettingsOverrides;

// Merges the SettingsOverrides of loadable mods into other mods' Settings and data files before any mod's Init.
// See doc/SETTINGS_OVERRIDES.md.
internal static class SettingsOverridesFeature
{
    private const string LogPrefix = "SettingsOverrides: ";
    private static readonly JsonMergeSettings MergeSettings = new() { MergeArrayHandling = MergeArrayHandling.Replace };

    private record FileDelta(ModDefEx Source, string Label, JObject Delta);

    internal static void Apply(List<ModDefEx> loadOrder, Dictionary<string, ModDefEx> allModDefs, string modsDirectory, string stateDirectory)
    {
        var loaded = loadOrder.ToDictionary(m => m.Name);
        var settingsSetBy = new Dictionary<ModDefEx, Dictionary<string, string>>();
        var fileDeltas = new Dictionary<string, List<FileDelta>>(StringComparer.OrdinalIgnoreCase);

        foreach (var source in loadOrder)
        {
            foreach (var entry in source.SettingsOverrides)
            {
                if (!loaded.TryGetValue(entry.Key, out var target))
                {
                    var why = !allModDefs.TryGetValue(entry.Key, out var notLoaded) ? "is not installed"
                        : string.IsNullOrEmpty(notLoaded.FailReason) ? "is not loaded" : $"is not loaded ({notLoaded.FailReason})";
                    Log.Main.Warning?.Log($"{LogPrefix}{source.QuotedName} -> \"{entry.Key}\" skipped, the mod {why}");
                    continue;
                }
                if (target.Name == ModTek.MODTEK_DEF_NAME)
                {
                    Log.Main.Warning?.Log($"{LogPrefix}{source.QuotedName} -> {target.QuotedName} skipped, ModTek reads its own settings before any override");
                    continue;
                }

                if (entry.Value.Settings != null)
                {
                    if (!settingsSetBy.TryGetValue(target, out var setBy))
                    {
                        settingsSetBy[target] = setBy = new Dictionary<string, string>();
                    }
                    target.Settings ??= new JObject(); // "Settings": null in the target's mod.json
                    Merge(target.Settings, entry.Value.Settings, setBy, source, $"{target.QuotedName} Settings");
                }

                var targetDirectory = Path.GetFullPath(target.Directory) + Path.DirectorySeparatorChar;
                foreach (var file in entry.Value.Files)
                {
                    var path = FullPathOrNull(targetDirectory, file.Key);
                    if (file.Value == null || path == null || !path.StartsWith(targetDirectory, StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Main.Warning?.Log($"{LogPrefix}{source.QuotedName} -> {target.QuotedName} \"{file.Key}\" skipped, it must be a JSON object for a file inside the mod's folder");
                        continue;
                    }
                    if (!fileDeltas.TryGetValue(path, out var deltas))
                    {
                        fileDeltas[path] = deltas = new List<FileDelta>();
                    }
                    deltas.Add(new FileDelta(source, $"{target.QuotedName} {file.Key}", file.Value));
                }
            }
        }

        // a file merged on an earlier start and no longer overridden is restored
        var mods = Path.GetFullPath(modsDirectory) + Path.DirectorySeparatorChar;
        var mergedRoot = Path.Combine(stateDirectory, "Merged") + Path.DirectorySeparatorChar;
        var originalRoot = Path.Combine(stateDirectory, "Original") + Path.DirectorySeparatorChar;
        var tracked = Directory.Exists(mergedRoot)
            ? Directory.GetFiles(mergedRoot, "*", SearchOption.AllDirectories).Select(p => mods + p.Substring(mergedRoot.Length))
            : [];
        foreach (var path in fileDeltas.Keys.Union(tracked, StringComparer.OrdinalIgnoreCase).ToList())
        {
            var relative = path.Substring(mods.Length);
            try
            {
                ApplyFile(path, fileDeltas.TryGetValue(path, out var deltas) ? deltas : null, originalRoot + relative, mergedRoot + relative);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Main.Error?.Log($"{LogPrefix}could not update {relative}", e);
            }
        }
    }

    // The file is merged in place. Original holds the file as it was before ModTek's first merge, Merged what ModTek wrote.
    // While the file still equals Merged, Original is the base; otherwise the user or a mod update changed it and it is the new base.
    private static void ApplyFile(string path, List<FileDelta> deltas, string originalPath, string mergedPath)
    {
        var live = File.Exists(path) ? File.ReadAllText(path) : null;
        var ours = live != null && File.Exists(mergedPath) && live == File.ReadAllText(mergedPath);

        if (deltas == null || live == null)
        {
            if (ours)
            {
                File.Copy(originalPath, path, true);
                Log.Main.Info?.Log($"{LogPrefix}restored {path}, nothing overrides it any more");
            }
            else if (live == null)
            {
                Log.Main.Warning?.Log($"{LogPrefix}{path} skipped, the file does not exist");
            }
            File.Delete(originalPath);
            File.Delete(mergedPath);
            return;
        }

        JObject json;
        try
        {
            json = JObject.Parse(ours ? File.ReadAllText(originalPath) : live);
        }
        catch (JsonReaderException e)
        {
            Log.Main.Warning?.Log($"{LogPrefix}{path} skipped, it is not a JSON object", e);
            return;
        }

        var setBy = new Dictionary<string, string>();
        foreach (var delta in deltas)
        {
            Merge(json, delta.Delta, setBy, delta.Source, delta.Label);
        }

        var merged = json.ToString(Formatting.Indented);
        if (ours && live == merged)
        {
            return;
        }
        if (!ours)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            File.Copy(path, originalPath, true);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(mergedPath)!);
        File.WriteAllText(mergedPath, merged);
        File.WriteAllText(path, merged);
    }

    // .NET Framework and Mono throw on characters that are invalid in a path
    private static string FullPathOrNull(string directory, string relativePath)
    {
        try
        {
            return Path.GetFullPath(Path.Combine(directory, relativePath));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    // objects merge, arrays and values replace, null is ignored: the rules of ModTek's JSON merges
    private static void Merge(JObject target, JObject delta, Dictionary<string, string> setBy, ModDefEx source, string label)
    {
        foreach (var path in Leaves(delta))
        {
            foreach (var earlier in setBy.Keys.Where(p => Overlaps(p, path)).ToList())
            {
                Log.Main.Info?.Log($"{LogPrefix}{label} {path}: {source.QuotedName} replaces the override of {setBy[earlier]} at {earlier}");
                setBy.Remove(earlier);
            }
            setBy[path] = source.QuotedName;
        }
        target.Merge(delta, MergeSettings);
        Log.Main.Info?.Log($"{LogPrefix}{source.QuotedName} -> {label}: {delta.ToString(Formatting.None)}");
    }

    private static IEnumerable<string> Leaves(JToken token)
    {
        return token switch
        {
            JObject o => o.Properties().SelectMany(p => Leaves(p.Value)),
            { Type: JTokenType.Null } => [],
            _ => [token.Path]
        };
    }

    private static bool Overlaps(string a, string b)
    {
        return a == b || IsParent(a, b) || IsParent(b, a);
        static bool IsParent(string parent, string child) =>
            child.Length > parent.Length && child.StartsWith(parent, StringComparison.Ordinal) && child[parent.Length] is '.' or '[';
    }
}
