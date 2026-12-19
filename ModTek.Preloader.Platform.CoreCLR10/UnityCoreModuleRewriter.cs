using System;
using System.IO;
using ModTek.Common.Globals;
using ModTek.Common.Utils;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ModTek.Preloader;

// Unity 7 changed UnityEngine.CoreModule in two ways that break mods built against Unity 2018:
//  1. UnityEngine.Input moved to UnityEngine.InputLegacyModule with no type forwarder left behind, so any mod method that
//     touches Input throws TypeLoadException when it is compiled. The rewrite adds the forwarder.
//  2. Block-compressed textures (DXT1/5, BC4/5/7, crunched) must have sizes divisible by 4. Unity 2018 accepted any size,
//     and mods create e.g. a 2x2 DXT5 texture before LoadImage. The rewrite demotes such textures to RGBA32 (BC6H is HDR and
//     is left alone).
// The rewritten copy goes to AssembliesShimmed\UnityEngine.CoreModule.dll. BattleHinge puts AssembliesShimmed ahead
// of Managed\ on CoreCLR APP_PATHS (`7000.override`), so the runtime loads that file in place of
// Managed\UnityEngine.CoreModule.dll if it exists when CoreModule first loads later in the preloader. It must
// therefore be written right after ShimCacheManifest has (possibly) wiped or pruned that folder and before anything
// loads a game assembly. A copy written any later is only used by the next start.
internal static class UnityCoreModuleRewriter
{
    private const string FileName = "UnityEngine.CoreModule.dll";
    private const string BlockSafeFormat = "PortBlockSafeFormat";

    // TextureFormat values stored in 4x4 blocks: DXT1, DXT5, BC4, BC5, BC7, DXT1Crunched, DXT5Crunched.
    private static readonly int[] BlockFormats = [10, 12, 26, 27, 25, 28, 29];

    internal static void EnsureRewritten()
    {
        try
        {
            var core = Path.Combine(Paths.ManagedDirectory, FileName);
            var legacy = Path.Combine(Paths.ManagedDirectory, "UnityEngine.InputLegacyModule.dll");
            if (!File.Exists(core) || !File.Exists(legacy))
            {
                Logger.Main.Log($"CoreModule rewrite skipped: no {FileName} or UnityEngine.InputLegacyModule.dll in `{FileUtils.GetRelativePath(Paths.ManagedDirectory)}`.");
                return;
            }

            // A new ModTek version invalidates the shim cache, which wipes the folder; a game update changes the source.
            var cached = Path.Combine(Paths.AssembliesShimmedDirectory, FileName);
            var stampFile = cached + ".source";
            var source = new FileInfo(core);
            var stamp = $"{source.Length}|{source.LastWriteTimeUtc.Ticks}";
            if (File.Exists(cached) && File.Exists(stampFile) && File.ReadAllText(stampFile) == stamp)
            {
                Logger.Main.Log($"CoreModule rewrite is up to date: `{FileUtils.GetRelativePath(cached)}`.");
                return;
            }

            using (var resolver = new DefaultAssemblyResolver())
            {
                resolver.AddSearchDirectory(Paths.ManagedDirectory);
                var readerParameters = new ReaderParameters { AssemblyResolver = resolver };
                using var input = ModuleDefinition.ReadModule(legacy, readerParameters);
                using var module = ModuleDefinition.ReadModule(core, readerParameters);
                var forwarded = ForwardInput(module, input);
                var textures = AllowAnyCompressedSize(module);
                if (!forwarded && !textures)
                {
                    return;
                }
                Directory.CreateDirectory(Paths.AssembliesShimmedDirectory);
                module.Write(cached + ".tmp");
            }
            File.Delete(cached);
            File.Move(cached + ".tmp", cached);
            File.WriteAllText(stampFile, stamp);
            Logger.Main.Log($"CoreModule rewritten to `{FileUtils.GetRelativePath(cached)}`.");
        }
        catch (Exception e)
        {
            Logger.Main.Log($"CoreModule rewrite failed, mods touching UnityEngine.Input or small compressed textures will break: {e}");
        }
    }

