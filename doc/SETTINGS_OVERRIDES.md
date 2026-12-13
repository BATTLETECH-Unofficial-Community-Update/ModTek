# Settings overrides

A mod can change another mod's settings without shipping an edited copy of that mod.
It declares partial JSON in its own `mod.json`, under `SettingsOverrides`, keyed by the other mod's `Name`.
Before any mod's DLL is called, ModTek merges it into:

- `Settings`: the target's `mod.json` `Settings`, which ModTek passes to the target's `Init`;
- `Files`: JSON files in the target's own folder that the target reads itself, keyed by their path relative to that folder.

```json
{
    "Name": "MyPack",
    "SettingsOverrides": {
        "OtherMod": {
            "Settings": {
                "enableFeature": false,
                "limits": { "max": 3 }
            },
            "Files": {
                "data/rates.json": {
                    "easy": { "xp": 0.5 }
                }
            }
        }
    }
}
```

The target mod needs no change. Use this only for settings; game data such as defs is changed with [JSON merges](MOD_JSON.md) in a manifest.

## Merge rules

- Objects merge key by key, recursively. Arrays and values replace. A `null` is ignored.
  These are the rules of ModTek's own JSON merges.
- A key the target does not have is added: ModTek does not know the target's schema.
- A data file must hold a JSON object. After the merge it is written as indented JSON, so its comments and layout are not kept.

## Order and conflicts

- Overrides are applied in mod load order, so the mod that loads last wins on a key that several mods set.
  Load order does not otherwise matter: ModTek reads every `mod.json` before any mod's `Init`, so an override also reaches a mod that loads before it.
- Every applied override is logged in `ModTek.log` with its JSON. When a later mod replaces a key that an earlier mod set, a line names both mods and the key.

## What is skipped

Each skip is a warning in `ModTek.log`, and nothing of that override is applied.

- The target mod is not installed, disabled, blocked, or not loaded because of a conflict or missing dependency.
- The override comes from a mod that is not loaded for one of those reasons.
- The target is ModTek itself: ModTek reads its own settings before any override.
- A file entry outside the target's folder, a file entry that is not a JSON object, a file that does not exist, or a file that is not a JSON object.

If an overriding mod fails later, in its own `Init`, its overrides have already been applied.

## How data files are merged

A mod reads its data files from its own folder, so ModTek merges them in place:

- On the first start with an override, the file is copied to `Mods/ModTek/SettingsOverrides/Original/<path below Mods>`, the merged text to `.../Merged/<path>`, and the merged text into the file.
- On later starts, while the file still equals the merged copy, the original is the base, so a changed override never merges onto its own earlier output.
- When the file no longer equals the merged copy, the user or an update of the target mod changed it, and the changed file becomes the new original.
- When nothing overrides the file any more, because the overriding mod was removed or disabled or the target was disabled, the original is copied back byte for byte and both copies are deleted.

The copies live under `Mods/ModTek`, not under `Mods/.modtek`, so clearing ModTek's cache does not lose the originals.
If they are lost while a file is merged, reinstall the target mod to get its original file back.
