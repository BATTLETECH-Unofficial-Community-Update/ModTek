using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using ModTek.Common;
using ModTek.Common.AssemblyResolution;
using ModTek.Common.Globals;
using ModTek.Common.Utils;
using ModTek.Preloader.AssemblyResolution;
using Mono.Cecil;

namespace ModTek.Preloader.Harmony12X;

// Caches original-to-loadable assembly path decisions and writes Cecil-shimmed copies to AssembliesShimmed.
internal class ShimmedAssemblyCache
{
    internal static DefaultAssemblyResolver CreateReadOnlyResolver()
    {
        var resolver = new DefaultAssemblyResolver();
        foreach (var existing in resolver.GetSearchDirectories())
        {
            resolver.RemoveSearchDirectory(existing);
        }
        foreach (var directory in AssemblyFileSets.CecilSearchOrder)
        {
            resolver.AddSearchDirectory(directory);
        }
        return resolver;
    }

    private DefaultAssemblyResolver CreateResolver()
    {
        var resolver = CreateReadOnlyResolver();
        // writing can resolve a referenced type (an enum-typed parameter default, for one), and a mod may reference
        // another mod: fall back to the DLLs in the folders of the assemblies loaded so far (dependencies load first)
        resolver.ResolveFailure += (_, reference) =>
            _resolver.BasedirLookup.TryGetPath(reference.Name, out var location)
                ? AssemblyDefinition.ReadAssembly(location, new ReaderParameters { AssemblyResolver = resolver })
                : null;
        return resolver;
    }

    private readonly SortedDictionary<string, CacheEntry> _data = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private readonly ShimService _shimService;
    private readonly AssemblyResolver _resolver;
    private readonly string _manifestHeader;

    internal ShimmedAssemblyCache(ShimService shimService, AssemblyResolver resolver)
    {
        _shimService = shimService;
        _resolver = resolver;
        // the version token invalidates caches written before the shim step added IgnoresAccessChecksTo, CoreCLR
        // metadata rewrites (AnyCPU retargeting / <Module>-nested types / DefineDynamicAssembly), known mod bug fixes, embedded
        // shimmed-location attribute, and keys relative to the game folder without URI escaping (v11)
        _manifestHeader = "shim-v11 " + InjectionManifest.GetActualManifestContent();
        Load();
        PreloaderBridge.PrewarmAssemblyShims = PrewarmModAssemblies;
    }

    private static string GetCanonicalOriginalKey(string originalAbsolutePath)
    {
        return FileUtils.GetRealRelativePath(originalAbsolutePath, Paths.BaseDirectory).Replace('\\', '/');
    }

    private void Load()
    {
        try
        {
            if (File.Exists(Paths.ShimmedCacheManifestFile))
            {
                var headerProcessed = false;
                var dirty = false;
                foreach (var line in File.ReadAllLines(Paths.ShimmedCacheManifestFile))
                {
                    if (!headerProcessed)
                    {
                        if (_manifestHeader != line)
                        {
                            throw new CacheInvalidatedException();
                        }

                        headerProcessed = true;
                        continue;
                    }

                    var entry = new CacheEntry(line);
                    if (!IsValid(entry))
                    {
                        dirty = true;
                        continue;
                    }

                    _data[entry.OriginalPath] = entry;
                }

                if (!headerProcessed)
                {
                    throw new CacheInvalidatedException();
                }

                PruneStaleShimmedAssemblies();
                if (dirty)
                {
                    Save();
                }

                Logger.Main.Log("Shimmed cache manifest is up to date.");
                return;
            }
        }
        catch (CacheInvalidatedException)
        {
            Logger.Main.Log("Shimmed cache manifest is outdated.");
        }
        catch (Exception e)
        {
            Logger.Main.Log($"Shimmed cache manifest could not be loaded {Paths.ShimmedCacheManifestFile}: {e}");
            File.Delete(Paths.ShimmedCacheManifestFile);
        }
        FileUtils.SetupCleanDirectory(Paths.AssembliesShimmedDirectory);
    }

