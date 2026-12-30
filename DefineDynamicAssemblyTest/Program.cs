using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

// AppDomain.DefineDynamicAssembly does not exist on .NET 10 (BattleTech-UCU#205): the shim step must retarget a mod's call.
public static class Program
{
    private static MethodInfo s_patch;
    private static int s_fails;

    // args: <lib folder of the built ModTek, next to Shimmers> [mod.dll ...]
    public static int Main(string[] args)
    {
        var lib = Path.GetFullPath(args[0]);
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            var p = Path.Combine(lib, name.Name + ".dll");
            return File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null;
        };
        s_patch = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(lib, "..", "Shimmers", "ModTek.Preloader.Platform.CoreCLR10.CompatShimmer.dll"))
            .GetType("ModTek.Preloader.Platform.CoreCLR10.CompatShimmer.CoreClrCompatRewriter", true)
            .GetMethod("Patch", BindingFlags.Static | BindingFlags.NonPublic);
        Run(args.Skip(1).ToArray());
        Console.WriteLine(s_fails == 0 ? "ALL PASS" : s_fails + " FAILED");
        return s_fails;
    }

    [MethodImpl(MethodImplOptions.NoInlining)] // Cecil types bind only after the resolver is set
    private static void Run(string[] mods)
    {
        Check("control: the unpatched call throws MissingMethodException", Call(Mod("Control", true)) is MissingMethodException);

        var caller = Mod("Caller", true);
        Check("a caller is changed", Patch(caller));
        Check("the patched call returns a dynamic assembly", Call(caller) is AssemblyBuilder b && b.GetName().Name == "Generated");
        Check("a generated type can implement an internal interface of the mod", ImplementsHidden(caller) == null);
        Check("a second pass changes nothing", !Patch(caller));
        Check("a mod without the call is left alone", !Patch(Mod("Other", false)));

        foreach (var path in mods)
        {
            using var assembly = AssemblyDefinition.ReadAssembly(path);
            var before = CountOldCalls(assembly);
            Patch(assembly);
            Check($"{Path.GetFileName(path)}: {before} old call(s) before, none after", before > 0 && CountOldCalls(assembly) == 0);
            assembly.Write(new MemoryStream());
        }
    }

    private static bool Patch(AssemblyDefinition assembly) => (bool)s_patch.Invoke(null, new object[] { assembly });

    private static int CountOldCalls(AssemblyDefinition assembly) => assembly.MainModule.GetTypes()
        .SelectMany(t => t.Methods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
        .Count(i => i.Operand is MethodReference { Name: "DefineDynamicAssembly", DeclaringType.FullName: "System.AppDomain" });

    // What GenerateType does with the assembly: a public type with one of the mod's internal interfaces. Null, or the error.
    private static Exception ImplementsHidden(AssemblyDefinition definition)
    {
        using var stream = new MemoryStream();
        definition.Write(stream);
        var mod = Assembly.Load(stream.ToArray());
        var builder = (AssemblyBuilder)mod.GetType("Mod", true).GetMethod("Make").Invoke(null, null);
        var hidden = mod.GetType("IHidden", true);
        try
        {
            var type = builder.DefineDynamicModule("MainModule").DefineType("Generated", System.Reflection.TypeAttributes.Public, typeof(object), new[] { hidden }).CreateType();
            return hidden.IsAssignableFrom(type) ? null : new InvalidOperationException("the interface is missing");
        }
        catch (TypeLoadException e)
        {
            Console.WriteLine("     " + e.Message);
            return e;
        }
    }

    // The result of Mod.Make, or the exception it threw.
    private static object Call(AssemblyDefinition definition)
    {
        using var stream = new MemoryStream();
        definition.Write(stream);
        try
        {
            return Assembly.Load(stream.ToArray()).GetType("Mod", true).GetMethod("Make").Invoke(null, null);
        }
        catch (TargetInvocationException e)
        {
            return e.InnerException;
        }
    }

    // A .NET Framework assembly (it references mscorlib) with the call AccessExtensionPatcher.GenerateType makes.
    private static AssemblyDefinition Mod(string name, bool calls)
    {
        var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(name, new Version(1, 0)), name, ModuleKind.Dll);
        var module = assembly.MainModule;
        var mscorlib = new AssemblyNameReference("mscorlib", new Version(4, 0, 0, 0)) { PublicKeyToken = new byte[] { 0xb7, 0x7a, 0x5c, 0x56, 0x19, 0x34, 0xe0, 0x89 } };
        module.AssemblyReferences.Add(mscorlib);
        TypeReference Ref(string ns, string type, bool value = false) => new(ns, type, module, mscorlib, value);
        var obj = Ref("System", "Object");
        var str = module.TypeSystem.String;
        var appDomain = Ref("System", "AppDomain");
        var assemblyName = Ref("System.Reflection", "AssemblyName");
        var builder = Ref("System.Reflection.Emit", "AssemblyBuilder");

        var type = new TypeDefinition("", "Mod", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Class, obj);
        var make = new MethodDefinition("Make", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, obj);
        var il = make.Body.GetILProcessor();
        if (calls)
        {
            var define = new MethodReference("DefineDynamicAssembly", builder, appDomain) { HasThis = true };
            define.Parameters.Add(new ParameterDefinition(assemblyName));
            define.Parameters.Add(new ParameterDefinition(Ref("System.Reflection.Emit", "AssemblyBuilderAccess", true)));
            var ctor = new MethodReference(".ctor", module.TypeSystem.Void, assemblyName) { HasThis = true };
            ctor.Parameters.Add(new ParameterDefinition(str));
            il.Emit(CecilOpCodes.Call, new MethodReference("get_CurrentDomain", appDomain, appDomain));
            il.Emit(CecilOpCodes.Ldstr, "Generated");
            il.Emit(CecilOpCodes.Newobj, ctor);
            il.Emit(CecilOpCodes.Ldc_I4_1); // Run
            il.Emit(CecilOpCodes.Callvirt, define);
        }
        else
        {
            il.Emit(CecilOpCodes.Ldnull);
        }
        il.Emit(CecilOpCodes.Ret);
        type.Methods.Add(make);
        module.Types.Add(type);
        module.Types.Add(new TypeDefinition("", "IHidden", Mono.Cecil.TypeAttributes.NotPublic | Mono.Cecil.TypeAttributes.Interface | Mono.Cecil.TypeAttributes.Abstract));
        // the shim step always reads an image, and only a read module lists its member references
        var image = new MemoryStream();
        assembly.Write(image);
        image.Position = 0;
        return AssemblyDefinition.ReadAssembly(image);
    }

    private static void Check(string what, bool ok)
    {
        if (!ok) s_fails++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
    }
}
