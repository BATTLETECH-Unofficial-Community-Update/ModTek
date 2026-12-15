using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;

namespace ModTek.Features.Logging.Patches;

[HarmonyPatch]
internal static class Thread_StartInternal_Patch
{
    public static bool Prepare()
    {
        return ModTek.Enabled && ModTek.Config.Logging.LogThreadStarts;
    }

    // .NET: StartInternal is a static P/Invoke without an instance, and detouring it needs free memory within 2 GB of its
    // entry point, which a Linux player often lacks (ModTek then failed to start). StartCore is its only, managed caller.
    public static MethodBase TargetMethod()
    {
        return AccessTools.DeclaredMethod(typeof(Thread), "StartCore") ?? AccessTools.DeclaredMethod(typeof(Thread), "StartInternal");
    }

    // Log before the thread starts: a delay between the start and Thread.Start's return changes the order of a caller's code
    // and its new thread. IRBTModUtils sets its run flag right after Start, so its log worker quit and the game hung.
    public static void Prefix(Thread __instance)
    {
        Log.Debugger.Debug?.Log("A thread is starting with ThreadId=" + __instance.ManagedThreadId + Environment.NewLine + new StackTrace(4));
    }
}