    private static bool IsValid(CacheEntry entry)
    {
        var originalPath = Path.Combine(Paths.BaseDirectory, entry.OriginalPath);
        return File.Exists(originalPath)
            && CacheEntry.GetTimeFromFile(originalPath) == entry.Time
            && File.Exists(entry.AbsolutePath);
    }

    private void PruneStaleShimmedAssemblies()
    {
        if (!Directory.Exists(Paths.AssembliesShimmedDirectory))
        {
            return;
        }

        // UnityCoreModuleRewriter manages AssembliesShimmed/UnityEngine.CoreModule.dll outside _Manifest.csv.
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.GetFullPath(Path.Combine(Paths.AssembliesShimmedDirectory, "UnityEngine.CoreModule.dll"))
        };
        foreach (var entry in _data.Values)
        {
            if (!string.IsNullOrEmpty(entry.AbsolutePath))
            {
                keep.Add(Path.GetFullPath(entry.AbsolutePath));
            }
        }

        var prunedCount = 0;
        foreach (var dll in Directory.GetFiles(Paths.AssembliesShimmedDirectory, "*.dll"))
        {
            if (keep.Contains(Path.GetFullPath(dll)))
            {
                continue;
            }

            try
            {
                File.Delete(dll);
                prunedCount++;
                Logger.Main.Log($"Removed stale shimmed assembly `{FileUtils.GetRelativePath(dll)}`.");
            }
            catch (Exception e)
            {
                Logger.Main.Log($"Failed to remove stale shimmed assembly `{FileUtils.GetRelativePath(dll)}`: {e.Message}");
            }
        }

