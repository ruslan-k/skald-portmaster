# SKALD: Against the Black Priory — PortMaster (ARM64 Native)

Native **ARM64 Linux** PortMaster port of **SKALD: Against the Black Priory** (Unity `2020.3.36f1`, Mono) + optional **Reinforcement Pack** DLC (*Deluxe Edition*) for 64-bit handhelds (tested on **Anbernic RG Vita PRO / ROCKNIX RK3576**, Mali-G52 OpenGL ES 3.2, 1920×1080 Wayland/Sway).

Runs natively on ARM64 via [wild1walker/portmaster-unity](https://github.com/wild1walker/portmaster-unity) (`ua_host` + `libil2cpp_mono.so` + ARM64 Unity 2020.3 Mono JIT + `HLSLcc` DX11→GLES3 shader translation) — **no Wine, no Box64, no Android OS**.

> **Important:** This repository contains **no copyrighted game files** and **no proprietary Unity binaries**. You must supply your own legally owned Windows GOG copy of *SKALD: Against the Black Priory*.

---

## Features

- **Native ARM64 performance + NEON blitter (`libskald_fast.so`):** Locked **60 FPS** at native 1920×1080 fullscreen on RG Vita PRO (RK3576 / Mali-G52) — including night/torch scenes, open-world walking, and combat (up from ~2.5–8 FPS stock due to Unity `FixedUpdate` catch-up spirals on CPU pixel blitting). Includes ARM64 NEON native acceleration for `DarknessControl.colorInTile`, `TextureData` overlays/underlays/additive/night/compress, and `ImageOutlineDrawer.getOutline`, mipmap-less 480×270 framebuffer baking, `Sprite` reuse, allocation-free lightmap smoothing, and `TimeManager` `m_MaximumAllowedTimestep` capping (`0.034 s`). ~1.35–1.45 GiB RSS, ~15s cold load.
- **Full native gamepad support:** Uses SKALD's built-in controller UI and ABXY glyphs, with Android Unity axis/button remapping (`InputManager` + `ControllerInputControl`) so Left Stick, Right Stick, D-Pad, A/B/X/Y, L1/R1, L2/R2, Start, and Select all work properly.
- **Automatic On-Screen Keyboard (OSK):** Character naming (`PopUpName`), new save naming (`PopUpCreateSave`), and save renaming (`PopUpSaveRename`) automatically open `ua_host`'s gamepad-driven OSK (`TouchScreenKeyboard`) without double-typing. Press **X** inside any text dialog to reopen the keyboard.
- **Touchscreen support:** Enabled by default (`UA_TOUCH=1`) alongside gamepad controls.
- **Offline GOG Galaxy bypass + Deluxe Edition DLC:** Neutralizes `GogManager` so the game boots cleanly offline without `GalaxyCSharpGlue.dll`, and enables the **Reinforcement Pack** (*Deluxe Edition*) when your GOG DLC marker (`goggame-1214557486.info`) is present.
- **All shaders translated:** All 3 custom CRT post-processing shaders (`CRT/Blur`, `CRT/Postprocess`, `CRT/FinalPostprocess`) and Unity built-ins are translated from Direct3D 11 (`DXBC`) to OpenGL ES 3.00 via Unity's open-source `HLSLcc`.

---

## Requirements

### Handheld
- 64-bit ARM (`aarch64`) Linux handheld with **PortMaster** and **OpenGL ES 3.0+** (e.g., ROCKNIX on Anbernic RG Vita PRO / RK3576).
- At least **2 GiB RAM** recommended (~1.4 GiB used in game) and ~600 MB free storage.

### Build PC (Linux x86_64 or arm64)
- Your legally owned **Windows GOG** copy of *SKALD: Against the Black Priory* (`setup_skald_against_the_black_priory_*.exe` or extracted game folder; built with Unity `2020.3.36f1`, tested on Core `1.0.7e` / Modding Tool build `80053`), plus optional Reinforcement Pack DLC installer (`setup_skald_against_the_black_priory_-_reinforcement_pack_*.exe`).
- Tools: `.NET 8 SDK`, `Rust / cargo`, `gcc` / `g++`, `python3`, `git`, `curl`, and `innoextract` (if unpacking `.exe` installers directly).
- **Optional (fast path):** Download `SKALD-PortMaster-Runtime-v0.2.0.zip` (open-source ARM64 `ua_host`, `libil2cpp.so`, `libskald_fast.so`, and Unity 2020.3 Mono — zero Unity or SKALD files) from [GitHub Releases](https://github.com/ruslan-k/skald-portmaster/releases) and extract it to `prebuilt/arm64/` to skip building the ARM64 runtime in Docker.
- **Full from-source path:** `docker` with `linux/arm64` support (e.g. `qemu-aarch64` binfmt on x86_64, or native on arm64).

---

## Quick Start

### 1. Clone this repository

```bash
git clone https://github.com/ruslan-k/skald-portmaster.git
cd skald-portmaster
```

*(Optional, recommended to skip Docker compilation)* Download `SKALD-PortMaster-Runtime-v0.2.0.zip` from Releases and unpack into `prebuilt/arm64/`:

```bash
mkdir -p prebuilt/arm64
unzip SKALD-PortMaster-Runtime-v0.2.0.zip -d prebuilt/arm64
```

### 2. Build the PortMaster package from your GOG copy

From the GOG `.exe` installer (plus optional Reinforcement Pack DLC):

```bash
./build.sh \
  --game "/path/to/setup_skald_against_the_black_priory_skald_modding_tool_(80053).exe" \
  --dlc  "/path/to/setup_skald_against_the_black_priory_-_reinforcement_pack_skald_modding_tool_(80053).exe"
```

Or from an already extracted SKALD Windows folder:

```bash
./build.sh --game "/path/to/SKALD Against the Black Priory"
```

What `build.sh` does automatically:
1. Clones `wild1walker/portmaster-unity` (if not already present) and builds `pmu` and `pmhlslcc`.
2. Downloads UnityPy's `lzma.tpk` class database (verified by SHA-256) and fetches the official Unity `2020.3.36f1` Android ARM64 player (~9 MB) directly from Unity's public CDN.
3. Uses `prebuilt/arm64/` (or compiles `ua_host`, `libil2cpp_mono.so`, `libskald_fast.so`, and `unity-2020.3-mbe` Mono in Docker).
4. Builds `SkaldPortOsk.dll` and `SkaldPatcher`, translates SKALD's DX11 shaders to GLES 3.00, patches `SKALDAssembly.dll`, `InputManager`, and `TimeManager`, and packs `scratch.apk`.
5. Outputs the ready-to-copy PortMaster package in `out/portmaster/`.

### 3. Install on your handheld

Copy `out/portmaster/SKALD.sh` and `out/portmaster/skald/` into your handheld's PortMaster ports folder (e.g., `/roms/ports/` or `/storage/roms/ports/` on ROCKNIX):

```bash
rsync -av out/portmaster/SKALD.sh out/portmaster/skald root@<handheld-ip>:/storage/roms/ports/
```

Refresh your Ports list in EmulationStation and launch **SKALD**!

---

## Controls

SKALD uses its native gamepad layout:

| Control | Action |
|---|---|
| **Left Stick** | Move party / navigate menus & UI focus |
| **Right Stick** | Move virtual gauntlet cursor |
| **L2** | Left-click (select / spend attribute & feat points / interact) |
| **R2** | Right-click / hold to highlight interactables |
| **A / B / X / Y** | Confirm / Cancel / Context actions (matches on-screen glyphs) |
| **L1 / R1** | Cycle party members / switch panels |
| **D-Pad Up** | Switch UI layout |
| **D-Pad Left / Right** | Shift ability bar |
| **D-Pad Down** | Toggle built-in SKALD console |
| **Start** | Journal / Menu |
| **Select** | Quick Save |
| **Select + Start** | Quit to EmulationStation (PortMaster hotkey) |
| **Touchscreen** | Direct tap support |

### On-Screen Keyboard (Naming Characters & Saves)

When a text input popup opens (Character Name, New Save, Rename Save), the built-in OSK opens automatically:

- **D-Pad / Left Stick:** Move selection
- **A:** Type character
- **B:** Backspace
- **X:** Space
- **Y:** Shift / Caps Lock
- **L1 / R1:** Move text caret
- **Start:** Done (commits text to the dialog; then press **A** on Continue/OK)
- **Select:** Cancel
- **X (after closing OSK):** Reopen the keyboard to edit text again

---

## Saves & Mods

- **Saves & settings:** Stored in `ports/skald/data/external/` (`GlobalSettings.dat`, save slots, custom modules).
- **Mods:** Place SKALD mod folders under `ports/skald/data/external/Custom Projects/` to launch them from **Start Module** in the main menu. (The Windows-only `Skald Data Editor.exe` modding tool is excluded from the handheld package.)
- **Logs:** Last run log is written to `ports/skald/log.txt`.

---

## Configuration (`ports/skald/port.env`)

Edit `ports/skald/port.env` to customize runtime behavior:
- `UA_TOUCH=1` — enable/disable touchscreen input (`0` to disable).
- `UA_FPS=10` — interval in seconds for FPS/memory telemetry lines in `log.txt` (`0` to disable).
- `UA_PAD_NAME="Xbox Wireless Controller"` — gamepad name reported to Unity.

---

## Project Layout

```text
├── build.sh                        # End-to-end automated builder
├── portmaster/
│   ├── SKALD.sh                    # PortMaster launcher script
│   └── skald/
│       ├── port.env                # ua_host runtime configuration
│       ├── port.json               # PortMaster metadata
│       ├── skald.ini               # gptokeyb2 exit-hotkey-only config
│       └── gamedata/README.txt     # Optional DLC marker notes
├── tools/
│   ├── SkaldFast/                  # ARM64 NEON C software blitter & lighting accelerator (libskald_fast.so)
│   ├── SkaldPatcher/               # Mono.Cecil patcher (GogManager, gamepad, OSK, performance hooks)
│   ├── SkaldPortOsk/               # netstandard2.0 helper for TouchScreenKeyboard, DLC & SkaldFast bridge
│   ├── patch_inputmanager.py       # Remaps Windows XInput axes & caps TimeManager maxTimestep
│   └── verify_portmaster.sh        # Repo & PortMaster sanity checker
├── LICENSE                         # MIT
└── THIRD_PARTY_LICENSES.md         # Third-party attributions & licenses
```

---

## Credits & Legal

- **SKALD: Against the Black Priory** is developed by **High North Studios** and published by **Raw Fury**. Support the developers on [GOG](https://www.gog.com/en/game/skald_against_the_black_priory) or [Steam](https://store.steampowered.com/app/1069160/SKALD_Against_the_Black_Priory/).
- Powered by **[wild1walker/portmaster-unity](https://github.com/wild1walker/portmaster-unity)** (`ua_host`, `libil2cpp_mono.so`, `pmu`, `pmhlslcc`).
- See [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md) for full license details.
