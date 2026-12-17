# Installing ModTek v5

> **Note**
> ModTek v5 (UCU) targets [BattleTech: Unofficial Community Update (UCU)](https://github.com/BATTLETECH-Unofficial-Community-Update/BattleTech-UCU) (Unity 7 / .NET 10 CoreCLR) on Windows, Linux, and macOS (Steam and GOG).
> It uses [BattleHinge](https://github.com/BATTLETECH-Unofficial-Community-Update/BattleHinge) (configured via `battlehinge_config.ini`) to load at startup without modifying game files.
> If you are upgrading from ModTek v3/v4, remove any leftover UnityDoorstop files (`doorstop_config.ini`, `libdoorstop.*`). If you are coming from a legacy `ModTekInjector.exe` install, verify the integrity of your game files first.

> **Warning**
> On Windows, install BATTLETECH outside of `Program Files` so [UAC](https://en.wikipedia.org/wiki/User_Account_Control) does not interfere with ModTek writing caches and logs.

## Windows

1. Download `ModTek-Unity7.zip` from the [latest release on GitHub](https://github.com/BATTLETECH-Unofficial-Community-Update/ModTek/releases).
2. Extract the contents of the zip as-is into `BATTLETECH/` so that `Mods/` appears as `BATTLETECH/Mods/` and the [BattleHinge](https://github.com/BATTLETECH-Unofficial-Community-Update/BattleHinge) files (`winhttp.dll`, `battlehinge_config.ini`, `run.sh`, etc.) appear directly under `BATTLETECH/`.

> **Note**
> `BATTLETECH/` refers to the installation folder containing `BattleTech.exe`.

On startup, ModTek appends `w/ ModTek-BTUCU <version>` to the version number in the bottom-left corner of the main menu. If you do not see it, check `Mods/.modtek/ModTekPreloader.log` and `Mods/.modtek/ModTek.log`.

## Linux

The ModTek zip includes `libbattlehinge.so` and the BattleHinge launcher script `run.sh`. Extract `ModTek-Unity7.zip` into the folder containing the `BattleTech` executable and make sure `run.sh` is executable (`chmod +x run.sh`).

### Steam on Linux

> **Note**
> Based on the [Steam Guide for BepInEx](https://docs.bepinex.dev/master/articles/advanced/steam_interop.html).

Instead of running `run.sh` directly, configure Steam to launch the game through it:

Right-click BATTLETECH in your Steam library -> `Properties...` -> `Launch Options`:
```sh
./run.sh %command%
```

### GOG on Linux

GOG installs into `battletech/game/`. Extract `ModTek-Unity7.zip` into the same directory as the `BattleTech` executable, then edit GOG's `start.sh` to invoke `./run.sh` instead of `BattleTech`:
```sh
#chmod +x "BattleTech"
#./"BattleTech"
./run.sh
```

### Proton / Wine on Linux

If running the Windows build through Proton or Wine, override `winhttp.dll` to `native, builtin` so BattleHinge loads. In Steam Launch Options:
```sh
WINEDLLOVERRIDES="winhttp=n,b" %command%
```

## macOS

> **Note**
> The macOS installation follows the same layout as Linux, except files go inside the `.app` bundle's `Contents/Resources/` directory. `libbattlehinge.dylib` is a Universal2 binary (Apple Silicon and Intel).

For a standard Steam installation, the target folder is:
```text
~/Library/Application Support/Steam/steamapps/common/BATTLETECH/BattleTech.app/Contents/Resources/
```

In Steam, click the gear icon -> `Manage` -> `Browse local files`, right-click `BattleTech.app` -> `Show Package Contents`, open `Contents/Resources/`, and extract `ModTek-Unity7.zip` there.

### Steam on macOS

Open Terminal in `Contents/Resources/` and mark `run.sh` executable:
```sh
chmod +x run.sh
```

Steam on macOS requires the absolute path to `run.sh` in Launch Options. Run this in `Contents/Resources/` to print the exact line to copy:
```sh
echo "\"$(pwd)/run.sh\" %command%"
```

Paste the printed line (for example `"/Users/<you>/Library/Application Support/Steam/steamapps/common/BATTLETECH/BattleTech.app/Contents/Resources/run.sh" %command%`) into Steam -> gear icon -> `Properties...` -> `Launch Options`.

If macOS blocks `DYLD_INSERT_LIBRARIES` due to hardened runtime / library validation on the `BattleTech` binary, re-sign the app binary ad-hoc (or remove the signature on Intel):
```sh
codesign --force --sign - ../MacOS/BattleTech
```

## Enabling or Disabling ModTek

To disable ModTek without deleting it, open `battlehinge_config.ini` in your game directory, set:
```ini
[General]
enabled=false
```
and restart the game. Set `enabled=true` to re-enable it.

## What is BattleHinge?

[BattleHinge](https://github.com/BATTLETECH-Unofficial-Community-Update/BattleHinge) is a native bootstrapper (`winhttp.dll` on Windows, `libbattlehinge.so` on Linux, `libbattlehinge.dylib` on macOS) that loads ModTek into BattleTech at startup without patching the game's binaries on disk. It replaces both UnityDoorstop (used in ModTek v3/v4) and the legacy `ModTekInjector.exe` (v2 and earlier). Configuration lives in `battlehinge_config.ini`.
