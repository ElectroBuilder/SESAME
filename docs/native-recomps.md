# Native game installs on Steam Deck

## Use the library

1. Open SESAME in Desktop Mode on the Deck or connect from Windows over SSH. Steam must close briefly during sync. Put your own unmodified dump in a library folder. A scan on the Deck checks cartridge code, length and the full SHA-1 of the big-endian data. Supported formats are .z64, .n64, .v64 and ZIP containing one N64 dump. A header or filename alone cannot activate a native install. Extract 7z files first.
2. Open **Library → Native recomps**. Select a row to see the project, pinned version and required region. A new match defaults to native unless the launch settings are locked. An existing SESAME emulator tile keeps its launch method until you change it. Select **Use native recomp on sync** to switch. **Automatic gamepads** is a separate choice. In the compact Deck library use X and Y respectively, or F2 and F3 with a keyboard.
3. **Select visible** limits the sync to the visible results. Review the counts and confirm **Sync to Steam**. The Deck needs Python 3.9 or later, internet for the first install, a Vulkan driver and the Linux libraries required by the project. Wi-Fi can be off for subsequent native launches. Normal Steam and online artwork features have their own network requirements.
4. Launch the tile in Game Mode. Some projects show a start or settings menu first. The ROM has already been supplied. SESAME starts the Linux x86-64 executable in its own directory, with no Proton or emulator. Keep Steam compatibility tools disabled for this shortcut.

A patched translation, a different revision or another system stays on its usual launch path. If an install fails, SESAME reports the error and skips the shortcut. The original file stays in place. Select the emulator and sync again to switch back. The Steam shortcut ID and its associated artwork are retained for the same source path.

## Supported versions

Each link points to the specific third-party release that the Deck downloads. USA means the original retail N64 dump unless a revision is listed. An entry here indicates that SESAME supports the install format. It is not a hardware performance rating.

