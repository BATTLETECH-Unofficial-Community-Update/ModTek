using System.IO;
using BattleTech.Data;
using ModTek.Misc;

namespace ModTek.Features.Manifest.Patches;

/// <summary>
/// Redirects MDD_DB_PATH to .modtek/Database/MetadataDatabase.db once that file exists, and tracks which file the
/// live in-memory MetadataDatabase loaded from (avoiding a duplicate vanilla + modded DB load at startup).
/// </summary>
[HarmonyPatch(typeof(MetadataDatabase))]
internal static class MetadataDatabase_MDD_DB_PATH_Patch
{
    internal static string LastOpenedDbPath { get; private set; }

    public static bool Prepare()
    {
        return ModTek.Enabled;
    }

    [HarmonyPatch("MDD_DB_PATH", MethodType.Getter)]
    [HarmonyPrefix]
    public static bool GetMddDbPath_Prefix(ref string __result)
    {
        if (string.IsNullOrEmpty(FilePaths.ModMDDBPath)
            || (!File.Exists(FilePaths.ModMDDBPath) && !File.Exists(FilePaths.ModMDDBPath + ".tmp")))
        {
            return true;
        }

        __result = FilePaths.ModMDDBPath;
        return false;
    }

    [HarmonyPatch("OpenInMemoryDBConnection")]
    [HarmonyPostfix]
    public static void OpenInMemoryDBConnection_Postfix(MetadataDatabase __instance)
    {
        LastOpenedDbPath = __instance.MDD_DB_PATH;
    }
}
