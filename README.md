<img src="assets/icon.svg" width="64" height="64" alt="Probably Ported icon">

# Probably Ported

**English** | [Русский](README.ru.md)

Native **Apple Silicon (`arm64`) macOS** port builder for ***Probably Stolen*** (by Questing Goose Studio / tinyBuild).

Transforms your own legally purchased Windows copy of *Probably Stolen* into a native macOS `.app` bundle powered by the official Unity `2021.3.45f2` Apple Silicon player, Metal shaders, Cocoa window/menu integration, and Valve's official ARM64 Steamworks SDK — with **no Wine, CrossOver, or Rosetta 2**.

> **Important — Legitimate Copy Required (Bring Your Own Game)**
> - This repository contains **zero game assets, binaries, or copyrighted game files**.
> - This project contains **no DRM bypasses and no Steam emulators**.
> - **Steam builds strictly verify game ownership at runtime** using Valve's official ARM64 `libsteam_api.dylib` (`SteamAPI.Init()` + `SteamApps.BIsSubscribedApp(4348910)`) against your running macOS Steam client.
> - **Build-time checks reject cracked / Steam-emulated copies** and verify an unmodified official installation (Steam or an official DRM-free store release).
> - Your original game folder is treated strictly **read-only** and is never modified.

---

## Features

- **100% Native Apple Silicon (`arm64`) & Metal**: Runs directly on M-series Macs without Wine, CrossOver, or Rosetta (`Mach-O 64-bit arm64`).
- **High FPS Performance**: Tested at **~114–120 FPS** (ProMotion VSync ON) and **195–227 FPS** (VSync OFF) in active gameplay on Metal with zero frame stalls (see [docs/VERIFICATION_REPORT.md](docs/VERIFICATION_REPORT.md)).
- **Full Settings & Saves Support**: All 5 in-game settings categories (Gameplay, Audio, Display including Windowed / FullScreenWindow / ExclusiveFullScreen & VSync, Dialogue, Keybinds), localization switching, and save/load slots persist cleanly across restarts.
- **Native Steamworks Integration**: Bundles Valve's official universal/ARM64 `libsteam_api.dylib` (Steamworks SDK 1.63) and patches `com.rlabrecque.steamworks.net.dll` struct alignment (`Pack=8 -> Pack=4`) for the macOS ABI.
- **macOS Polish**: Native Cocoa menu bar (`Cmd+Q`, `Cmd+H`, `Cmd+M`, `Ctrl+Cmd+F`), Retina/notched display handling, and mods loaded from a `Mods/` folder sibling to the `.app` bundle.

---

## Requirements

- **Mac**: Apple Silicon (`arm64` — M1 / M2 / M3 / M4 / M5) running **macOS 11.0+**
- **Legally purchased copy of *Probably Stolen*** (Steam AppID `4348910`, or an official DRM-free release)
- **Steam for macOS** (required at runtime for Steam copies to verify ownership)
- **Xcode Command Line Tools**:
  ```bash
  xcode-select --install
  ```
