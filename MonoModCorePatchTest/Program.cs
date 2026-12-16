using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Runtime.Versioning;
using System.Threading;
using MonoMod.Core.Platforms;
using MonoMod.Core.Platforms.Memory;
using MonoMod.Core.Utils;
using MonoMod.Utils;

// Regression tests for MonoModCorePatch.targets.
// Equidistant (BTUCU-Internal#70): MonoMod.Core 1.3.6 spins forever in
// QueryingPagedMemoryAllocator.TryAllocateNewPage when the low and high candidate pages are equally far from the target.
// The fake OS below reproduces the layout measured on a hung 3.0.0-12A player.
public sealed class FakeOs : QueryingMemoryPageAllocatorBase
{
    public const long Target = 0x7FFD367C3000, LowJump = 0x7FFD35AE0000, HighFree = 0x7FFD374A6000; // both 0xCE3000 from Target
    public override uint PageSize => 0x1000;

    public override bool TryQueryPage(IntPtr pageAddr, out bool isFree, out IntPtr allocBase, out nint allocSize)
    {
        long p = pageAddr;
        isFree = p == HighFree;
        allocBase = pageAddr;
        allocSize = (nint)PageSize;
        if (p == Target) allocBase = (IntPtr)(LowJump + PageSize); // going down: next low candidate is LowJump
        else if (p == Target + PageSize) allocSize = (nint)(HighFree - p); // going up: next high candidate is HighFree
        return true;
    }

    public override bool TryAllocatePage(nint size, bool executable, out IntPtr allocated) { allocated = IntPtr.Zero; return false; }
    public override bool TryAllocatePage(IntPtr pageAddr, nint size, bool executable, out IntPtr allocated) { allocated = pageAddr; return true; }
    public override bool TryFreePage(IntPtr pageAddr, out string errorMsg) { errorMsg = null; return true; }
}

// Writable copy (MonoMod issue 355): on CoreCLR, a detour written through the JIT's writable copy must not ask for executable
// memory, or SELinux can refuse it and the Harmony patch is lost. This system records what was asked for and writes nothing there.
public sealed class RecordingSystem(ISystem inner) : ISystem, IInitialize<IArchitecture>
{
    public readonly Dictionary<IntPtr, PatchTargetKind> Watched = [];

    public void PatchData(PatchTargetKind targetKind, IntPtr patchTarget, ReadOnlySpan<byte> data, Span<byte> backup)
    {
        if (Watched.ContainsKey(patchTarget)) Watched[patchTarget] = targetKind;
        else inner.PatchData(targetKind, patchTarget, data, backup);
    }

    void IInitialize<IArchitecture>.Initialize(IArchitecture value) => (inner as IInitialize<IArchitecture>)?.Initialize(value);
    public OSKind Target => inner.Target;
    public SystemFeature Features => inner.Features;
    public Abi? DefaultAbi => inner.DefaultAbi;
    public IMemoryAllocator MemoryAllocator => inner.MemoryAllocator;
    public INativeExceptionHelper NativeExceptionHelper => inner.NativeExceptionHelper;
    public IEnumerable<LoadedModule> EnumerateLoadedModules() => inner.EnumerateLoadedModules();
    public IEnumerable<string> EnumerateLoadedModuleFiles() => inner.EnumerateLoadedModuleFiles();
    public nint GetSizeOfReadableMemory(IntPtr start, nint guess) => inner.GetSizeOfReadableMemory(start, guess);
    public IntPtr GetNativeJitHookConfig(int runtimeMajMin) => inner.GetNativeJitHookConfig(runtimeMajMin);
}

public static class Program
{
    // args: <dir with the MonoMod.Core.dll under test and its dependencies>
    public static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            var p = Path.Combine(args[0], name.Name + ".dll");
            return File.Exists(p) ? ctx.LoadFromAssemblyPath(Path.GetFullPath(p)) : null;
        };
        if (!Environment.Is64BitProcess) { Console.WriteLine("FAIL: needs a 64-bit process"); return 1; }
        return Run();
    }

    // separate method: MonoMod.Core types must not be resolved before the Resolving handler is in place
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run()
    {
        long got = 0;
        var worker = new Thread(() => got = Allocate()) { IsBackground = true };
        worker.Start();
        if (!worker.Join(TimeSpan.FromSeconds(10)))
        {
            Console.WriteLine("FAIL equidistant: TryAllocateInRange still running after 10 s (the #70 spin), " + typeof(QueryingPagedMemoryAllocator).Assembly.Location);
            return 1;
        }
        if (got != FakeOs.HighFree) { Console.WriteLine($"FAIL equidistant: allocated at {got:X}, expected {FakeOs.HighFree:X}"); return 1; }
        Console.WriteLine($"PASS equidistant: allocated at {got:X}, " + typeof(QueryingPagedMemoryAllocator).Assembly.Location);
        // the Mono copy does not get this fix: Mono has no separate writable copy
        var framework = typeof(PlatformTriple).Assembly.GetCustomAttribute<TargetFrameworkAttribute>()!.FrameworkName;
        return framework.StartsWith(".NETCoreApp", StringComparison.Ordinal) ? RunWritableCopy() : 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWritableCopy()
    {
        var system = new RecordingSystem(PlatformTriple.CreateCurrentSystem());
        var arch = PlatformTriple.CreateCurrentArchitecture(system);
        var triple = new PlatformTriple(arch, system, PlatformTriple.CreateCurrentRuntime(system, arch));
        var code = Marshal.AllocHGlobal(0x3000); // stands in for a method body, its writable copy and the patch
        for (var i = 0; i < 0x3000; i++) Marshal.WriteByte(code, i, 0x90); // nop: CreateNativeDetour decodes the body
        IntPtr copy = code + 0x1000, to = code + 0x2000;

        var failed = 0;
        foreach (var native in new[] { false, true })
        foreach (var rw in new[] { copy, code })
        {
            const PatchTargetKind none = (PatchTargetKind)(-1);
            system.Watched[code] = system.Watched[copy] = none;
            if (native) GC.SuppressFinalize(triple.CreateNativeDetour(code, to, -1, rw).Simple);
            else GC.SuppressFinalize(triple.CreateSimpleDetour(code, to, -1, rw)); // its finalizer would undo it
            var expected = rw == code ? PatchTargetKind.Executable : PatchTargetKind.ReadOnly;
            var ok = system.Watched[rw] == expected && system.Watched[rw == code ? copy : code] == none;
            if (!ok) failed++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} writable copy: {(native ? "CreateNativeDetour" : "CreateSimpleDetour")} {(rw == code ? "in place" : "through the copy")} asked for {system.Watched[rw]}, expected {expected}");
        }
        return failed == 0 ? 0 : 1;
    }

    private static long Allocate()
    {
        var alloc = new QueryingPagedMemoryAllocator(new FakeOs());
        var request = new PositionedAllocationRequest(unchecked((IntPtr)FakeOs.Target), unchecked((IntPtr)(FakeOs.Target - int.MaxValue)), unchecked((IntPtr)(FakeOs.Target + int.MaxValue)),
            new AllocationRequest(64) { Alignment = 8, Executable = true });
        return alloc.TryAllocateInRange(request, out var mem) ? (long)mem.BaseAddress : -1;
    }
}
