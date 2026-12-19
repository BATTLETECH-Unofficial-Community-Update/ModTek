using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using ModTek.Common;
using ModTek.Common.Utils;
using ModTek.Preloader.Harmony12X;
using ModTek.Preloader.Loader;

namespace ModTek.Preloader;

internal class CoreClrPlatform : IPreloaderPlatform
{
    private readonly CoreClrAssemblyResolver _assemblyResolver;
    private readonly string _coreClrLibDirectory;
    private readonly string _libDirectory;
    private DynamicShimInjector _shimInjector;

    internal CoreClrPlatform(CoreClrAssemblyResolver assemblyResolver, string coreClrLibDirectory, string libDirectory)
    {
        _assemblyResolver = assemblyResolver;
        _coreClrLibDirectory = coreClrLibDirectory;
        _libDirectory = libDirectory;
        DirectoryLayout = AssemblyDirectoryLayout.ForCoreClr10(coreClrLibDirectory);
    }

    public AssemblyDirectoryLayout DirectoryLayout { get; }

    public bool EnforcesAccessChecks => true;

    public void RunInjectors()
    {
        InjectorsLoadContext.Run(_coreClrLibDirectory, _libDirectory);
    }

    public void RegisterShimPatches(DynamicShimInjector shimInjector)
    {
        _shimInjector = shimInjector;
        // first thing after the shim cache (and its folder) is set up, before any game assembly loads
        UnityCoreModuleRewriter.EnsureRewritten();
        InstallSharedGenericDetours();
        CoreClrShimPatches.Register(shimInjector);
        CoreClrInliningPrescanner.Setup(DirectoryLayout);
        AssemblyOriginalPathTracker.SetupAssemblyResolve(this);
    }

    // before the first patch, so that it sees all of them
    private static void InstallSharedGenericDetours()
    {
        // shortcut: x64 only, SharedGenericDetourTest crashes on emulated ARM64; allow ARM64 once it passes on a Mac
        var dispatch = Config.Instance.Harmony12XSharedGenericPatchesEnabled && RuntimeInformation.ProcessArchitecture == Architecture.X64;
        try
        {
            SharedGenericDetourFactory.Install(dispatch, Logger.Main.Log);
            Logger.Main.Log($"[generic-patch] Patches on shared generic code: {(dispatch ? "kept" : "only logged")}");
        }
        catch (Exception e)
        {
            Logger.Main.Log($"[generic-patch] Could not install, patches on shared generic code will be lost: {e}");
        }
    }

    public Assembly LoadResolvedOriginalAssembly(string assemblyPath)
    {
        return AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
    }

    public void RegisterAdditionalOriginalPathResolvers(Func<AssemblyName, Func<string, Assembly>, Assembly> tryResolve)
    {
        // Assembly.LoadFile creates an isolated load context on CoreCLR, so resolve siblings into the default one
        AssemblyLoadContext.Default.Resolving += (context, resolvingName) => tryResolve(resolvingName, context.LoadFromAssemblyPath);
    }

    public Assembly LoadIntoDefaultContext(string file, bool applyShim = true)
    {
        if (applyShim && _shimInjector != null)
        {
            _shimInjector.InjectShimIfNecessary(ref file);
        }
        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(file);
        _assemblyResolver.Register(assembly);
        return assembly;
    }

    public bool ShouldTrackAssembly(Assembly assembly)
    {
        // never root an assembly loaded into the collectible injectors context, it would block unloading
        return AssemblyLoadContext.GetLoadContext(assembly)?.IsCollectible != true;
    }

    public string GetAssemblyShortcutTargetUri(Assembly assembly)
    {
        var actualLocation = assembly.GetLoadedLocation();
        return Path.IsPathRooted(actualLocation) ? new Uri(actualLocation).AbsoluteUri : null;
    }

    public IEnumerable<string> GetLoadedAssemblyDisplayEntries()
    {
        return AppDomain.CurrentDomain.GetAssemblies()
            .Select(AssemblyUtils.GetLocationOrName)
            .Where(l => !string.IsNullOrWhiteSpace(l));
    }
}
