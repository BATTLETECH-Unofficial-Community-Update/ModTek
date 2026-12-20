using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ModTekInjector;

internal static class Injector
{
    private const string MODTEK_INIT_TYPE = "ModTek.ModTek";
    private const string MODTEK_INIT_METHOD = "Init";

    private const string GAME_HOOK_TYPE = "BattleTech.Main";
    private const string GAME_HOOK_METHOD = "Start";

    // Mono-era mods set these static readonly fields with FieldInfo.SetValue. Mono allows that; CoreCLR throws
    // FieldAccessException on every such write (SetValue runs the type initializer first), and CustomAmmoCategories'
    // write is uncaught in its Init. Clearing initonly lets the writes succeed on both runtimes and stops the JIT from
    // folding the old value into code compiled before a mod changes it.
    private static readonly (string Type, string Field)[] WRITABLE_STATIC_FIELDS =
    [
        ("BattleTech.Rendering.FootstepManager", "maxDecals"), // CustomAmmoCategories (1023), ScorchedEarth (mod.json MaxDecals)
        ("WwiseDefinitions", "PERSISTENT_BANK_IDS"), // CustomVoices, CommanderPortraitLoader
    ];

    // Game generic classes whose Harmony patches must not be lost. CoreCLR recompiles a hot method from its original IL
    // (tiered compilation), which silently drops a patch on a generic class, and it may inline a small method into its
    // callers. Each entry's methods are compiled once, fully optimized, and never inlined.
    // Add a class only if its patched methods behave the same for every type argument the game uses: reference-type
    // instantiations share one body, so a patch on Foo<A> also runs for Foo<B> with T bound to A. Some mods count on
    // that, so do not narrow a patch to the type argument it names without reading what the patch does.
    private static readonly string[] PATCHABLE_GENERIC_TYPES =
    [
        "HBS.Data.DictionaryStore`1", // CustomUnits, on MechDef: without it vehicle salvage throws and comes up empty
        // JwTweaks and others, on GameInstanceSave (the only type the game saves this way): without these, saves written
        // later in a session mix the old and new formats and cannot be read back
        "BattleTech.Save.Core.SaveBlock`1",
        "BattleTech.Save.Core.MultiReadSaveBlock`1",
        // CustomAmmoCategories and CustomLocalization patch OnLoadedWithText on WeaponDef only, to see the text of every
        // definition of every type: without it, ammunition loaded later gets no custom section or generic ammo box, and
        // later files are not localized. OnLoadedWithText does not use T.
        "BattleTech.Data.DataManager/StringDataLoadRequest`1",
    ];

    // The same for generic methods of classes that are not generic. Every caller must use one type argument: the body may use
    // T, and on ARM64 the patched copy runs for all of them.
    private static readonly (string Type, string Method)[] PATCHABLE_GENERIC_METHODS =
    [
        // MissionControl, on GameObject (the only type the game and known mods ask for): without it, prefabs whose bundle is
        // not open yet are missing after loading a save made in a mission
        ("BattleTech.Assetbundles.AssetBundleManager", "GetAssetFromBundle"),
    ];

    public static void Inject(IAssemblyResolver resolver)
    {
        Console.WriteLine($"Injecting call to {MODTEK_INIT_TYPE}.{MODTEK_INIT_METHOD} from {GAME_HOOK_TYPE}.{GAME_HOOK_METHOD}");

        var game = resolver.Resolve(new AssemblyNameReference("Assembly-CSharp", null), new ReaderParameters { ReadWrite = true });
        var modtek = resolver.Resolve(new AssemblyNameReference("ModTek", null));
        InjectCall(game, modtek);
        ClearInitOnly(game);
        KeepGenericPatches(game);
    }

