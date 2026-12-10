using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using MonoMod.Core.Platforms;
using MonoMod.Core.Platforms.Memory;

// Regression test for MonoModCorePatch.targets (BTUCU-Internal#70): MonoMod.Core 1.3.6 spins forever in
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
        return 0;
    }

    private static long Allocate()
    {
        var alloc = new QueryingPagedMemoryAllocator(new FakeOs());
        var request = new PositionedAllocationRequest(unchecked((IntPtr)FakeOs.Target), unchecked((IntPtr)(FakeOs.Target - int.MaxValue)), unchecked((IntPtr)(FakeOs.Target + int.MaxValue)),
            new AllocationRequest(64) { Alignment = 8, Executable = true });
        return alloc.TryAllocateInRange(request, out var mem) ? (long)mem.BaseAddress : -1;
    }
}
