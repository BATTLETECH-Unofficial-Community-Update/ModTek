using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using HarmonyLib;

// Regression test for SharedGenericDetourFactory: a patch on generic code over reference types has to survive tiered
// compilation, and the code has to see its real type argument. Without the factory both fail (BattleTech-UCU #103).
public class Base { }
public class A : Base { }
public class B : Base { }
public class C : Base { }
public enum E1 { X }
public enum E2 { X }
public struct Big { public long N, D, Pad1, Pad2; public string Name; }

public class Plain
{
    [MethodImpl(MethodImplOptions.NoInlining)] public static string Control() => "plain";
    [MethodImpl(MethodImplOptions.NoInlining)] public static string Static<T>() => typeof(T).Name;
    [MethodImpl(MethodImplOptions.NoInlining)] public string Instance<T>(int a, double b) => typeof(T).Name + a + b;
    [MethodImpl(MethodImplOptions.NoInlining)] public static Big BigStatic<T>(int a) => new() { N = a, D = 9, Name = typeof(T).Name };
    [MethodImpl(MethodImplOptions.NoInlining)] public static T Make<T>() where T : class => null;
    public static string Small<T>() => typeof(T).Name;
    public static string SmallUsed<T>() => typeof(T).Name;
}

public class G<T>
{
    public string Built;
    [MethodImpl(MethodImplOptions.NoInlining)] public G() { Built = typeof(T).Name; }
    public string Property { [MethodImpl(MethodImplOptions.NoInlining)] get => typeof(T).Name; }
    [MethodImpl(MethodImplOptions.NoInlining)] public string Instance() => typeof(T).Name;
    [MethodImpl(MethodImplOptions.NoInlining)] public virtual string Virtual(int a, string b) => typeof(T).Name + a + b;
    [MethodImpl(MethodImplOptions.NoInlining)] public static string Static(T a, float b) => typeof(T).Name + b;
    [MethodImpl(MethodImplOptions.NoInlining)] public Big BigInstance(int a) => new() { N = a, D = 9, Name = typeof(T).Name };
    [MethodImpl(MethodImplOptions.NoInlining)] public static Big BigStatic(int a) => new() { N = a, D = 9, Name = typeof(T).Name };
    [MethodImpl(MethodImplOptions.NoInlining)] public string Method<U>(int a) => typeof(T).Name + "/" + typeof(U).Name;
    [MethodImpl(MethodImplOptions.NoInlining)] public string Many(int a, int b, int c, int d, int e, double f, string g) => typeof(T).Name + a + b + c + d + e + f + g;
    [MethodImpl(MethodImplOptions.NoInlining)] public string Throws() => throw new InvalidOperationException(typeof(T).Name);
    [MethodImpl(MethodImplOptions.NoInlining)] public string Transpiled() => typeof(T).Name + "old";
    [MethodImpl(MethodImplOptions.NoInlining)] public string State() => typeof(T).Name;
    [MethodImpl(MethodImplOptions.NoInlining)] public string Unused() => typeof(T).Name;
    [MethodImpl(MethodImplOptions.NoInlining)] public string Two() => typeof(T).Name;
    [MethodImpl(MethodImplOptions.NoInlining)] public string Cycle() => typeof(T).Name;
    [MethodImpl(MethodImplOptions.NoInlining)] public string Late() => typeof(T).Name;
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)] public string Flagged() => typeof(T).Name;
    public string Small() => typeof(T).Name;
}

public class Constrained<T> where T : Base
{
    [MethodImpl(MethodImplOptions.NoInlining)] public string Instance() => typeof(T).Name;
    [MethodImpl(MethodImplOptions.NoInlining)] public static string Static() => typeof(T).Name;
}

public struct GenericStruct<T>
{
    public int Value;
    [MethodImpl(MethodImplOptions.NoInlining)] public string Instance(int a) => typeof(T).Name + Value + a;
}

public class Derived : G<A>
{
    public override string Virtual(int a, string b) => "D" + base.Virtual(a, b);
}

