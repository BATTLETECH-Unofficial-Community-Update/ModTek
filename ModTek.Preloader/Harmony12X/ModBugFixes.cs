using System.Linq;
using ModTek.Preloader.Loader;
using Mono.Cecil;

namespace ModTek.Preloader.Harmony12X;

// Fixes for bugs in widely installed mods that their players can't fix themselves. Keep each one narrow: match the exact
// assembly, member and wrong value, so that a corrected build of the mod is left alone.
internal static class ModBugFixes
{
    internal static bool Patch(AssemblyDefinition assembly)
    {
        return RenameAimBuildingDamageParameter(assembly);
    }

    // AttackImprovementMod's BT 1.8+ build names this prefix parameter totalArmorDamage, as it is for mechs, vehicles and
    // turrets, but Building.DamageBuilding calls it totalDamage. Harmony binds parameters by name, so it rejects the patch
    // and the mod's attack log misses hits on buildings.
    private static bool RenameAimBuildingDamageParameter(AssemblyDefinition assembly)
    {
        if (assembly.Name.Name != "AttackImprovementMod")
        {
            return false;
        }

        var parameter = assembly.MainModule
            .GetType("Sheepy.BattleTechMod.AttackImprovementMod.AttackLog")?
            .Methods.FirstOrDefault(m => m.Name == "RecordBuildingDamage")?
            .Parameters.FirstOrDefault(p => p.Name == "totalArmorDamage");
        if (parameter == null)
        {
            return false;
        }

        parameter.Name = "totalDamage";
        Logger.Main.Log($"Assembly {assembly.Name.Name} renamed the RecordBuildingDamage parameter totalArmorDamage to totalDamage.");
        return true;
    }
}
