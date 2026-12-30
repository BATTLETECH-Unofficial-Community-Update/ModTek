using System;
using System.Data;
using System.IO;
using BattleTech.Data;
using ModTek.Misc;

namespace ModTek.Features.Manifest.Patches;

/// <summary>
/// Redirects MDD_DB_PATH to .modtek/Database/MetadataDatabase.db once that file exists, tracks which file the
/// live in-memory MetadataDatabase loaded from (avoiding a duplicate vanilla + modded DB load at startup),
/// and wraps AttachDiskDBToInMemoryDB..DetachMDDFromInMemoryDB in a single SQLite transaction so SaveMDDToPath
/// executes one disk commit instead of ~80 separate autocommit journal fsyncs.
/// </summary>
[HarmonyPatch(typeof(MetadataDatabase))]
internal static class MetadataDatabase_MDD_DB_PATH_Patch
{
    internal static string LastOpenedDbPath { get; private set; }
    private static IDbConnection s_activeTransactionConnection;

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

    [HarmonyPatch("AttachDiskDBToInMemoryDB")]
    [HarmonyPostfix]
    public static void AttachDiskDBToInMemoryDB_Postfix(MetadataDatabase __instance)
    {
        var conn = __instance.inMemoryDB;
        if (conn == null)
        {
            return;
        }

        try
        {
            Execute(conn, "BEGIN TRANSACTION");
            s_activeTransactionConnection = conn;
        }
        catch (Exception e)
        {
            s_activeTransactionConnection = null;
            Log.Main.Warning?.Log("Couldn't begin a transaction, the database is copied statement by statement", e);
        }
    }

    // A failed COMMIT (e.g. disk full) must throw: the caller would otherwise replace the database with an incomplete copy.
    [HarmonyPatch("DetachMDDFromInMemoryDB")]
    [HarmonyPrefix]
    public static void DetachMDDFromInMemoryDB_Prefix(MetadataDatabase __instance)
    {
        if (IsInTransaction(__instance))
        {
            Execute(__instance.inMemoryDB, "COMMIT");
            s_activeTransactionConnection = null;
        }
    }

    [HarmonyPatch(nameof(MetadataDatabase.WriteInMemoryDBToDisk))]
    [HarmonyFinalizer]
    public static void WriteInMemoryDBToDisk_Finalizer(MetadataDatabase __instance, Exception __exception)
    {
        if (__exception == null || !IsInTransaction(__instance))
        {
            return;
        }

        s_activeTransactionConnection = null;
        try
        {
            Execute(__instance.inMemoryDB, "ROLLBACK");
        }
        catch (Exception)
        {
            // SQLite already rolled back by itself on errors such as disk full
        }
    }

    private static bool IsInTransaction(MetadataDatabase database)
    {
        return s_activeTransactionConnection != null && ReferenceEquals(s_activeTransactionConnection, database.inMemoryDB);
    }

    private static void Execute(IDbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
