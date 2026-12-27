# SESAME

**Steam Easy Shortcut Artwork Manager Engine** — Steam Deck shortcut & artwork manager.

![SESAME](Assets/PNG_Transparent/sesame_logo_horizontal.png)

SESAME brings ROMs, PC games and apps on a Steam Deck into one searchable library. It can identify games in mixed folders, find covers and create its own Steam shortcuts.

It runs in two ways:

1. **Native on the Steam Deck**
2. **From Windows over SSH**

SESAME is unofficial and is not affiliated with Valve, Nintendo, or any other game publisher. Use it at your own risk. The authors are not liable for any loss, damage, or other consequences, in any way, arising from use of this software.

## Build your library

1. **Connect** to the Deck. Home shows your library, titles that need review and missing artwork. A scan runs in the background by default.
2. **Add existing folders** from Files → Add folder to library. Games stay where they are. Add as many sources as you need in Settings → Paths. The full scanner uses Python 3 on the Deck and checks standard SD card `Emulation/roms` folders too. With only SFTP available, add card folders explicitly.
3. **Copy games from either app** using Library → Add games or drop files or mixed folders on Home or Library. Check the file count before confirming. SESAME keeps subfolders under `Inbox` in your main ROM folder and skips files already there. Drop a complete folder for multi-disc sets that span subdirectories.
4. **Review exceptions** in Library → Needs review. Choose a system for ambiguous images, check duplicate paths and resolve missing or multiple launchers. SESAME remembers system choices for that connection and file. Changing a display name leaves the original filename intact.
5. **Find covers** for the visible titles or edit one search query. Open **Choose artwork** on the Deck or the art tabs on Windows to select a cover, wide image, hero, logo, icon or matching set. Place `Title.jpg` or `Title-cover.png` next to `Title.gba` for a local cover. The full scanner also reads names and local artwork from existing `gamelist.xml` files.
6. **Sync to Steam** when ready. Check the total selection, including titles hidden by filters. Use Select visible to limit it to the current results. The sync targets the most recently active Steam configuration, determined by file timestamps. Steam pauses during the write. SESAME verifies a backup of an existing `shortcuts.vdf` in `shortcuts.vdf.sesame.bak` first.

Automatic refresh and online cover lookup are enabled by default. Change either in **Settings → Paths** and choose **Save paths**. Online artwork requests can send titles and ROM names to the Libretro thumbnail repositories on GitHub, Steam and, when configured, SteamGridDB. With automatic lookup disabled, cached and local images remain available. Explicit cover searches still use the network.

## Native games on Steam Deck