- **.NET SDK 10.0+** (for the asset converter and `Mono.Cecil` assembly patcher):
  ```bash
  brew install --cask dotnet-sdk
  ```
  *(or install from [dot.net](https://dotnet.microsoft.com/download))*
- **Python 3** (included with Xcode Command Line Tools)
- **Disk space**: ~4–5 GB of temporary free space during the first build while extracting the official Unity `2021.3.45f2` macOS player (temporary `.pkg` files are deleted automatically afterward).

---

## Step-by-Step Guide

### 1. Get your legally purchased Windows game files onto your Mac

Because *Probably Stolen* currently ships a Windows depot on Steam, you need your purchased Windows files (`Probably Stolen/` containing `Probably Stolen_Data/`) on your Mac. Choose any of the official methods below:

#### Option A — Using Steam Console (built into Steam for macOS)
1. Open **Steam** on macOS and sign into the account that owns *Probably Stolen*.
2. Open the Steam Console by running in Terminal (or opening in Safari):
   ```bash
   open "steam://open/console"
   ```
3. In the Steam Console, download the Windows depot for AppID `4348910`:
   ```text
   download_depot 4348910 <windows_depot_id>
   ```
   *(You can check the current Windows depot ID on SteamDB for AppID `4348910`.)*
4. Once finished, Steam prints the download path (typically under `~/Library/Application Support/Steam/Steam.AppBundle/Steam/Contents/MacOS/steamapps/content/app_4348910/`).

#### Option B — Using SteamCMD
```bash
brew install --cask steamcmd
steamcmd \
  +@sSteamCmdForcePlatformType windows \
  +force_install_dir "$HOME/Games/Probably Stolen" \
  +login <your_steam_username> \
  +app_update 4348910 validate \
  +quit
```

#### Option C — Copy from your Windows PC / official DRM-free installer
Copy your purchased `Probably Stolen` installation folder (the folder that contains `Probably Stolen_Data/`) to your Mac.

---

### 2. Clone and build the native macOS `.app`

```bash
git clone https://github.com/iNessyxd/probably-ported.git
cd probably-ported
./scripts/build_port.sh "/path/to/Probably Stolen"
```

You can also configure paths via environment variables:
```bash
SOURCE_DIR="/path/to/Probably Stolen" OUT_APP="$HOME/Applications/Probably Stolen.app" ./scripts/build_port.sh
```

> If `SOURCE_DIR` is omitted, `build_port.sh` automatically checks `~/Library/Application Support/Steam/steamapps/common/Probably Stolen`.

The first build downloads:
1. Official Unity `2021.3.45f2` Apple Silicon player from `download.unity3d.com` (cached in `.cache/unity-2021.3.45f2/player`).
2. Official `Steamworks.NET 2025.163.0` (Valve Steamworks SDK 1.63) macOS `libsteam_api.dylib`, verified by SHA-256 (cached in `.cache/steamworks-2025.163.0/`).
3. Official `Unity-Technologies/HLSLcc` shader transpiler and `UABEA` `classdata.tpk` type database.

Subsequent rebuilds reuse `.cache/` and finish in seconds.

---

### 3. Launch the game

1. **For Steam copies**: Make sure **Steam for macOS** is running and signed into the account that owns *Probably Stolen* (`AppID 4348910`).
2. Launch the built app:
   ```bash
   open "dist/Probably Stolen.app"
   ```
   *(Or move `dist/Probably Stolen.app` into `/Applications` and launch it like any regular Mac app.)*

---

## Saves, Logs, and Mods

| Data | Location on macOS |
|---|---|
| **Saves & Settings (`SaveFile.es3`, `save_*.es3`)** | `~/Library/Application Support/com.questinggoosestudio.probablystolen/` |
| **Game Logs (`Player.log`)** | `~/Library/Logs/Questing Goose Studio/Probably Stolen/Player.log` |
| **Mods folder** | `Mods/` next to `Probably Stolen.app` (e.g. `dist/Mods/` or `/Applications/Mods/`) |

---

## How It Works

| Component | Purpose |
|---|---|
| `tools/extract_unity_player.sh` | Downloads and extracts the official `arm64` Unity `2021.3.45f2` Standalone Player (`UnityPlayer.dylib`, Mono runtime, macOS BCL, `unity default resources`). |
| `tools/extract_steamworks.sh` | Downloads and SHA-256 verifies official Valve `libsteam_api.dylib` (`arm64`) from `rlabrecque/Steamworks.NET` `2025.163.0` (Steamworks SDK `1.63`). |
| `tools/shader_transpiler/` & `tools/asset_converter/` | Compiles `Unity-Technologies/HLSLcc` natively for `arm64`, transpiles all DXBC shaders to Metal, switches asset `TargetPlatform` to `StandaloneOSX` (`2`) and `m_GraphicsAPIs` to Metal (`16`), and migrates Addressables bundles to `StandaloneOSX`. |
| `src/managed_patcher/` | Uses `Mono.Cecil` to: replace Win32 `user32.dll` P/Invokes in `ModWindowControl` with Unity `Display`/`Screen` APIs; patch `com.rlabrecque.steamworks.net.dll` from Windows (`Pack=8`) to macOS (`Pack=4`) struct alignment; enforce verified Steam ownership in `SteamManager.Awake()`; guard Harmony init in `ModSteamGuard`; fix Retina display resizing in `EmporiumOption`; and resolve `ModLoader.ModsPath` beside the `.app`. |
| `src/native/mac_launcher.m` | Native Cocoa launcher registering `PlayerApplication`/`PlayerAppDelegate`, macOS menu shortcuts, and preflight Steam running check with native `NSAlert` messaging. |
| `scripts/build_port.sh` | End-to-end build pipeline: validates source authenticity (rejecting Steam emulators/cracks), runs all conversion/patching steps, strips Windows binaries, and performs inside-out ad-hoc `codesign --verify --strict`. |

---

## Verification & Testing

With Steam running (and signed into an account owning *Probably Stolen* for live tests), you can run the verification suite:

```bash
SOURCE_DIR="/path/to/Probably Stolen" ./tests/run_all_tests.sh
```

Individual suites:
- `./tests/test_source_integrity.sh "/path/to/Probably Stolen"` — verifies source authenticity and (optionally, via `BASELINE_MANIFEST=...`) exact SHA-256 read-only immutability.
- `./tests/test_binary_native.sh` — checks strict `arm64` Mach-O slices, clean `otool -L` dependencies, official `libsteam_api.dylib` exports, zero Windows PE leftovers, and strict `codesign`.
- `./tests/test_assets_and_shaders.sh` — verifies `StandaloneOSX` target platform, Metal graphics API, Metal shader subprograms, and Addressables bundles.
- `python3 ./tests/test_settings_and_saves.py` — automated UI settings persistence & save/load round-trip across clean restarts (safely backs up and restores your real save folder).
- `python3 ./tests/test_live_gameplay_and_fps.py` — native launch, Cocoa/CGEvent input, localization, live `InventoryScene` FPS benchmark, and `Player.log` audit.

---

## Troubleshooting

- **"Steam Must Be Running" / "Steam License Required" alert on launch**:
  Start **Steam for macOS** and make sure you are signed into the account that owns *Probably Stolen* (AppID `4348910`). Steam Offline Mode also works once your account has signed in and cached ownership.
- **Build fails with `Detected non-official Steam emulator / crack artifacts` or `steam_api64.dll size does not match`**:
  Only authentic, unmodified copies of *Probably Stolen* are supported. In Steam, run **Properties → Installed Files → Verify integrity of game files** (or re-download with `+app_update 4348910 validate`) and rebuild.
- **macOS Gatekeeper warning when opening `Probably Stolen.app`**:
  The bundle is ad-hoc code-signed locally on your Mac. If Finder blocks opening it, right-click → **Open**, or run:
  ```bash
  xattr -dr com.apple.quarantine "dist/Probably Stolen.app"
  ```
- **`dotnet` version error**:
  Ensure `.NET SDK 10.0` or newer is installed (`dotnet --list-sdks`).

---

## Disclaimer & License

This repository's porting toolchain, scripts, and patches are released under the [MIT License](LICENSE).

*Probably Stolen* is developed by **Questing Goose Studio** and published by **tinyBuild**. Unity is a trademark of **Unity Technologies**. Steam and Steamworks are trademarks of **Valve Corporation**. This is an independent, unofficial community porting tool and is not affiliated with or endorsed by Questing Goose Studio, tinyBuild, Unity Technologies, or Valve.