    private static void KeepGenericPatches(AssemblyDefinition game)
    {
        // not in older Cecil enums
        const MethodImplAttributes AggressiveOptimization = (MethodImplAttributes)0x200;
        foreach (var typeName in PATCHABLE_GENERIC_TYPES)
        {
            var type = game.MainModule.GetType(typeName);
            if (type == null)
            {
                Console.WriteLine($"Generic type {typeName} not found; left as it is");
                continue;
            }
            Console.WriteLine($"Keeping Harmony patches on the methods of {typeName}");
            foreach (var method in type.Methods.Where(m => m.HasBody))
            {
                method.ImplAttributes |= MethodImplAttributes.NoInlining | AggressiveOptimization;
            }
        }
        foreach (var (typeName, methodName) in PATCHABLE_GENERIC_METHODS)
        {
            var method = game.MainModule.GetType(typeName)?.Methods.SingleOrDefault(m => m.HasGenericParameters && m.Name == methodName);
            if (method == null)
            {
                Console.WriteLine($"Generic method {typeName}.{methodName} not found; left as it is");
                continue;
            }
            Console.WriteLine($"Keeping Harmony patches on {typeName}.{methodName}");
            method.ImplAttributes |= MethodImplAttributes.NoInlining | AggressiveOptimization;
        }
    }

    private static void ClearInitOnly(AssemblyDefinition game)
    {
        foreach (var (typeName, fieldName) in WRITABLE_STATIC_FIELDS)
        {
            var field = game.MainModule.GetType(typeName)?.Fields.SingleOrDefault(f => f.IsStatic && f.Name == fieldName);
            if (field == null)
            {
                Console.WriteLine($"Static field {typeName}.{fieldName} not found; left as it is");
                continue;
            }
            if (!field.IsInitOnly)
            {
                continue;
            }
            Console.WriteLine($"Making static readonly field {typeName}.{fieldName} writable");
            field.IsInitOnly = false;
        }
    }

    private static void InjectCall(AssemblyDefinition game, AssemblyDefinition modtek)
    {
        // get the methods that we're hooking and injecting
        var hookType = game.MainModule.GetType(GAME_HOOK_TYPE);
        var methods = hookType.Methods;
        var modTekInitMethod = modtek.MainModule.GetType(MODTEK_INIT_TYPE).Methods.Single(x => x.Name == MODTEK_INIT_METHOD);
        var hookMethod = methods.First(x => x.Name == GAME_HOOK_METHOD);

        // if the return type is an iterator -- need to go searching for its MoveNext method which contains the actual code you'll want to inject
        if (hookMethod.ReturnType.Name.Equals("IEnumerator"))
        {
            hookMethod = hookType
                .NestedTypes
                .First(x => x.Name.Contains(GAME_HOOK_METHOD))
                .Methods
                .First(x => x.Name.Equals("MoveNext"));
        }

        // As of BattleTech v1.1 the Start() iterator method of BattleTech.Main has this at the end
        //  ...
        //  Serializer.PrepareSerializer();
        //  this.activate.enabled = true;
        //  yield break;
        //}

        Instruction FindPrepareSerializerCall()
        {
            // we want to inject after the PrepareSerializer call -- so search for that call in the CIL
            foreach (var instruction in hookMethod.Body.Instructions)
            {
                var opcode = instruction.OpCode;
                if (!opcode.Code.Equals(Code.Call))
                {
                    continue;
                }
                if (!opcode.OperandType.Equals(OperandType.InlineMethod))
                {
                    continue;
                }
                var methodReference = (MethodReference)instruction.Operand;
                if (methodReference.Name != "PrepareSerializer")
                {
                    continue;
                }

                return instruction;
            }

            throw new Exception("Couldn't find Serializer.PrepareSerializer");
        }

        var existingInstruction = FindPrepareSerializerCall();
        var modTekInitInstruction = Instruction.Create(
            OpCodes.Call,
            game.MainModule.ImportReference(modTekInitMethod)
        );

        hookMethod.Body.GetILProcessor().InsertAfter(existingInstruction, modTekInitInstruction);
    }
}