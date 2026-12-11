using System;
using System.Collections.Generic;
using System.Reflection;
using HBS.Util;

namespace ModTek.Util;

// UCU only: YAML defs (BTUCP-Internal issue 30). BattleTech: Unofficial Community Update (Unity 7) reads a def written
// in YAML as well as JSON through its HBS.Util.UcuYaml; this finds that type in the game's own assembly. On retail
// BattleTech it is absent, Available is false and ModTek keeps its JSON-only behaviour.
internal static class UcuYaml
{
    private static readonly Func<string, bool> s_isYamlText;
    private static readonly Func<string, Dictionary<string, object>> s_toDictionary;

    static UcuYaml()
    {
        var type = typeof(JSONSerializationUtility).Assembly.GetType("HBS.Util.UcuYaml");
        var isYamlText = type?.GetMethod("IsYamlText", BindingFlags.Public | BindingFlags.Static, null, [typeof(string)], null);
        var toDictionary = type?.GetMethod("ToDictionary", BindingFlags.Public | BindingFlags.Static, null, [typeof(string)], null);
        if (isYamlText == null || toDictionary == null)
        {
            return;
        }
        s_isYamlText = (Func<string, bool>)Delegate.CreateDelegate(typeof(Func<string, bool>), isYamlText);
        s_toDictionary = (Func<string, Dictionary<string, object>>)Delegate.CreateDelegate(typeof(Func<string, Dictionary<string, object>>), toDictionary);
    }

    internal static bool Available => s_isYamlText != null;

    // A .yaml or .yml path, on UCU only.
    internal static bool IsYamlPath(string path)
    {
        return Available
            && (path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".yml", StringComparison.OrdinalIgnoreCase));
    }

    // Text that is YAML, not JSON, on UCU only (the game's own test: does not open like a JSON def).
    internal static bool IsYamlText(string text)
    {
        return Available && s_isYamlText(text);
    }

    // The YAML as the values the game's JSON parser would give (mapping root).
    internal static Dictionary<string, object> ToDictionary(string yaml)
    {
        return s_toDictionary(yaml);
    }
}
