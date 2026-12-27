# Native game installs on Steam Deck

## Use the library

1. Open SESAME in Desktop Mode on the Deck or connect from Windows over SSH. Steam closes briefly during sync. Put your own unmodified dump in a library folder. Use console folders such as `gc`, `nds`, `3ds`, `xbox` and `xbox360` for ambiguous files. For N64, use .z64, .n64, .v64 or a ZIP containing one N64 dump. SESAME checks the cartridge code, length and full SHA-1 of the normalized data. Extract 7z files first.
2. Open **Library → Native recomps**. Select a row to see the project, pinned version and required region. A new match defaults to native unless the launch settings are locked. An existing SESAME emulator tile keeps its launch method until you change it. Select **Use native recomp on sync** to switch. **Automatic gamepads** is a separate choice. In the compact Deck library use X and Y respectively, or F2 and F3 with a keyboard.
3. **Select visible** limits the sync to the visible results. Review the counts and confirm **Sync to Steam**. The Deck needs Python 3.9 or later, internet for the first install, a Vulkan driver and the Linux libraries required by the project. Wi-Fi can be off for subsequent native launches. Normal Steam and online artwork features have their own network requirements.
4. Pair Bluetooth controllers once with SteamOS. Launch the tile in Game Mode. SESAME passes the game data directly to a Linux x86-64 executable. Keep Steam compatibility tools disabled for this shortcut. Some ports show an initial setup, compilation screen or start menu. A native port can still implement individual console functions in software. It runs without a separate console emulator.

Files without an install profile stay on their usual launch path. If setup fails during sync, SESAME reports the error and skips the shortcut. The original file stays in place. Select the emulator and sync again to switch back if an emulator is available. The Steam shortcut ID and its associated artwork are retained for the same source path.

## Project discovery and updates

Open **Library → Recomps** (L3 in the compact library). Search by title, platform or project and choose **Install profiles**. Check the publisher and version. A generated profile selects a Linux package. The project still determines playability, game data requirements, performance and controller support.

1. Choose a scanned source file, or **New Steam tile** to use the project's own setup. Fixed game adapters require a matching dump. A title suggestion alone cannot trigger an installation.
2. Select **Add to sync**. On the Deck use X to cycle sources and A to queue. Review the selected library entries and confirm **Sync to Steam**. The Deck downloads and checks the package and creates the Steam shortcut. Launch only projects you trust.
3. Start in Desktop Mode if the port needs a file picker, an installer or build tools. Switch to Game Mode after setup. An AppImage can extract itself at launch. A supported Flatpak bundle installs for the current user at first launch. Some ports need additional runtimes, a separate setup or an internet connection.
4. **New releases** and the library **Recomp updates** filter help identify updates. Select the existing file or tile and choose **Add to sync** again. The selected package stays pinned until you choose a new one. An upstream launcher may also have an independent updater.

### Coverage on 26 December 2026

The [project audit](recomp-audit.csv) lists all 498 directory entries, the package and SHA-256 where available, and exceptions. Of the 83 projects marked both Working and Linux, 80 have a profile. Two more Working projects have Linux packages despite lacking the Linux label. Another 132 Beta and 26 Early projects have profiles. In total 240 directory entries have a profile. The UI has 246 choices because the 18 built-in game variants correspond to 12 directory entries. The remaining 228 profiles are generated. Several entries share a launcher. These counts describe installation coverage, not play tests.

