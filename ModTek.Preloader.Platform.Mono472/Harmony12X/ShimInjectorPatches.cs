using System;
using System.Reflection;
using HarmonyLib;
using ModTek.Preloader.Loader;

namespace ModTek.Preloader.Harmony12X;

internal static class Mono472ShimPatches
{
    internal static void Register(DynamicShimInjector shimInjector)
    {
        ShimInjectorPatches.Register(
            shimInjector,
            typeof(Assembly).GetProperty(nameof(Assembly.Location), BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(),
            typeof(Assembly).GetProperty(nameof(Assembly.CodeBase), BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(),
            typeof(AssemblyLoadFromPatch),
            typeof(AssemblyLoadPatches)
        );
    }

    private static class AssemblyLoadFromPatch
    {
        private static MethodBase TargetMethod()
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            return typeof(Assembly).GetMethod(nameof(Assembly.LoadFrom), flags, null, new[] { typeof(string), typeof(bool) }, null)
                ?? typeof(Assembly).GetMethod(nameof(Assembly.LoadFrom), BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
        }

        [HarmonyPatch]
        [HarmonyPrefix]
        private static void LoadFrom_Prefix(ref string __0)
        {
            ShimInjectorPatches.InjectPath(ref __0);
        }
    }

    // nesting avoids this being loaded by Utilities.BuildExtensionMethodCacheForType
    private static class AssemblyLoadPatches
    {
        [HarmonyPatch(typeof(AppDomain), "LoadAssembly", MethodType.Normal)]
        [HarmonyPrefix]
        private static bool LoadAssembly_Prefix(ref string assemblyRef)
        {
            Logger.Main.Log("Warning: AppDomain.LoadAssembly called, which does not support shimming: " + assemblyRef);
            return true;
        }

        [HarmonyPatch(typeof(AppDomain), "LoadAssemblyRaw", MethodType.Normal)]
        [HarmonyPrefix]
        private static void LoadAssemblyRaw_Prefix(ref byte[] rawAssembly)
        {
            ShimInjectorPatches.InjectBytes(ref rawAssembly);
        }
    }
}