        if (prunedCount > 0)
        {
            Logger.Main.Log($"Pruned {prunedCount} stale assembly(s) from `{FileUtils.GetRelativePath(Paths.AssembliesShimmedDirectory)}`.");
        }
    }

    private class CacheInvalidatedException : Exception
    {
    }

    private void Save()
    {
        File.WriteAllLines(Paths.ShimmedCacheManifestFile, _data.Values.Select(x => x.ToString()).Prepend(_manifestHeader));
    }

    // Pre-shims uncached enabled mod DLLs in parallel before InitModsLoop loads them one by one, writing _Manifest.csv
    // once instead of per assembly.
    internal void PrewarmModAssemblies(IReadOnlyList<string> enabledModDllPaths)
    {
        if (enabledModDllPaths == null || enabledModDllPaths.Count == 0)
        {
            return;
        }

        // Index sibling directories in deterministic ModLoadOrder first so duplicate warnings and resolution match sequential load.
        var candidates = new List<(string FullPath, string Key, string Time)>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // AssembliesShimmed/<AssemblyName>.dll holds one file per simple assembly name: never overwrite the one of a cached
        // assembly, and keep the first in load order.
        var usedAssemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            foreach (var entry in _data.Values)
            {
                usedAssemblyNames.Add(Path.GetFileNameWithoutExtension(entry.AbsolutePath));
            }
        }

        void ConsiderDll(string rawPath)
        {
            if (string.IsNullOrEmpty(rawPath) || !File.Exists(rawPath))
            {
                return;
            }
            var fullPath = Path.GetFullPath(rawPath);
            if (!seenPaths.Add(fullPath)
                || AssemblyFileSets.Contains(fullPath, AssemblyFileSets.Shimmed)
                || AssemblyFileSets.Contains(fullPath, AssemblyFileSets.Lib)
                || AssemblyFileSets.Contains(fullPath, AssemblyFileSets.Managed)
                || AssemblyFileSets.Contains(fullPath, AssemblyFileSets.Injected))
            {
                return;
            }

            var key = GetCanonicalOriginalKey(fullPath);
            var time = CacheEntry.GetTimeFromFile(fullPath);
            lock (_lock)
            {
                if (_data.TryGetValue(key, out var existing) && time.Equals(existing.Time) && File.Exists(existing.AbsolutePath))
                {
                    return;
                }
            }

            string asmName;
            try
            {
                asmName = AssemblyName.GetAssemblyName(fullPath).Name;
            }
            catch (Exception)
            {
                // the sequential load path reports it
                return;
            }

            if (!string.IsNullOrEmpty(asmName) && usedAssemblyNames.Add(asmName))
            {
                candidates.Add((fullPath, key, time));
            }
        }

        foreach (var modDll in enabledModDllPaths)
        {
            if (string.IsNullOrEmpty(modDll) || !File.Exists(modDll))
            {
                continue;
            }
            ConsiderDll(Path.GetFullPath(modDll));
        }

        if (candidates.Count <= 1)
        {
            return;
        }

        foreach (var modDll in enabledModDllPaths)
        {
            if (!string.IsNullOrEmpty(modDll) && File.Exists(modDll))
            {
                _resolver.BasedirLookup.AddSiblings(Path.GetFullPath(modDll));
            }
        }

        var results = new ConcurrentBag<(string Key, CacheEntry Entry, List<string> Logs)>();
        Parallel.ForEach(
            candidates,
            item =>
            {
                try
                {
                    var logs = new List<string>();
                    var begin = DateTime.UtcNow;
                    var shimmedPath = ShimAndSave(item.FullPath, logs);
                    var absolutePath = shimmedPath ?? item.FullPath;
                    if (shimmedPath != null)
                    {
                        var elapsed = (DateTime.UtcNow - begin).TotalSeconds;
                        logs.Add($"Pre-shimmed `{FileUtils.GetRelativePath(item.FullPath)}` -> `{FileUtils.GetRelativePath(shimmedPath)}` in {elapsed:#0.000}s.");
                    }
                    results.Add((item.Key, new CacheEntry(item.Time, item.Key, absolutePath), logs));
                }
                catch (Exception)
                {
                    // Leave uncached so the normal sequential load path logs and handles any malformed assembly in order.
                }
            }
        );

        if (results.IsEmpty)
        {
            return;
        }

        lock (_lock)
        {
            foreach (var item in results.OrderBy(r => r.Key, StringComparer.Ordinal))
            {
                _data[item.Key] = item.Entry;
                foreach (var line in item.Logs)
                {
                    Logger.Main.Log(line);
                }
            }
            Save();
        }
    }

    internal void InjectShimIfNecessary(ref byte[] rawAssembly)
    {
        // TODO implement caching if needed
        // probably a checksum -> (no shimming necessary || path to shimmed assembly)
        using var resolver = CreateResolver();
        using var stream = new MemoryStream(rawAssembly, false);
        using var definition = AssemblyDefinition.ReadAssembly(stream, new ReaderParameters { AssemblyResolver = resolver });
        var name = definition.Name.Name;
        if (name.StartsWith("DMDASM.") || name == "MonoMod.Utils.GetManagedSizeHelper")
        {
            return;
        }

        var begin = DateTime.Now;
        if (!_shimService.TryShimAssembly(definition, isModAssembly: true))
        {
            return;
        }

        using (var newStream = new MemoryStream(rawAssembly.Length * 2))
        {
            definition.Write(newStream);
            rawAssembly = newStream.ToArray();
        }

        var text = $"Loading shimmed assembly {name} from memory";
        text += $", shimming took {(DateTime.Now - begin).TotalSeconds:#0.000}s";
        text += ".";
        Logger.Main.Log(text);
    }

    internal string InjectShimIfNecessary(string originalAbsolutePath)
    {
        var time = CacheEntry.GetTimeFromFile(originalAbsolutePath);
        var originalKey = GetCanonicalOriginalKey(originalAbsolutePath);

        lock (_lock)
        {
            if (_data.TryGetValue(originalKey, out var entry))
            {
                if (time.Equals(entry.Time) && File.Exists(entry.AbsolutePath))
                {
                    LogLoading(originalAbsolutePath, entry.AbsolutePath);
                    return entry.AbsolutePath;
                }
            }
        }

        var begin = DateTime.Now;
        var shimmedPath = ShimAndSave(originalAbsolutePath);
        var absolutePath = shimmedPath ?? originalAbsolutePath;
        lock (_lock)
        {
            _data[originalKey] = new CacheEntry(time, originalKey, absolutePath);
            Save();
        }
        LogLoading(originalAbsolutePath, absolutePath, begin);
        return absolutePath;
    }

    private static void LogLoading(string originalAbsolutePath, string absolutePath, DateTime? begin = null)
    {
        if (originalAbsolutePath == absolutePath)
        {
            return;
        }

        var text = $"Loading shimmed assembly from `{FileUtils.GetRelativePath(absolutePath)}` instead of `{FileUtils.GetRelativePath(originalAbsolutePath)}`";
        if (begin != null)
        {
            text += $", shimming took {(DateTime.Now - begin.Value).TotalSeconds:#0.000}s";
        }
        text += ".";
        Logger.Main.Log(text);
    }

    private string ShimAndSave(string originalPath, List<string> deferredLogs = null)
    {
        // Cecil needs the game references when it rewrites an assembly (for example an injected Assembly-CSharp)
        using var resolver = CreateResolver();
        using var assemblyDefinition = AssemblyDefinition.ReadAssembly(originalPath, new ReaderParameters { AssemblyResolver = resolver });
        // access grants go to mod assemblies only: never the game's own (Managed, AssembliesInjected) nor ModTek's,
        // which is built with IgnoresAccessChecksTo
        var patched = _shimService.TryShimAssembly(assemblyDefinition, IsModAssembly(originalPath));
        if (!patched)
        {
            return null;
        }

        var path = Path.Combine(Paths.AssembliesShimmedDirectory, $"{assemblyDefinition.Name.Name}.dll");
        EmbedLocationMetadata(assemblyDefinition, originalPath, path);
        var msg = $"Saving shimmed assembly to `{FileUtils.GetRelativePath(path)}`.";
        if (deferredLogs != null)
        {
            deferredLogs.Add(msg);
        }
        else
        {
            Logger.Main.Log(msg);
        }
        assemblyDefinition.Write(path);
        return path;
    }

    private static void EmbedLocationMetadata(AssemblyDefinition assemblyDefinition, string originalAbsolutePath, string shimmedAbsolutePath)
    {
        var module = assemblyDefinition.MainModule;
        var originalRelative = GetCanonicalOriginalKey(originalAbsolutePath);
        var shimmedRelative = GetCanonicalOriginalKey(shimmedAbsolutePath);

        var attrTypeName = typeof(ModTekInternalShimmedLocationAttribute).FullName;
        for (var i = assemblyDefinition.CustomAttributes.Count - 1; i >= 0; i--)
        {
            if (assemblyDefinition.CustomAttributes[i].AttributeType.FullName == attrTypeName)
            {
                assemblyDefinition.CustomAttributes.RemoveAt(i);
            }
        }

        var ctor = module.ImportReference(
            typeof(ModTekInternalShimmedLocationAttribute).GetConstructor(new[] { typeof(string), typeof(string) })
        );
        var attribute = new CustomAttribute(ctor);
        attribute.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.String, originalRelative));
        attribute.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.String, shimmedRelative));
        assemblyDefinition.CustomAttributes.Add(attribute);
    }

    private static bool IsModAssembly(string absolutePath)
    {
        return IsUnder(absolutePath, Paths.ModsDirectory)
            && !IsUnder(absolutePath, Paths.ModTekDirectory)
            && !IsUnder(absolutePath, Paths.DotModTekDirectory);
    }

    private static bool IsUnder(string path, string directory)
    {
        return path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private class CacheEntry : IComparable<CacheEntry>, IEquatable<CacheEntry>
    {
        internal readonly string Time;
        internal readonly string OriginalPath;
        internal readonly string AbsolutePath;

        internal CacheEntry(string time, string originalPath, string absolutePath)
        {
            Time = time;
            OriginalPath = originalPath;
            AbsolutePath = absolutePath;
        }

        internal CacheEntry(string line)
        {
            var cols = line.Split('\0');
            Time = cols[0];
            OriginalPath = cols[1];
            AbsolutePath = cols[2];
        }

        public int CompareTo(CacheEntry other)
        {
            return string.CompareOrdinal(OriginalPath, other.OriginalPath);
        }

        public bool Equals(CacheEntry other)
        {
            return other != null && CompareTo(other) == 0;
        }

        public override string ToString()
        {
            return $"{Time}\0{OriginalPath}\0{AbsolutePath}";
        }

        internal static string GetTimeFromFile(string file)
        {
            return File.GetLastWriteTimeUtc(file).ToString("o", CultureInfo.InvariantCulture);
        }
    }
}
