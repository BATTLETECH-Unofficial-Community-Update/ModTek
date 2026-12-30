# ModTek

ModTek is a mod-loader for [HBS's BattleTech PC game](https://harebrained-schemes.com/battletech/). It allows modders to create self-contained mods that do not over-write game files. ModTek is run at game startup and dynamically loads mods that conform to the [mod.json format](https://github.com/BattletechModders/ModTek/wiki/The-mod.json-format). Mod dependencies are resolved and load order enforced without needing to edit the `VersionManifest.csv`.

Since BattleTech 1.7, HBS introduced their own mod-loader, which is based on an older ModTek version. It is missing many features of newer ModTek versions, including DLC support.

# Topics

- [Installation Instructions](INSTALL.md)
- [Changelog](CHANGES.md)
- [How to contribute to ModTek](CONTRIBUTING.md).

## Modding

- [A Brief Primer on Developing ModTek Mods](doc/PRIMER.md)
- [The mod.json Format](doc/MOD_JSON_FORMAT.md)

### JSON Modding

- [Writing ModTek JSON mods](doc/MOD_JSON.md)
- [Advanced JSON Merging](doc/ADVANCED_JSON_MERGING.md)
- [Manifest Manipulation](doc/MANIFEST.md)
- [Dynamic Enums / DataAddendumEntries](doc/DATA_ADDENDUM_ENTRIES.md)
- [Content Pack Assets](doc/CONTENT_PACK_ASSETS.md)
- [Settings overrides](doc/SETTINGS_OVERRIDES.md): change another mod's settings and data files with a delta

### YAML defs (UCU only)

**This works only on [BattleTech: Unofficial Community Update (UCU)](https://github.com/BATTLETECH-Unofficial-Community-Update/BattleTech-UCU) 3.x (Unity 7), not on retail BattleTech.**
UCU's game can read a def written in YAML (`.yaml` or `.yml`) as well as JSON, and this fork of ModTek follows it:

- A mod may ship a def as YAML. Its type is inferred as it is for JSON: a `.yaml`/`.yml` file matches a `.json` entry with the same id.
- A YAML file beside a def's `.json` is read in its place by the game and by ModTek.
- JSON merges may target a YAML def, and a merge file (`ShouldMergeJSON`) may itself be YAML; the merged result is cached as JSON.

ModTek finds UCU's YAML reader (`HBS.Util.UcuYaml`) in the game's own assembly. On retail BattleTech it is not there, so ModTek stays JSON-only: a `.yaml` def gets no inferred type and is not merged, and the game itself cannot parse YAML.

### DLL Modding

- [Writing ModTek DLL mods](doc/MOD_DLL.md)
- [Development Guide](doc/DEVELOPMENT_GUIDE.md)
- [Injectors](doc/INJECTORS.md)
- [Shimmers](doc/SHIMMERS.md)
- [Logging with ModTek](doc/LOGGING.md)
- [HarmonyX Support](doc/HARMONY12X.md)

### Custom Types

- [DebugSettings](doc/CUSTOM_TYPE_DEBUGSETTINGS.md)
- [SVGAssets](doc/CUSTOM_TYPE_SVGASSET.md)
- [Custom Tags and Tagsets](doc/CUSTOM_TYPE_CUSTOMTAGS.md)
- [SoundBanks](doc/CUSTOM_TYPE_SOUNDBANKS.md)
- Custom Video - TBD
- Assembly - TBD