    private static bool ForwardInput(ModuleDefinition module, ModuleDefinition input)
    {
        foreach (var type in module.Types)
        {
            if (type.FullName == "UnityEngine.Input")
            {
                Logger.Main.Log("\tUnityEngine.Input forwarder not needed: CoreModule defines Input.");
                return false;
            }
        }
        foreach (var type in module.ExportedTypes)
        {
            if (type.FullName == "UnityEngine.Input")
            {
                Logger.Main.Log("\tUnityEngine.Input forwarder already present.");
                return false;
            }
        }
        var target = new AssemblyNameReference(input.Assembly.Name.Name, input.Assembly.Name.Version);
        module.AssemblyReferences.Add(target);
        module.ExportedTypes.Add(new ExportedType("UnityEngine", "Input", module, target) { Attributes = TypeAttributes.Forwarder });
        Logger.Main.Log($"\tAdded type forwarder UnityEngine.Input -> {target.Name}.");
        return true;
    }

    private static bool AllowAnyCompressedSize(ModuleDefinition module)
    {
        var texture2D = module.GetType("UnityEngine.Texture2D");
        if (texture2D == null)
        {
            Logger.Main.Log("\tTexture size fix skipped: no UnityEngine.Texture2D.");
            return false;
        }
        foreach (var method in texture2D.Methods)
        {
            if (method.Name == BlockSafeFormat)
            {
                Logger.Main.Log("\tTexture size fix already present.");
                return false;
            }
        }

        // the one internal constructor (int width, int height, TextureFormat format, ...) that calls Texture's constructor
        MethodDefinition ctor = null;
        var found = 0;
        foreach (var method in texture2D.Methods)
        {
            if (!method.IsConstructor || method.IsStatic || !method.HasBody || method.Parameters.Count < 3)
            {
                continue;
            }
            if (method.Parameters[0].ParameterType.FullName != "System.Int32"
                || method.Parameters[1].ParameterType.FullName != "System.Int32"
                || method.Parameters[2].ParameterType.FullName != "UnityEngine.TextureFormat")
            {
                continue;
            }
            foreach (var instruction in method.Body.Instructions)
            {
                if (instruction.OpCode == OpCodes.Call
                    && instruction.Operand is MethodReference { Name: ".ctor" } callee
                    && callee.DeclaringType.FullName == "UnityEngine.Texture")
                {
                    ctor = method;
                    found++;
                    break;
                }
            }
        }
        if (found != 1)
        {
            Logger.Main.Log($"\tTexture size fix skipped: found {found} matching Texture2D constructors, expected 1.");
            return false;
        }

        var format = ctor.Parameters[2].ParameterType;
        var helper = new MethodDefinition(BlockSafeFormat, MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, format);
        helper.Parameters.Add(new ParameterDefinition("width", ParameterAttributes.None, module.TypeSystem.Int32));
        helper.Parameters.Add(new ParameterDefinition("height", ParameterAttributes.None, module.TypeSystem.Int32));
        helper.Parameters.Add(new ParameterDefinition("format", ParameterAttributes.None, format));
        var il = helper.Body.GetILProcessor();
        var keep = il.Create(OpCodes.Ldarg_2);
        var demote = il.Create(OpCodes.Ldc_I4_4); // RGBA32
        // if (((width | height) & 3) == 0) return format;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Or);
        il.Emit(OpCodes.Ldc_I4_3);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Brfalse, keep);
        foreach (var blockFormat in BlockFormats)
        {
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldc_I4, blockFormat);
            il.Emit(OpCodes.Beq, demote);
        }
        il.Append(keep);
        il.Emit(OpCodes.Ret);
        il.Append(demote);
        il.Emit(OpCodes.Ret);
        texture2D.Methods.Add(helper);

        // format = PortBlockSafeFormat(width, height, format); at the top of the constructor
        var body = ctor.Body.GetILProcessor();
        var first = ctor.Body.Instructions[0];
        body.InsertBefore(first, body.Create(OpCodes.Ldarg, ctor.Parameters[0]));
        body.InsertBefore(first, body.Create(OpCodes.Ldarg, ctor.Parameters[1]));
        body.InsertBefore(first, body.Create(OpCodes.Ldarg, ctor.Parameters[2]));
        body.InsertBefore(first, body.Create(OpCodes.Call, helper));
        body.InsertBefore(first, body.Create(OpCodes.Starg, ctor.Parameters[2]));
        Logger.Main.Log($"\tAdded the block-compressed texture size fix to {ctor.FullName}.");
        return true;
    }
}