Open **Library → Recomps** to search the cross-console project directory or review newer releases. The directory uses an adapted [PortedGames](https://portedgames.com/recompiled-games/) list under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). Daily checks during library scans contact GitHub for public metadata. Turn them off in the Recomps window to keep the cached list offline.

Scan your own dumps, then open **Library → Native recomps** for installable matches on N64, GameCube, DS, 3DS, Xbox and Xbox 360. Both the Deck app and Windows over SSH check game data locally. Select **Use native recomp on sync** to switch an existing emulator tile. Use **Select visible** to limit the selection and confirm **Sync to Steam**. The Deck verifies and installs a pinned Linux build. Keep the original game file available. Some ports compile game data at first launch.

**Automatic gamepads** manages Steam Input for supported shortcuts. **Check Deck controllers** shows visible SDL mappings, missing controls and known local player limits. The game controls in-session reconnection, player order and special hardware. Wii motion uses a separate Joy-Con setup.

For other Linux ports open **Library → Recomps → Install profiles**. Choose a local game file or a new Steam tile, then **Add to sync** and **Sync to Steam**. SESAME generates profiles for compatible GitHub releases and checks for updates. Confirm a version before installing it. A port may need game data or build tools on first launch.

See the [498-project package audit](docs/recomp-audit.csv) and [installation instructions, controller behaviour and recovery](docs/native-recomps.md).

## Manage games and files

- **Store** lists games from the library first. Choose a title to start searching or type keywords and press Enter. Online providers receive the selected game or query. Use **My packs** to see saved downloads and installations without starting a new online search. **Reset** clears all filters.
- In **Store**, use **Download** to keep a local file or **Download & install** to queue the selected game and pack. Review the destination first. The same rules handle mods, saves, textures, supported disc layouts and patches on both platforms. Unknown disc layouts may be staged in `_incoming` for review. Only isolated mods can be toggled. Removing installed content requires a record of the files or folder owned by the pack. Close the emulator before installing.
- **Game files** also accepts local Switch mods and patches. **To Dutch** works on supported N64, NES and SNES dumps. After confirmation, extracted dialogue may go to DeepL or Google. Review or export the translation before building a separate ROM.
- Open **Terminal** to use the current connection. Only run scripts you trust. To copy files without running them, use **Files**.
- **Files** accepts paths like `~/Emulation` and `../roms`. Use Ctrl+F to search the current folder by name or alias. With the file list focused, use F2 to rename, F5 to refresh or Ctrl+S to copy the selection out. Regular copies keep both files on a naming conflict. Folder copies skip nested symbolic links. Deleting a folder permanently removes its contents.
- **Apps** and **Game files** search across titles and paths. Select a game to open available folders or look up packs. Removing a manually added entry removes its shortcut definition.
- **Settings** searches across nine sections. Use **Paths → Find ROM folders** to add detected internal or SD card locations to the draft. Review them before saving. Closing settings also saves valid changes. **Revert paths** restores the last saved paths. Verify an API key separately.

## Mii editor on Steam Deck and Windows

Open **Miis** on the Deck or connect from Windows and open the same tab. Choose the Wii or Eden database. Search existing Miis, create or duplicate one, and use the part selector to edit styles, colours and proportions. The sliders adapt to the selected emulator. Changes stay in a local draft with up to 64 undo steps. The expandable database section provides backup, import, export and restore tools.

Writing emulator data is experimental. Close the emulator, keep a backup and use **Save to emulator** explicitly. SESAME checks the original database before writing and verifies the result. A draft belongs to the current session on this device. Save or export it before changing connections. Reload the database when switching devices. Avoid editing the same database in two sessions.

In Game Mode choose **Miis**. Use the D-pad or stick for choices and sliders, **A** to select, **Menu** to advance focus, **L/R** to switch parts and **B** to return. Use touch or the Steam keyboard for names. Desktop Mode also supports mouse and keyboard. The packaged Linux app includes the native renderer. If the graphics driver or renderer is unavailable, the editor reports a preview error.

## Steam Deck

Desktop Mode, no sudo. SESAME installs to `~/Applications/SESAME`. You do not need to delete that folder to update.

### Install from the Linux archive

Extract the entire archive into its own empty folder in Downloads. Run `bash install.sh` there in Desktop Mode. The installer uses the unpacked build and creates an application menu entry. For a portable run, open `./SESAME` in the extracted folder.

### First install

```bash
curl -fsSL https://raw.githubusercontent.com/ElectroBuilder/SESAME/main/install.sh | bash
```

Or from a git clone:

```bash
git clone https://github.com/ElectroBuilder/SESAME.git
cd SESAME
bash install.sh
```

### Update

Same as first install — the script overwrites `~/Applications/SESAME` in place:

```bash
curl -fsSL https://raw.githubusercontent.com/ElectroBuilder/SESAME/main/install.sh | bash
```

If you already cloned the repo:

```bash
git -C SESAME pull --ff-only && bash SESAME/install.sh
```

Or from inside the repo: `git pull --ff-only && bash install.sh` (same as `bash install.sh --update`).

The installer downloads the prebuilt Linux release (`sesame-linux-x64.tar.gz`), or builds from source if the download is unavailable.

Sessions, SSH keys and caches stay in `~/.local/share/sesame`. They are never copied into `~/Applications/SESAME`. The installer only creates empty ROM and Hydra folders; it does not ship a list of games. Games appear after SESAME scans this Deck.

```
SESAME --desktop      # windowed desktop UI
SESAME --gamemode     # fullscreen controller UI
SESAME --local        # this machine
SESAME --remote       # SSH instead of local
```

## Windows (SSH)

```powershell
dotnet run --project src\Sesame.Windows\Sesame.Windows.csproj
```

Or open `SESAME.sln`.

1. **Sessions…** — Deck IP, import a private key
2. **Connect** — selected profile, then fallbacks, optional Wake-on-LAN
3. On a Steam Deck running SESAME itself, pick **This Steam Deck** (no SSH)

## Features

- Settings: ROM / Hydra / Lutris / other game paths and Switch emulator folders (Eden, Yuzu, Ryujinx, Citron)
- File browser with ROM / mods / texture-pack drop targets
- Library with per-game launch settings, artwork, category masks, Steam shortcuts and collections
- Store tab for mods / texture packs / ROM hacks (you supply your own dumps)
- Optional in-game text tools (experimental)

SESAME does not ship ROMs or copyrighted game assets.

## Build from source

.NET 8 SDK.

```powershell
dotnet build SESAME.sln -c Release
dotnet test tests/Sesame.Tests -c Release
dotnet publish src\Sesame.Windows\Sesame.Windows.csproj -c Release
dotnet publish src\Sesame.Deck\Sesame.Deck.csproj -c Release -r linux-x64 --self-contained
```

For Linux 3D previews run `bash scripts/build-renderer-linux.sh` on the build host before publishing. The script builds a pinned FFL-Testing revision with EGL and stages its runtime in `artifacts/renderer-linux`. See the Linux job in `.github/workflows/build.yml` for build dependencies and the smoke test. The Windows job prepares the corresponding Windows renderer. Both packages require `Renderer/FFLResHigh.dat` and the `Renderer/fs/content` tree.

## Layout

| Project | Role |
| --- | --- |
| `src/Sesame.Core` | Local + SSH host, optimizer, catalog |
| `src/Sesame.Windows` | Windows WPF app |
| `src/Sesame.Deck` | Avalonia app for SteamOS |
| `src/Shared` | Editor, transfer, Store and game actions compiled into both apps |
| `Assets/` | Brand pack (icons, Steam grids) |
| `install.sh` | Steam Deck / Linux installer |

## License

MIT — see [LICENSE](LICENSE). Provided “as is”, without warranty. Use at your own risk; the authors are not liable for anything that happens if you use SESAME.
