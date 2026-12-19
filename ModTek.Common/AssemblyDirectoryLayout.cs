using System;
using System.Collections.Generic;
using System.IO;
using ModTek.Common.Globals;

namespace ModTek.Common;

// Runtime-specific assembly search and caching layout derived by each platform / task host.
[Serializable]
internal sealed class AssemblyDirectoryLayout
{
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

    private static void AddUniqueDirectory(List<string> target, HashSet<string> seen, string directory)
    {
        var normalized = NormalizeDirectory(directory);
        if (seen.Add(normalized))
        {
            target.Add(directory);
        }
    }

    private static string NormalizeDirectory(string directory)
    {
        return Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
