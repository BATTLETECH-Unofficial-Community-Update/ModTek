using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using HarmonyLib;

// Executed checks: a resource is only cached once it was indexed, and a mod file gets its real write time.
public static class Program
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static bool s_indexingFails;
    private static string s_file;
    private static int s_fails;

    // args: <lib folder with the built ModTek.dll> <lib/coreclr10> <BattleTech_Data/Managed>
    public static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            foreach (var d in args) { var p = Path.GetFullPath(Path.Combine(d, name.Name + ".dll")); if (File.Exists(p)) return ctx.LoadFromAssemblyPath(p); }
            return null;
        };
        var modTek = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(Path.Combine(args[0], "ModTek.dll")));
        Run(modTek);
        Console.WriteLine(s_fails == 0 ? "ALL PASS" : s_fails + " FAILED");
        return s_fails;
    }

    // separate method: Harmony is resolved through the handler above
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(Assembly modTek)
    {
        var harmony = new Harmony("MDDBCacheTest");
        harmony.Patch(modTek.GetType("ModTek.Util.MTUnityUtils", true).GetMethod("CheckIsInUnity", All), Prefix(nameof(NotInUnity)));
        harmony.Patch(
            modTek.GetType("ModTek.Features.Manifest.MDD.MDDBIndexer", true).GetMethods(All)
                .Single(m => m.Name == "InstantiateResourceAndUpdateMDDB" && m.GetParameters().Length == 2),
            Prefix(nameof(Index))
        );

        var file = Path.GetTempFileName();
        try
        {
            var written = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(file, written);

            var extensions = modTek.GetType("ModTek.Features.Manifest.MDD.VersionManifestEntryExtensions", true);
            var lazy = extensions.GetField("UpdatedOnLazyTracking", All).GetValue(null);
            var tracking = extensions.GetMethod("GetUpdatedOnForTracking", All);
            var entryType = tracking.GetParameters()[0].ParameterType;
            s_file = file;
            harmony.Patch(entryType.GetProperty("FilePath").GetMethod, Prefix(nameof(FilePath))); // asks Unity for a folder
            object Entry() => Activator.CreateInstance(entryType, "id", file, "ContractOverride", lazy, "1", null, null);

            Check("timezone is behind UTC, as the test needs", TimeZoneInfo.Local.GetUtcOffset(DateTime.MinValue) < TimeSpan.Zero, true);
            Check("tracking: real write time", (DateTime)tracking.Invoke(null, [Entry()]), written);

            var cacheType = modTek.GetType("ModTek.Features.Manifest.MDD.MDDBCache", true);
            var cache = RuntimeHelpers.GetUninitializedObject(cacheType); // the constructor needs the game
            foreach (var field in cacheType.GetFields(All).Where(f => !f.IsStatic && f.FieldType.IsClass && f.FieldType != typeof(string)))
            {
                field.SetValue(cache, Activator.CreateInstance(field.FieldType));
            }
            cacheType.GetField("hasChanges", All).SetValue(cache, true); // no index file to delete
            var items = (IDictionary)cacheType.GetProperty("CachedItems", All).GetValue(cache);
            void Update(bool fails)
            {
                s_indexingFails = fails;
                cacheType.GetMethod("CacheUpdate", All).Invoke(cache, [Entry()]);
            }

            Update(fails: true);
            Check("cache: failed resource is not cached", items.Count, 0);
            Update(fails: false);
            Check("cache: indexed resource is cached", items.Count, 1);
            Update(fails: true);
            Check("cache: resource that starts failing is dropped", items.Count, 0);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static HarmonyMethod Prefix(string name) => new(typeof(Program).GetMethod(name, All));

    private static bool NotInUnity(ref bool __result)
    {
        __result = false;
        return false;
    }

    private static bool FilePath(ref string __result)
    {
        __result = s_file;
        return false;
    }

    private static bool Index()
    {
        return s_indexingFails ? throw new InvalidOperationException("expected by the test") : false;
    }

    private static void Check<T>(string label, T actual, T expected)
    {
        var pass = EqualityComparer<T>.Default.Equals(actual, expected);
        Console.WriteLine((pass ? "PASS " : "FAIL ") + label + (pass ? "" : $": got {actual}, expected {expected}"));
        if (!pass) s_fails++;
    }
}