public static class Patches
{
    public static void Tag(ref string __result) => __result += "+";
    public static void Tag2(ref string __result) => __result += "#";
    public static void TagBig(ref Big __result) => __result.Name += "+";
    public static void TagOfObject(G<object> __instance, ref string __result) => __result += __instance == null ? "null" : "+";
    public static void TagBuilt(object __instance) => Traverse.Create(__instance).Field("Built").SetValue(Traverse.Create(__instance).Field("Built").GetValue() + "+");
    public static int ListAdds;
    public static void CountAdd() => Interlocked.Increment(ref ListAdds);
    public static void MakeA(ref A __result) => __result = new A();
    public static bool StatePrefix(out int __state) { __state = 7; return true; }
    public static void StatePostfix(int __state, ref string __result) => __result += __state;
    public static Exception Swallow(Exception __exception, ref string __result) { __result = "caught " + __exception.Message; return null; }
    public static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> code) =>
        code.Select(i => i.opcode == OpCodes.Ldstr && (string)i.operand == "old" ? new CodeInstruction(OpCodes.Ldstr, "new") : i);
}

public static class Program
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
    private static readonly ConcurrentQueue<string> Log = new();
    private static int s_fails;

    public static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (ctx, name) => args.Where(Directory.Exists).Select(d => Path.GetFullPath(Path.Combine(d, name.Name + ".dll"))).Where(File.Exists).Select(ctx.LoadFromAssemblyPath).FirstOrDefault();
        return Run(args.Contains("log"));
    }

    // separate method: Harmony types must not be resolved before the Resolving handler is in place
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(bool logOnly)
    {
        Console.WriteLine($"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}");
        var platform = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName("ModTek.Preloader.Platform.CoreCLR10"));
        platform.GetType("ModTek.Preloader.Harmony12X.SharedGenericDetourFactory", true)
            .GetMethod("Install", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] { !logOnly, (Action<string>)Log.Enqueue });
        if (logOnly) LogOnly(); else Dispatch();
        foreach (var line in Log) Console.WriteLine("  " + line);
        Console.WriteLine(s_fails == 0 ? "ALL PASS" : s_fails + " FAILED");
        return s_fails;
    }

    private static void Check(string name, string expected, string actual)
    {
        if (expected == actual) { Console.WriteLine($"PASS {name}: {actual}"); return; }
        Console.WriteLine($"FAIL {name}: {actual}, expected {expected}");
        s_fails++;
    }

    private static HarmonyMethod P(string name) => new(typeof(Patches).GetMethod(name));
    private static MethodInfo M(Type type, string name, params Type[] args) { var m = type.GetMethod(name, All); return args.Length == 0 ? m : m.MakeGenericMethod(args); }

    // enough calls and time for every tier
    private static void Warm(params Func<string>[] calls)
    {
        for (var r = 0; r < 12; r++) { foreach (var call in calls) for (var i = 0; i < 2000; i++) call(); Thread.Sleep(200); }
    }

    private static void Dispatch()
    {
        var h = new Harmony("test.one"); var h2 = new Harmony("test.two");
        G<A> ga = new(), ga2 = new(); G<B> gb = new(); G<C> gc = new(); G<int> gi = new(); G<long> gl = new();
        G<KeyValuePair<A, int>> gk = new(); G<KeyValuePair<B, int>> gk2 = new();
        var plain = new Plain(); Constrained<A> ca = new(); Constrained<B> cb = new(); var derived = new Derived();
        string Text(Big b) => b.Name + b.N + b.D;
        var cases = new (string Name, MethodBase Method, Action<MethodBase> Patch, Func<string> A, string WantA, Func<string> B, string WantB)[]
        {
            ("control", M(typeof(Plain), "Control"), null, Plain.Control, "plain+", null, null),
            ("class instance", M(typeof(G<A>), "Instance"), null, ga.Instance, "A+", gb.Instance, "B+"),
            ("class virtual", M(typeof(G<A>), "Virtual"), null, () => ga.Virtual(1, "x"), "A1x+", () => gb.Virtual(1, "x"), "B1x+"),
            ("base call", M(typeof(G<A>), "Virtual"), _ => { }, () => derived.Virtual(1, "x"), "DA1x+", null, null),
            ("class static", M(typeof(G<A>), "Static"), null, () => G<A>.Static(null, 1.5f), "A1.5+", () => G<B>.Static(null, 2.5f), "B2.5+"),
            ("class property", M(typeof(G<A>), "get_Property"), null, () => ga.Property, "A+", () => gb.Property, "B+"),
            ("class many arguments", M(typeof(G<A>), "Many"), null, () => ga.Many(1, 2, 3, 4, 5, 6.5, "x"), "A123456.5x+", () => gb.Many(1, 2, 3, 4, 5, 6.5, "x"), "B123456.5x+"),
            ("class big result", M(typeof(G<A>), "BigInstance"), m => h.Patch(m, postfix: P("TagBig")), () => Text(ga.BigInstance(7)), "A+79", () => Text(gb.BigInstance(8)), "B+89"),
            ("class static big result", M(typeof(G<A>), "BigStatic"), m => h.Patch(m, postfix: P("TagBig")), () => Text(G<A>.BigStatic(7)), "A+79", () => Text(G<B>.BigStatic(8)), "B+89"),
            ("constructor", typeof(G<A>).GetConstructor(Type.EmptyTypes), m => h.Patch(m, postfix: P("TagBuilt")), () => new G<A>().Built, "A+", () => new G<B>().Built, "B+"),
            ("constrained instance", M(typeof(Constrained<A>), "Instance"), null, ca.Instance, "A+", cb.Instance, "B+"),
            ("constrained static", M(typeof(Constrained<A>), "Static"), null, Constrained<A>.Static, "A+", Constrained<B>.Static, "B+"),
            ("class of int", M(typeof(G<int>), "Instance"), null, gi.Instance, "Int32+", gl.Instance, "Int64"),
            ("class of struct with reference", M(typeof(G<KeyValuePair<A, int>>), "Instance"), null, gk.Instance, "KeyValuePair`2+", gk2.Instance, "KeyValuePair`2+"),
            ("struct", M(typeof(GenericStruct<A>), "Instance"), null, () => new GenericStruct<A> { Value = 3 }.Instance(1), "A31+", () => new GenericStruct<B> { Value = 4 }.Instance(1), "B41+"),
            ("method static", M(typeof(Plain), "Static", typeof(A)), null, Plain.Static<A>, "A+", Plain.Static<B>, "B+"),
            ("method instance", M(typeof(Plain), "Instance", typeof(A)), null, () => plain.Instance<A>(1, 2.5), "A12.5+", () => plain.Instance<B>(1, 2.5), "B12.5+"),
            ("method static big result", M(typeof(Plain), "BigStatic", typeof(A)), m => h.Patch(m, postfix: P("TagBig")), () => Text(Plain.BigStatic<A>(7)), "A+79", () => Text(Plain.BigStatic<B>(8)), "B+89"),
            ("method static of enum", M(typeof(Plain), "Static", typeof(E1)), null, Plain.Static<E1>, "E1+", Plain.Static<E2>, "E2"),
            ("method on generic class", M(typeof(G<A>), "Method", typeof(A)), null, () => ga.Method<A>(1), "A/A+", () => gb.Method<C>(1), "B/C+"),
            ("small class method", M(typeof(G<A>), "Small"), null, () => ga.Small(), "A+", () => gb.Small(), "B+"),
            ("small method", M(typeof(Plain), "Small", typeof(A)), null, () => Plain.Small<A>(), "A+", () => Plain.Small<B>(), "B+"),
            ("flagged by the injector", M(typeof(G<A>), "Flagged"), null, ga.Flagged, "A+", gb.Flagged, "B+"),
            ("finalizer", M(typeof(G<A>), "Throws"), m => h.Patch(m, finalizer: P("Swallow")), ga.Throws, "caught A", gb.Throws, "caught B"),
            ("transpiler", M(typeof(G<A>), "Transpiled"), m => h.Patch(m, transpiler: P("Transpile")), ga.Transpiled, "Anew", gb.Transpiled, "Bnew"),
            ("__state", M(typeof(G<A>), "State"), m => h.Patch(m, P("StatePrefix"), P("StatePostfix")), ga.State, "A7", gb.State, "B7"),
            ("patched on a type the game never uses", M(typeof(G<object>), "Unused"), m => h.Patch(m, postfix: P("TagOfObject")), ga.Unused, "A+", gb.Unused, "B+"),
            ("ref result of another type", M(typeof(Plain), "Make", typeof(A)), m => h.Patch(m, postfix: P("MakeA")), () => Plain.Make<A>()?.GetType().Name ?? "null", "A", () => ((object)Plain.Make<B>())?.GetType().Name ?? "null", "null"),
        };
        foreach (var c in cases) if (c.Patch == null) h.Patch(c.Method, postfix: P("Tag")); else c.Patch(c.Method);
        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var c in cases)
            {
                var when = pass == 0 ? "" : ", recompiled";
                Check(c.Name + when, c.WantA, c.A());
                if (c.B != null) Check(c.Name + ", other type" + when, c.WantB, c.B());
            }
            if (pass == 0) Warm(cases.SelectMany(c => new[] { c.A, c.B }).Where(f => f != null).ToArray());
        }

        string All3() => $"{ga.Two()} {gb.Two()} {gc.Two()}";
        MethodInfo twoA = M(typeof(G<A>), "Two"), twoB = M(typeof(G<B>), "Two");
        h.Patch(twoA, postfix: P("Tag")); Check("one type patched", "A+ B+ C+", All3());
        h2.Patch(twoB, postfix: P("Tag2")); Check("second type by another mod", "A+ B# C+#", All3());
        Warm(ga.Two, gb.Two, gc.Two); Check("both, recompiled", "A+ B# C+#", All3());
        h.Unpatch(twoA, HarmonyPatchType.All, "test.one"); Check("first unpatched", "A# B# C#", All3());
        h2.Unpatch(twoB, HarmonyPatchType.All, "test.two"); Check("all unpatched", "A B C", All3());
        h.Patch(twoB, postfix: P("Tag")); Check("patched again", "A+ B+ C+", All3());

        Warm(ga.Late, gb.Late); h.Patch(M(typeof(G<A>), "Late"), postfix: P("Tag")); Check("patched after recompiling", "A+ B+", ga.Late() + " " + gb.Late());
        Warm(ga.Late, gb.Late); Check("patched after recompiling, later", "A+ B+", ga.Late() + " " + gb.Late());

        Warm(() => Plain.SmallUsed<B>()); h.Patch(M(typeof(Plain), "SmallUsed", typeof(A)), postfix: P("Tag"));
        Func<string> smallA = () => Plain.SmallUsed<A>(), smallB = () => Plain.SmallUsed<B>(); Warm(smallA, smallB);
        Check("small method, patched after it was optimized", "A+ B+", smallA() + " " + smallB());

        var cycle = M(typeof(G<A>), "Cycle"); var wrong = 0;
        for (var i = 0; i < 300; i++)
        {
            h.Patch(cycle, postfix: P("Tag")); for (var k = 0; k < 20; k++) if (ga.Cycle() != "A+" || gb.Cycle() != "B+") wrong++;
            h.Unpatch(cycle, HarmonyPatchType.All, "test.one"); for (var k = 0; k < 20; k++) if (ga.Cycle() != "A" || gb.Cycle() != "B") wrong++;
        }
        Check("300 times patched and unpatched, wrong results", "0", wrong.ToString());

        // first calls from many threads at once: the copies are built then
        wrong = 0;
        var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() => { for (var i = 0; i < 300000; i++) if (gc.Instance() != "C+" || Plain.Static<C>() != "C+" || ga2.Instance() != "A+") Interlocked.Increment(ref wrong); })).ToArray();
        foreach (var t in threads) t.Start(); foreach (var t in threads) t.Join();
        Check("8 threads, wrong results", "0", wrong.ToString());
        // Harmony and MonoMod call this one themselves while they build a copy of it.
        // Last, because MonoMod cannot remove such a patch, with or without the factory
        var add = typeof(List<string>).GetMethod("Add"); h.Patch(add, postfix: P("CountAdd"));
        var list = new List<B>(); Warm(() => { list.Add(null); return null; });
        Check("method used to build its own copies", "True", (list.Count == 24000 && Patches.ListAdds >= 24000).ToString());
        Thread.Sleep(300);
        Check("lost or failed", "", string.Join("; ", Log.Where(l => !l.Contains("] kept"))));
        Check("logged with its mod", "True", Log.Any(l => l.Contains("G<B>::Two") && l.Contains("test.two (SharedGenericDetourTest: Patches.Tag2)")).ToString());
    }

    private static void LogOnly()
    {
        var h = new Harmony("test.one"); var ga = new G<A>(); var gi = new G<int>();
        h.Patch(M(typeof(G<A>), "Instance"), postfix: P("Tag")); h.Patch(M(typeof(G<A>), "Flagged"), postfix: P("Tag")); h.Patch(M(typeof(G<int>), "Instance"), postfix: P("Tag")); h.Patch(M(typeof(Plain), "Control"), postfix: P("Tag"));
        Thread.Sleep(300); Check("no LOST line before a recompile", "0", Log.Count(l => l.Contains("LOST")).ToString());
        Warm(ga.Instance, ga.Flagged, gi.Instance, Plain.Control);
        Check("patch is lost", "A", ga.Instance()); Check("flagged by the injector", "A+", ga.Flagged());
        Check("one LOST line", "1", Log.Count(l => l.Contains("LOST") && l.Contains("G<A>::Instance") && l.Contains("test.one (")).ToString());
        Check("one AT RISK line", "1", Log.Count(l => l.Contains("AT RISK")).ToString());
        Check("lines", "3", Log.Count.ToString());
    }
}
