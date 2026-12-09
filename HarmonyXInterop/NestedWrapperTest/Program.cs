using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;

// Regression test for HarmonyXInterop's WrapperClassBuilder on CoreCLR: a prefix declared in a nested type needs a wrapper whose
// enclosing types exist (v5.0.1-UCU defined them but never created them: TypeLoadException, 31 mods skipped).
public static class Outer { public static class Mid { public static class Inner { public static bool Prefix(int a, ref int b) { b = a + 1; return true; } } } }
public static class Flat { public static bool Prefix(int a) { return true; } }

public static class Program
{
    // args: <dir with the built HarmonyXInterop.dll> <dir with its CoreCLR dependencies (MonoMod.Utils ...)>
    public static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            foreach (var d in args) { var p = Path.Combine(d, name.Name + ".dll"); if (File.Exists(p)) return ctx.LoadFromAssemblyPath(p); }
            return null;
        };
        var hxi = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(Path.Combine(args[0], "HarmonyXInterop.dll")));
        var create = hxi.GetType("HarmonyXInterop.WrapperClassBuilder", true).GetMethod("CreatePrefixWrapper", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        var fails = 0;
        foreach (var (label, m) in new[] { ("flat", typeof(Flat).GetMethod("Prefix")), ("nested", typeof(Outer.Mid.Inner).GetMethod("Prefix")) })
        {
            try
            {
                var wrapper = (MethodInfo)create.Invoke(null, new object[] { m });
                if (wrapper.DeclaringType.FullName != m.DeclaringType.FullName) throw new Exception("wrapper type " + wrapper.DeclaringType.FullName + " is not " + m.DeclaringType.FullName);
                for (var e = wrapper.DeclaringType; e != null; e = e.DeclaringType) { } // loads every enclosing type, as HarmonyLib's TypeNameHelper does
                if (label == "nested")
                {
                    var a = new object[] { 4, 0, true };
                    var ran = (bool)wrapper.Invoke(null, a);
                    if (!ran || (int)a[1] != 5) throw new Exception("the wrapper did not run the original prefix: b=" + a[1]);
                }
                Console.WriteLine("PASS " + label + ": " + wrapper.DeclaringType.FullName);
            }
            catch (Exception ex)
            {
                var x = ex is TargetInvocationException ? ex.InnerException : ex;
                Console.WriteLine("FAIL " + label + ": " + x.GetType().Name + ": " + x.Message);
                fails++;
            }
        }
        return fails;
    }
}