- [CTR Nitro-Fueled](https://github.com/GetLostIn/CTR-NitroFueled-PC) is a Windows fork. [Otavix](https://github.com/otavix010/gow-ascension-pc) and [xrevive](https://github.com/Teraflopping/xrevive) use Windows compatibility software. SESAME leaves them out of automatic native installs.
- [Liberty City Stories](https://github.com/elmasas/lcs-recomp#linux) has a pinned source profile. It builds on first launch using the project's scripts. It requires CMake, Ninja, a C++ compiler, glslang and Vulkan, SDL2 and FFmpeg development files. Supply the game's prepared folder at `~/Games/LCSNative/game`. A standard SteamOS install may lack the tools. SESAME makes no system package changes.
- The Super Paper Mario profile requires your own `~/Downloads/NewSuperPaperBros-linux.tar.gz` on the Deck. Only the matching local package is accepted. [Resident Evil](https://github.com/ecruells/resident-evil-pc-decomp) and REDRIVER2 need 32-bit libraries. SSX, Burnout Dominator and rac-rs use upstream installers which may download tools and build code on first launch. Use Desktop Mode.
- For [GoldenEye](https://github.com/jkdansereau/goldeneye-pc-port/blob/main/docs/user-guide.md), select your original US, EU or JP N64 dump for automatic region detection. Most generated ports use the project's setup if a supported file import contract is unavailable. Some games require manually placing files in the program folder. Keep the original data available.

### How profiles are generated

During a library scan, normally once per day, SESAME checks the directory and [GitHub releases](https://docs.github.com/en/repositories/releasing-projects-on-github/linking-to-releases). It prioritizes game adapters, your selected profiles, new projects and changed entries, then rotates through 24 more projects per check. **Check now** requests a fresh check and a batch of 48. **Check release** checks the selected project immediately. **New / changed** tracks changes since the last successful directory refresh. Turn off **Check daily on library scan** to stop background requests. GitHub sees the repositories checked, including selected ones. The ROMs and their paths stay local.

The generator ranks Steam Deck builds, AppImages and portable archives from project releases. It rejects ambiguous choices, unsupported CPUs, known Wine wrappers and utilities. The [release snapshot](../src/Sesame.Windows/Data/recomp-releases.json) stores package metadata for offline browsing. Newly discovered builds need a GitHub [asset digest](https://docs.github.com/en/rest/releases/assets). The installer confirms the release and digest again before using dynamically cached metadata. Old releases without published digests require a packaged pin. Changes to a release file under the same tag require review. Some projects publish only prereleases, use other hosts, rename packages or distribute source with custom build steps. These may need a new adapter.

During sync, SESAME verifies SHA-256, bounds extraction, checks launch targets and refuses ambiguous programs. Updates of built-in adapters must retain a compatible program layout and match the original dump. Selected import patterns from the [RecompLauncher format](https://github.com/elripalda/RecompLauncher/blob/main/docs/DEVELOPERS.md) are recognized. SESAME builds argument lists locally and does not execute arbitrary manifest commands. A digest establishes which package was downloaded. It does not certify third-party code or guarantee that a game starts.

The offline snapshot and online project data are adapted from [PortedGames](https://portedgames.com/recompiled-games/) and its [Recompiled Games List](https://github.com/wangxiaoxiang5599/recompiled-games-list) under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). The snapshot retains metadata fields for search and status and omits notes and sources. Coverage depends on community reporting. Project status and Linux availability can change.

If you already have another port installed and configured, use **Games → Add game** and enter its full executable path on the Deck. During sync SESAME recognizes x86-64 Linux ELF executables, including those without an extension, and offers per-game Steam Input. The port remains responsible for importing assets, controller assignments and updates.

## Built-in game adapters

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

| Other platforms | Supported source | Native Linux release and setup |
| --- | --- | --- |
| GameCube · Luigi's Mansion | GLME01, GLMP01 or GLMJ01 rev 0, ISO, GCM, RVZ or WIA | [v1.1.8](https://github.com/rob646464/luigis-mansion-recompiled/releases/tag/v1.1.8) includes the offline compiler and pipeline cache. Allow space and time to compile. Fullscreen at launch. |
| DS · Inazuma Eleven | YEEF, YEEP, YEEI, YEES or YEEJ .nds | [IE Recomp launcher v0.1.33](https://github.com/NassCT/ie-recomp/releases/tag/launcher-v0.1.33) uses an AppImage. The first launch prepares the selected game. |
| DS · Inazuma Eleven 2 Fire Storm | BEEF, BEEP, BEES or BEEI .nds | [Same launcher](https://github.com/NassCT/ie-recomp/releases/tag/launcher-v0.1.33), separate game folder. |
| DS · Inazuma Eleven 2 Blizzard | BEBF, BEBP, BEBS or BEBI .nds | [Same launcher](https://github.com/NassCT/ie-recomp/releases/tag/launcher-v0.1.33), separate game folder. |
| 3DS · Kid Icarus Uprising | USA, Europe or Japan, ready-to-use unencrypted .3ds, .cci or .cxi | [v0.4.3](https://github.com/Angle-Brackets/UprisingRecompiled/releases/tag/v0.4.3) accepts the cartridge image directly. Use twin sticks. Optional gyro can require direct hardware access. Network matches use separate devices. |
| Xbox · Mortal Kombat Shaolin Monks | Xbox ISO or XISO with title ID 4D570029 | [OpenShao v0.6.0](https://github.com/OAleex/OpenShao/releases/tag/v0.6.0) supports two local controllers or keyboard plus controller. |
| Xbox 360 · Skate 3 | Xbox 360 ISO with title ID 454108E6 | [v2.1.1](https://github.com/mchughalex/skate3recomp/releases/tag/v2.1.1) imports the disc and uses the project's Steam Deck Vulkan presentation defaults. RB + Start opens settings. |

The [additional profiles](../src/Sesame.Windows/Data/native-ports.json) use a game-specific import procedure. DS detection checks the code, length and CRC32 against the project's dump list. Other disc and 3DS checks use game or program IDs. The port performs final validation and can reject a damaged or unsupported revision on first start. Keep the source on the same drive and path. These installs store a local reference instead of copying multi-gigabyte images.

## Graphics and controllers

New N64 profiles start fullscreen with Vulkan, automatic resolution, expanded aspect ratio, 2× MSAA and display refresh as the rendering target. Other platforms use their port's own settings. Actual frame rate, interpolation, aspect ratio in particular scenes and local multiplayer depend on the port. SESAME skips the emulator FPS profile for native launches. If frame pacing is uneven, check old Steam frame limits, then lower antialiasing or set a manual frame rate in the game. [BanjoRecomp's graphics notes](https://github.com/BanjoRecomp/BanjoRecomp#high-framerate-support) explain the effect of external limits.

Use **Check Deck controllers** (R3) to inspect SDL mappings. This checks face buttons and stick axes, plus triggers and gyro visibility where relevant. It cannot test physical button presses or see through a Steam virtual controller to its hardware. Desktop Mode, SSH and Game Mode can expose different devices. SESAME checks again inside each managed native launch. The Deck UI listens for new SDL devices while running. The app includes the Linux subset of [SDL GameControllerDB](https://github.com/mdqinc/SDL_GameControllerDB) with its zlib notice in [linux-gamecontrollers.txt](../src/Sesame.Windows/Data/linux-gamecontrollers.txt). User SDL mapping overrides take priority.

- **Native and RetroArch** use per-shortcut Steam Input. Native games inherit Steam’s device filters, use their shipped controller mappings and receive positional face buttons and paired Joy-Cons by default. When SDL detects both a virtual pad and raw Deck controls, the launcher disables the duplicate SDL Deck HID driver for that process. The game handles hot-plug and player assignment. For example, [Super Smash Bros.](https://github.com/n64hub/super-smash-bros-recomp) supports up to four pads.
- **Local multiplayer** varies by release. [Mario Party](https://github.com/n64hub/mario-party-recomp) and [Super Smash Bros.](https://github.com/n64hub/super-smash-bros-recomp) assign up to four pads in connection order. [Mario Kart 64 1.0.0](https://github.com/sonicdcer/MarioKart64Recomp/releases/tag/1.0.0) supports local multiplayer and may need player assignment. [Star Fox 64 1.0.3](https://github.com/sonicdcer/Starfox64Recomp/blob/1.0.3/src/game/input.cpp) only exposes the first controller port. Unknown limits are left unverified.
- **GameCube via Dolphin** checks connected SDL pads once per launch. Player one prefers a live Steam Virtual Gamepad, then an external pad, then the Deck. SESAME can fill empty controller slots up to four, distinguishes identical pad names by index and leaves hand-edited additional profiles alone. Reopen the game after changing the primary controller. Select **Reorder Controllers** in Steam if necessary. Native GameCube titles skip the Dolphin setup.
- **Standard gamepad shortcuts** also support per-title Steam Input for RetroArch, PS1, PS2, PS3, PSP, Xbox, Dreamcast and Saturn launchers. An emulator may still require an internal mapping.
- **Wii** uses the Joy2Wii motion profiles with Steam Input disabled. Pair each Joy-Con set with L+R. The shortcut carries the Wii system explicitly so a mixed folder still selects the correct path. Pairing Bluetooth devices, gyro calibration and application-specific motion bindings may require user input. For Majora’s Mask, follow [the project's gyro-as-mouse instructions](https://github.com/Zelda64Recomp/Zelda64Recomp#how-do-i-set-up-gyro-aiming-on-steam-deck).
- To manage a layout yourself, clear **Automatic gamepads**, sync, then change the Steam controller setting as needed. This stops further automatic changes for the shortcut. Existing Steam overrides remain. A native launch with automatic gamepads disabled also skips the SDL adjustments.

The latest automatic native or GameCube launch writes device names and the selected mode to `~/.local/share/sesame/last-gamepads.json`. No button presses are recorded. Steam Input changes are confined to the active user's `UserLocalConfigStore/apps` entries. SESAME backs up a changed file as `localconfig.vdf.sesame-input.bak`. Steam's local format is unofficial. Confirm the override in Steam if the client changes it. See [ChimeraOS's Steam integration](https://github.com/ChimeraOS/chimera/blob/master/chimera_app/steam_config.py), [Valve's gamepad guidance](https://partner.steamgames.com/doc/features/steam_controller/steam_input_gamepad_emulation_bestpractices), [SDL button positions](https://wiki.libsdl.org/SDL2/SDL_HINT_GAMECONTROLLER_USE_BUTTON_LABELS) and [SDL Joy-Con pairing](https://wiki.libsdl.org/SDL2/SDL_HINT_JOYSTICK_HIDAPI_COMBINE_JOY_CONS).

## Data and recovery

For generated profiles, launcher errors appear in `~/.local/share/sesame/last-port-error.txt` and in a desktop dialog when Zenity is available. The file may contain local paths. Errors inside an already running game belong to that game's logs. Sync limits generated packages to 2 GiB compressed and archives to 4 GiB expanded.

Each project under `~/.local/share/sesame/recomp/<id>/` has a version folder named after the first 16 characters of the release SHA-256 and a separate `data/` folder. If the required files change within the same archive, the new folder adds a revision suffix such as `-r2`. Sync again to switch to the new folder and keep the previous one intact. N64 uses `APP_FOLDER_PATH` for the normalized ROM, saves and settings. OpenShao and IE Recomp use explicit data directories. Skate 3, Luigi’s Mansion and Kid Icarus use their upstream Linux data locations and may share saves with an existing standalone install. Back up those locations and `data/` before moving anything. SESAME never imports emulator save states.

Generated profiles may also request the repository's tagged import manifest. Normal artwork requests can send titles if enabled. Back up saves before updating. Ports may keep saves and settings next to the executable or in their own user directories. SESAME preserves prior program folders and does not automatically migrate those saves. If a program folder changed, close the game, move just that version folder aside, then sync again. Keep `data/` in place. Remove an unused version only after checking saves and Steam shortcuts.

## Why these projects

| Approach evaluated | Fit for SESAME |
| --- | --- |
| [N64Recomp](https://github.com/N64Recomp/N64Recomp) with [N64ModernRuntime](https://github.com/N64Recomp/N64ModernRuntime) and [RT64](https://github.com/rt64/rt64) | A project supplies game-specific symbols, patches, runtime and rendering. Its Linux release can run directly through a Steam shortcut once the exact local game data is available. |
| [RecompLauncher](https://github.com/elripalda/RecompLauncher/blob/main/docs/FAQ.md) | Broad discovery and per-project setup. SESAME already handles scanning, artwork, Steam ownership and SSH, so it installs the projects directly. |
| [Ship of Harkinian](https://github.com/HarbourMasters/Shipwright#readme) | A native decompilation port with a separate asset conversion workflow and its own list of allowed dumps. It needs a dedicated installer. |
| [XenonRecomp](https://github.com/hedge-dev/XenonRecomp) | Translates Xbox 360 code and requires a game-specific runtime and integration. A generic disc scan cannot produce a working Linux release. |

The [embedded catalog](../src/Sesame.Windows/Data/recomps.json) records the inputs and checksums. Cartridge metadata was checked against [Libretro’s No-Intro database](https://github.com/libretro/libretro-database/blob/master/metadat/no-intro/Nintendo%20-%20Nintendo%2064.dat). For a new release, check the project's tagged game ID and [stored ROM naming](https://github.com/N64Recomp/N64ModernRuntime/blob/cdf5abbd5026fef5c364c676e4667c45e42b6863/librecomp/src/recomp.cpp), configuration directory, graphics schema, x86-64 dependencies and archive layout. Verify the GitHub asset digest before computing the installed payload digest with `recomp.payload_digest`. Keep release binaries and ROMs outside the repository.

Run `dotnet test tests/Sesame.Tests -c Release` and `python3 -B -m unittest discover -s tests/scripts -v` for offline coverage. For a Deck check, sync a supported dump, launch in Game Mode, save, change a graphics option, close the game, resync and reopen it. Verify the setting and save survive. Repeat with an external controller, then switch to an emulator and check for a single Steam tile. Test Wii and GameCube files in a mixed folder separately.