| Game | Cartridge | Linux release |
| --- | --- | --- |
| Banjo-Kazooie | USA | [BanjoRecomp v1.0.2](https://github.com/BanjoRecomp/BanjoRecomp/releases/tag/v1.0.2) |
| Donkey Kong 64 | USA | [DK64Recompiled v1.0.3](https://github.com/Rainchus/Donkey-Kong-64-Recompiled/releases/tag/v1.0.3) |
| Mario Kart 64 | USA | [MarioKart64Recomp 1.0.0](https://github.com/sonicdcer/MarioKart64Recomp/releases/tag/1.0.0) |
| Mario Party | USA | [n64hub v0.2.119](https://github.com/n64hub/mario-party-recomp/releases/tag/v0.2.119) |
| Mario Party 2 | USA | [n64hub v0.2.115](https://github.com/n64hub/mario-party-2-recomp/releases/tag/v0.2.115) |
| Mario Party 3 | USA | [n64hub v0.2.136](https://github.com/n64hub/mario-party-3-recomp/releases/tag/v0.2.136) |
| Paper Mario | USA | [n64hub v0.1.18](https://github.com/n64hub/paper-mario-recomp/releases/tag/v0.1.18) |
| Star Fox 64 | USA Rev 1 (1.1) | [Starfox64Recomp 1.0.3](https://github.com/sonicdcer/Starfox64Recomp/releases/tag/1.0.3) |
| Super Mario 64 | USA | [n64hub v0.1.16](https://github.com/n64hub/super-mario-64-recomp/releases/tag/v0.1.16) |
| Super Smash Bros. | USA | [n64hub v0.1.15](https://github.com/n64hub/super-smash-bros-recomp/releases/tag/v0.1.15) |
| The Legend of Zelda – Majora’s Mask | USA | [Zelda64Recomp v1.2.2](https://github.com/Zelda64Recomp/Zelda64Recomp/releases/tag/v1.2.2) |

## Graphics and controllers

New profiles start fullscreen with Vulkan, automatic resolution, expanded aspect ratio, 2× MSAA and display refresh as the rendering target. This lets a project adapt to a handheld or docked screen. Actual frame rate, interpolation, aspect ratio in particular scenes and local multiplayer depend on the port. SESAME skips the emulator FPS profile for native launches. If frame pacing is uneven, check old Steam frame limits, then lower antialiasing or set a manual frame rate in the game. [BanjoRecomp's graphics notes](https://github.com/BanjoRecomp/BanjoRecomp#high-framerate-support) explain the effect of external limits.

- **Native and RetroArch** use per-shortcut Steam Input. Native games inherit Steam’s device filters, use their shipped controller mappings and receive positional face buttons and paired Joy-Cons by default. When SDL detects both a virtual pad and raw Deck controls, the launcher disables the duplicate SDL Deck HID driver for that process. The game handles hot-plug and player assignment. For example, [Super Smash Bros.](https://github.com/n64hub/super-smash-bros-recomp) supports up to four pads.
- **GameCube** checks connected SDL pads once per launch. For an automatically managed player-one binding it prefers a live Steam Virtual Gamepad, then an external pad, then the Deck. Existing manual external bindings, other players and button mappings stay in place. Reopen the game after changing the primary controller. Select **Reorder Controllers** in Steam if necessary.
- **Wii** uses the Joy2Wii motion profiles with Steam Input disabled. Pair each Joy-Con set with L+R. The shortcut carries the Wii system explicitly so a mixed folder still selects the correct path. Pairing Bluetooth devices, gyro calibration and application-specific motion bindings may require user input. For Majora’s Mask, follow [the project's gyro-as-mouse instructions](https://github.com/Zelda64Recomp/Zelda64Recomp#how-do-i-set-up-gyro-aiming-on-steam-deck).
- To manage a layout yourself, clear **Automatic gamepads**, sync, then change the Steam controller setting as needed. This stops further automatic changes for the shortcut. Existing Steam overrides remain. A native launch with automatic gamepads disabled also skips the SDL adjustments.

The latest automatic native or GameCube launch writes device names and the selected mode to `~/.local/share/sesame/last-gamepads.json`. No button presses are recorded. Steam Input changes are confined to the active user's `UserLocalConfigStore/apps` entries. SESAME backs up a changed file as `localconfig.vdf.sesame-input.bak`. Steam's local format is unofficial. Confirm the override in Steam if the client changes it. See [ChimeraOS's Steam integration](https://github.com/ChimeraOS/chimera/blob/master/chimera_app/steam_config.py), [Valve's gamepad guidance](https://partner.steamgames.com/doc/features/steam_controller/steam_input_gamepad_emulation_bestpractices), [SDL button positions](https://wiki.libsdl.org/SDL2/SDL_HINT_GAMECONTROLLER_USE_BUTTON_LABELS) and [SDL Joy-Con pairing](https://wiki.libsdl.org/SDL2/SDL_HINT_JOYSTICK_HIDAPI_COMBINE_JOY_CONS).

## Data and recovery

For each project under `~/.local/share/sesame/recomp/<id>/`, SESAME keeps a version folder named after the first 16 characters of the release SHA-256 and a separate `data/` folder. The latter holds a normalized ROM copy, saves, mods and settings. Copies of the same supported revision share this folder. The game receives this path through `APP_FOLDER_PATH`. Existing emulator saves and standalone installs are independent. Back up `data/` before moving anything. SESAME never imports save states.

Only the fixed GitHub release URL is requested by the installer. No ROM, ROM hash or local path is uploaded. Normal library artwork requests can still send titles if enabled. Download verification checks the pinned release digest and the installed runtime files. Trust in the game project is still required. If a program folder changed, close the game, move just that version folder aside, then sync again. Keep `data/` in place. You can remove an unused program version after checking that no Steam shortcut points to it.

## Why these projects

| Approach evaluated | Fit for SESAME |
| --- | --- |
| [N64Recomp](https://github.com/N64Recomp/N64Recomp) with [N64ModernRuntime](https://github.com/N64Recomp/N64ModernRuntime) and [RT64](https://github.com/rt64/rt64) | A project supplies game-specific symbols, patches, runtime and rendering. Its Linux release can run directly through a Steam shortcut once the exact local game data is available. |
| [RecompLauncher](https://github.com/elripalda/RecompLauncher/blob/main/docs/FAQ.md) | Broad discovery and per-project setup. SESAME already handles scanning, artwork, Steam ownership and SSH, so it installs the projects directly. |
| [Ship of Harkinian](https://github.com/HarbourMasters/Shipwright#readme) | A native decompilation port with a separate asset conversion workflow and its own list of allowed dumps. It needs a dedicated installer. |
| [XenonRecomp](https://github.com/hedge-dev/XenonRecomp) | Translates Xbox 360 code and requires a game-specific runtime and integration. A generic disc scan cannot produce a working Linux release. |

The [embedded catalog](../src/Sesame.Windows/Data/recomps.json) records the inputs and checksums. Cartridge metadata was checked against [Libretro’s No-Intro database](https://github.com/libretro/libretro-database/blob/master/metadat/no-intro/Nintendo%20-%20Nintendo%2064.dat). For a new release, check the project's tagged game ID and [stored ROM naming](https://github.com/N64Recomp/N64ModernRuntime/blob/cdf5abbd5026fef5c364c676e4667c45e42b6863/librecomp/src/recomp.cpp), configuration directory, graphics schema, x86-64 dependencies and archive layout. Verify the GitHub asset digest before computing the installed payload digest with `recomp.payload_digest`. Keep release binaries and ROMs outside the repository.

Run `dotnet test tests/Sesame.Tests -c Release` and `python3 -B -m unittest discover -s tests/scripts -v` for offline coverage. For a Deck check, sync a supported dump, launch in Game Mode, save, change a graphics option, close the game, resync and reopen it. Verify the setting and save survive. Repeat with an external controller, then switch to an emulator and check for a single Steam tile. Test Wii and GameCube files in a mixed folder separately.
