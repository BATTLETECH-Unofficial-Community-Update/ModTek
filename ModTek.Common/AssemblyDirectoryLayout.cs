using System;
using System.Collections.Generic;
using System.IO;
using ModTek.Common.Globals;

namespace ModTek.Common;

// Runtime-specific assembly search and caching layout derived by each platform / task host.
[Serializable]
internal sealed class AssemblyDirectoryLayout
{
    private const string BattleHingeSearchPathsEnvVar = "BH_ASSEMBLY_SEARCH_PATHS";

    private readonly string _normalizedModTekLibDirectory = NormalizeDirectory(Paths.ModTekLibDirectory);
    private readonly string[] _readOnlyDirectories;

    private AssemblyDirectoryLayout(string platformLibDirectory, string fallbackLibDirectory)
    {
        if (string.IsNullOrWhiteSpace(platformLibDirectory))
        {
            throw new ArgumentException("Platform library directory must not be empty.", nameof(platformLibDirectory));
        }

        PlatformLibDirectory = platformLibDirectory;
        FallbackLibDirectory = string.IsNullOrWhiteSpace(fallbackLibDirectory) ? null : fallbackLibDirectory;

        var modTekLibDirectories = new List<string>();
        var modTekLibSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var searchDirectories = new List<string>();
        var searchSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var bhSearchDirectories = ParseBattleHingeSearchPaths();
        if (bhSearchDirectories.Count > 0)
        {
            AddUniqueDirectory(searchDirectories, searchSeen, Paths.AssembliesOverrideDirectory);
            foreach (var dir in bhSearchDirectories)
            {
                AddUniqueDirectory(searchDirectories, searchSeen, dir);
                if (IsUnderDirectory(dir, _normalizedModTekLibDirectory))
                {
                    AddUniqueDirectory(modTekLibDirectories, modTekLibSeen, dir);
                }
            }
            AddUniqueDirectory(modTekLibDirectories, modTekLibSeen, Paths.ModTekLibDirectory);
            AddUniqueDirectory(modTekLibDirectories, modTekLibSeen, PlatformLibDirectory);
        }
        else
        {
            AddUniqueDirectory(modTekLibDirectories, modTekLibSeen, Paths.ModTekLibDirectory);
            AddUniqueDirectory(modTekLibDirectories, modTekLibSeen, PlatformLibDirectory);
            AddUniqueDirectory(searchDirectories, searchSeen, Paths.AssembliesOverrideDirectory);
            AddUniqueDirectory(searchDirectories, searchSeen, PlatformLibDirectory);
            AddUniqueDirectory(searchDirectories, searchSeen, Paths.ModTekLibDirectory);
            AddUniqueDirectory(searchDirectories, searchSeen, Paths.ManagedDirectory);
            if (FallbackLibDirectory != null)
            {
                AddUniqueDirectory(modTekLibDirectories, modTekLibSeen, FallbackLibDirectory);
                AddUniqueDirectory(searchDirectories, searchSeen, FallbackLibDirectory);
            }
        }

        _readOnlyDirectories = new string[modTekLibDirectories.Count];
        for (var i = 0; i < modTekLibDirectories.Count; i++)
        {
            _readOnlyDirectories[i] = NormalizeDirectory(modTekLibDirectories[i]);
        }

        ModTekLibDirectories = modTekLibDirectories.AsReadOnly();
        SearchDirectories = searchDirectories.AsReadOnly();
    }

    internal static AssemblyDirectoryLayout ForMono472(string mono472Directory)
    {
        if (string.IsNullOrWhiteSpace(mono472Directory))
        {
            throw new ArgumentException("Mono472 directory must not be empty.", nameof(mono472Directory));
        }

        return new AssemblyDirectoryLayout(mono472Directory, Path.Combine(mono472Directory, "fallback"));
    }

    internal static AssemblyDirectoryLayout ForCoreClr10(string coreClrDirectory)
    {
        return new AssemblyDirectoryLayout(coreClrDirectory, null);
    }

    internal string PlatformLibDirectory { get; }

    internal string FallbackLibDirectory { get; }

    internal IReadOnlyList<string> ModTekLibDirectories { get; }

    internal IReadOnlyList<string> SearchDirectories { get; }

    internal bool IsReadOnlyDirectory(string directory)
    {
        var normalized = NormalizeDirectory(directory);
        return Array.Exists(_readOnlyDirectories, dir => string.Equals(normalized, dir, StringComparison.OrdinalIgnoreCase));
    }

    internal static string NormalizeAssemblyName(string fileNameWithoutExtension)
    {
        // fix wrong dll name
        return fileNameWithoutExtension == "Dapper.Unity" ? "Dapper" : fileNameWithoutExtension;
    }

    private static List<string> ParseBattleHingeSearchPaths()
    {
        var raw = Environment.GetEnvironmentVariable(BattleHingeSearchPathsEnvVar);
        var directories = new List<string>();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return directories;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in raw.Split(new[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = entry.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var rooted = Path.IsPathRooted(trimmed)
                ? trimmed
                : Path.Combine(Paths.BaseDirectory, trimmed);
            AddUniqueDirectory(directories, seen, NormalizeDirectory(rooted));
        }

        return directories;
    }

    private static void AddUniqueDirectory(List<string> target, HashSet<string> seen, string directory)
    {
        var normalized = NormalizeDirectory(directory);
        if (seen.Add(normalized))
        {
            target.Add(directory);
        }
    }

    private static bool IsUnderDirectory(string candidateNormalized, string rootNormalized)
    {
        if (string.Equals(candidateNormalized, rootNormalized, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return candidateNormalized.Length > rootNormalized.Length
            && candidateNormalized.StartsWith(rootNormalized, StringComparison.OrdinalIgnoreCase)
            && (candidateNormalized[rootNormalized.Length] == Path.DirectorySeparatorChar
                || candidateNormalized[rootNormalized.Length] == Path.AltDirectorySeparatorChar);
    }

    private static string NormalizeDirectory(string directory)
    {
        return Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
