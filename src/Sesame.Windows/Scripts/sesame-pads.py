"""Probe live SDL gamepads at launch, in the Steam shortcut's own environment."""
import ctypes as c
import json
import os
from pathlib import Path
import re
import sys
import tempfile

MAPPINGS = ''


def inspect_device(lib, index, sdl3):
    prefix = 'SDL_' if sdl3 else 'SDL_GameController'
    op = getattr(lib, 'SDL_OpenGamepad' if sdl3 else prefix + 'Open')
    op.restype = c.c_void_p
    pad = c.c_void_p(op(index))
    if not pad:
        return None
    try:
        def method(v3, v2):
            return getattr(lib, 'SDL_' + (v3 if sdl3 else 'GameController' + v2))
        name = method('GetGamepadName', 'Name')
        name.restype = c.c_char_p
        result = dict(name=(name(pad) or b'Gamepad').decode(errors='replace')[:100])
        try:
            axis = method('GamepadHasAxis', 'HasAxis')
            button = method('GamepadHasButton', 'HasButton')
            axis.restype = button.restype = c.c_bool if sdl3 else c.c_int
            result.update(left=bool(axis(pad, 0) and axis(pad, 1)),
                          right=bool(axis(pad, 2) and axis(pad, 3)),
                          triggers=bool(axis(pad, 4) and axis(pad, 5)),
                          buttons=all(button(pad, i) for i in range(4)))
            sensor = method('GamepadHasSensor', 'HasSensor')
            sensor.restype = axis.restype
            result['gyro'] = bool(sensor(pad, 2))
        except AttributeError:
            pass  # Older versions of SDL cannot answer every capability question.
        return result
    finally:
        getattr(lib, 'SDL_CloseGamepad' if sdl3 else prefix + 'Close')(pad)


def devices(sdl3):
    lib = c.CDLL('libSDL3.so.0' if sdl3 else 'libSDL2-2.0.so.0')
    lib.SDL_Init.restype = c.c_bool if sdl3 else c.c_int
    init = lib.SDL_Init(0x2000)
    if (sdl3 and not init) or (not sdl3 and init != 0):
        raise OSError('SDL gamepads unavailable')
    try:
        if sdl3:
            count = c.c_int()
            lib.SDL_GetGamepads.restype = c.POINTER(c.c_uint32)
            ids = lib.SDL_GetGamepads(c.byref(count))
            try:
                indexes = [ids[i] for i in range(min(count.value, 32))] if ids else []
            finally:
                lib.SDL_free(ids)
        else:
            indexes = [i for i in range(min(lib.SDL_NumJoysticks(), 32)) if lib.SDL_IsGameController(i)]
        return [info for i in indexes if (info := inspect_device(lib, i, sdl3))]
    finally:
        lib.SDL_Quit()


def connected(prefer_sdl3):
    available = False
    for version in (prefer_sdl3, not prefer_sdl3):
        try:
            pads = devices(version)
            available = True
            if pads:
                return pads
        except (OSError, AttributeError):
            pass
    return [] if available else None


def assess(input_devices, key, players):
    if input_devices is None:
        return 'SDL controller check unavailable. Steam Input can still provide a pad in Game Mode.'
    if not input_devices:
        return 'No mapped pads visible here. Connect a pad or try Game Mode. Steam Input may supply a virtual pad at launch.'
    descriptions = []
    virtual = any('steam virtual gamepad' in d['name'].lower() for d in input_devices)
    needed = ['buttons', 'left']
    if key in ('skate3', 'uprising', 'luigi', 'openshao'):
        needed.append('right')
    if key in ('skate3', 'luigi'):
        needed.append('triggers')
    count = 0
    for pad in input_devices:
        name = pad['name']
        if virtual and 'steam deck' in name.lower():
            continue
        missing = [k for k in needed if pad.get(k) is False]
        if missing:
            desc = 'check ' + ', '.join({'left': 'left stick', 'right': 'right stick',
                                          'buttons': 'A/B/X/Y'}.get(k, k) for k in missing)
        elif any(k not in pad for k in needed):
            desc = 'mapping unknown'
        else:
            desc = 'mapped'
            count += 1
        if key == 'uprising':
            desc += ', gyro visible' if pad.get('gyro') else ', use sticks if gyro is hidden'
        descriptions.append(name + ' (' + desc + ')')
    result = ' · '.join(descriptions)
    if players:
        result += f'\n{min(count, players)} mapped for up to {players} local player(s).'
        if count > players:
            result += ' Extra pads can stay connected.'
    return result


def default_hints(env):
    # Keep Steam's own per-device masks, including mixed native/virtual setups.
    env.setdefault('SDL_GAMECONTROLLER_USE_BUTTON_LABELS', '0')
    env.setdefault('SDL_JOYSTICK_HIDAPI_COMBINE_JOY_CONS', '1')
    if MAPPINGS and not any(k in env for k in ('SDL_GAMECONTROLLERCONFIG_FILE', 'SDL_GAMECONTROLLERCONFIG')):
        import base64
        import gzip
        try:
            path = Path.home() / '.local/share/sesame/linux-gamecontrollers.txt'
            path.parent.mkdir(exist_ok=True, parents=True)
            data = gzip.decompress(base64.b64decode(MAPPINGS)).decode('utf-8')
            if not path.is_symlink() and (not path.exists() or path.read_bytes() != data.encode()):
                atomic_text(path, data)
            if not path.is_symlink():
                env['SDL_GAMECONTROLLERCONFIG_FILE'] = str(path)
        except OSError:
            pass


def gc_slots(pads):
    names = [p for p in pads if p and p.isprintable() and len(p) <= 128 and not any(ch in p for ch in '[]=;#')]
    virtual = [p for p in names if 'steam virtual gamepad' in p.lower()]
    others = [p for p in names if p not in virtual and 'steam deck' not in p.lower()]
    deck = [] if virtual else [p for p in names if 'steam deck' in p.lower()]
    indexes = {}
    slots = []
    for name in (virtual + others + deck)[:4]:
        index = indexes.get(name, 0)
        slots.append('SDL/%d/%s' % (index, name))
        indexes[name] = index + 1
    return slots


def choose_gc(pads):
    return next(iter(gc_slots(pads)), None)


def bind_extra_gc(config, slots):
    """Fill unused Dolphin slots only. Stop managing any slot edited by the user."""
    import hashlib
    settings = config / 'Dolphin.ini'
    mappings = config / 'GCPadNew.ini'
    marker = config / '.sesame-gc-extra.json'
    if (not slots or any(p.is_symlink() for p in (settings, mappings, marker))
            or not settings.is_file() or not mappings.is_file()):
        return
    previous = json.loads(marker.read_text(encoding='utf-8')) if marker.is_file() else {}
    if not previous and len(slots) == 1:
        return
    base = mappings.read_bytes().decode('utf-8')
    ini = settings.read_bytes().decode('utf-8')
    core = re.search(r'(?ims)^\[Core\][^\n]*\n(.*?)(?=^\[|\Z)', ini)
    main = re.search(r'(?ims)^\[GCPad1\][^\n]*\n(.*?)(?=^\[|\Z)', base)
    if not main or not core or not re.search(r'(?im)^Buttons/A\s*=', main[1]):
        return
    device = re.compile(r'(?im)^Device[ \t]*=[ \t]*([^\r\n]*)')
    first = device.search(main[1])
    if not first or first[1].strip() != slots[0]:
        return
    updates = {}
    content = base
    body = core[1]
    available = slots[1:]
    pad_newline = '\r\n' if '\r\n' in base else '\n'
    ini_newline = '\r\n' if '\r\n' in ini else '\n'

    def fingerprint(text):
        return hashlib.sha256(text.strip().encode()).hexdigest()

    def port_info(i):
        port = re.search(r'(?im)^SIDevice%d[ \t]*=[ \t]*([^\r\n]*)' % i, body)
        return port, port[1].strip() if port else '0'

    for match in re.finditer(r'(?ims)^\[GCPad([234])\][^\n]*\n(.*?)(?=^\[|\Z)', base):
        index = int(match[1]) - 1
        owned = previous.get(str(index))
        # A manual port change also reserves its device, even if the bindings stayed the same.
        if not owned or fingerprint(match[2]) != owned['layout'] or port_info(index)[1] != owned['state']:
            for name in device.findall(match[2]):
                if name.strip() in available:
                    available.remove(name.strip())
    for i in range(1, 4):
        key = str(i)
        section = re.search(r'(?ims)^\[GCPad%d\][^\n]*\n(.*?)(?=^\[|\Z)' % (i + 1), content)
        port, state = port_info(i)
        owned = previous.get(key)
        if owned:
            if not section or fingerprint(section[1]) != owned['layout'] or state != owned['state']:
                continue
        elif (section and section[1].strip()) or state != '0':
            continue
        if not available and not owned:
            continue
        target = available.pop(0) if available else None
        new_state = '6' if target else '0'
        if target:
            layout = main[1][:first.start(1)] + target + main[1][first.end(1):]
            if not layout.endswith('\n'):
                layout += pad_newline
            if section:
                content = content[:section.start(1)] + layout + content[section.end(1):]
            else:
                content = content.rstrip('\r\n') + pad_newline + f'[GCPad{i + 1}]' + pad_newline + layout
        else:
            layout = section[1]
        if port:
            body = body[:port.start(1)] + new_state + body[port.end(1):]
        else:
            body = body.rstrip('\r\n') + ini_newline + f'SIDevice{i} = {new_state}' + ini_newline
        updates[key] = dict(layout=fingerprint(layout), state=new_state)
    updated = ini[:core.start(1)] + body + ini[core.end(1):]
    if content != base or updated != ini:
        if mappings.read_bytes() != base.encode() or settings.read_bytes() != ini.encode():
            return
        if content != base:
            atomic_text(mappings, content)
        if updated != ini:
            atomic_text(settings, updated)
    if updates != previous:
        atomic_text(marker, json.dumps(updates))


def atomic_text(path, text):
    with tempfile.NamedTemporaryFile('w', encoding='utf-8', newline='', dir=path.parent, delete=False) as f:
        f.write(text)
    os.replace(f.name, path)


def bind_gc(config, selected):
    path = config / 'GCPadNew.ini'
    last = config / '.sesame-gcpad'
    if not selected or not path.is_file() or path.is_symlink():
        return
    original = path.read_bytes().decode('utf-8')
    section = re.search(r'(?ims)^\[GCPad1\][^\n]*\n(.*?)(?=^\[|\Z)', original)
    if not section:
        return
    match = re.search(r'(?im)^Device[ \t]*=[ \t]*([^\r\n]*)', section[1])
    if not match:
        return
    previous = last.read_text(encoding='utf-8') if last.is_file() else ''
    current = match[1].strip()
    if current == selected or current not in ('', previous, 'SDL/0/Steam Deck Controller',
                                                'SDL/0/Steam Virtual Gamepad'):
        return  # Do not override a manually selected device, adapter or profile.
    start = section.start(1)
    updated = original[:start + match.start(1)] + selected + original[start + match.end(1):]
    atomic_text(path, updated)
    atomic_text(last, selected)


def configure(pads, gc, env):
    if gc:
        selected = choose_gc(pads)
        for folder in ('.config/dolphin-emu', '.var/app/org.DolphinEmu.dolphin-emu/config/dolphin-emu'):
            bind_gc(Path.home() / folder, selected)
            bind_extra_gc(Path.home() / folder, gc_slots(pads))
        return selected
    # Only suppress a second raw Deck device when Steam is already delivering
    # a virtual gamepad. External controllers still hot-plug through SDL.
    if any('steam virtual gamepad' in p.lower() for p in pads) and any('steam deck' in p.lower() for p in pads):
        env.setdefault('SDL_JOYSTICK_HIDAPI_STEAMDECK', '0')
        return 'Steam Input + SDL'
    return 'SDL'


def launch_args(directory, binary, key, system, env):
    config = directory.parent / 'data'
    if system == 'n64':
        env['APP_FOLDER_PATH'] = str(config)
        return []
    marker = next((arg[9:] for arg in sys.argv[1:] if re.fullmatch(r'--rom-id=[0-9A-F]{64}', arg)), None)
    if marker is None:
        raise ValueError('Missing game reference. Sync the shortcut again.')
    source, serial = json.loads((config / (marker + '.json')).read_text(encoding='utf-8'))
    if not Path(source).is_absolute() or not Path(source).is_file():
        raise ValueError('Original game file missing. Check the SD card or sync again.')
    if key == 'openshao':
        saves = config / 'saves'
        saves.mkdir(exist_ok=True)
        return ['--no-launcher', '--disc', source, '--data-dir', str(config), '--save-dir', str(saves)]
    if key == 'skate3':
        env.pop('LD_LIBRARY_PATH', None)  # Upstream Steam Deck wrapper uses system libraries.
        env['SKATE3_INSTALL_ISO'] = source
        return []
    if key == 'uprising':
        return [source]
    if key == 'luigi':
        flag = {'GLME01': '--us-disc', 'GLMP01': '--pal-disc', 'GLMJ01': '--jpn-disc'}[serial]
        return [flag, source, '--setup-auto', '--fullscreen']
    if system == 'nds':
        import subprocess
        env.setdefault('APPIMAGE_EXTRACT_AND_RUN', '1')
        if not (config / 'game/prepared.txt').is_file():
            subprocess.run([binary, '--prepare', '--data', str(config), '--' + key + '=' + source],
                           env=env, check=True)
        return ['--play', '--data', str(config), '--game=' + key]
    raise ValueError('Unknown native port.')


def generated_launch(directory, binary, env):
    """Fixed import adapters only. Neither commands nor argument lists come from the web."""
    import subprocess
    mode = IMPORT_MODE
    if binary.lower().endswith('.appimage'):
        env.setdefault('APPIMAGE_EXTRACT_AND_RUN', '1')
    if mode == 'python':
        return ['/usr/bin/python3', binary]
    if mode == 'bash':
        return ['/bin/bash', binary]
    if mode == 'rayman':
        stamp = directory / '.sesame-rayman-ready'
        if not stamp.exists():
            subprocess.run(['/bin/bash', str(Path(binary).with_name('Settings.sh'))], env=env, check=True)
            atomic_text(stamp, 'setup')
        return ['/bin/bash', binary]
    if mode == 'lcs':
        scripts = Path(binary).parent
        exe = scripts.parents[1] / 'out/lcs-linux/lcs/LCSNative'
        game = Path.home() / 'Games/LCSNative/game'
        if not (game / 'EBOOT.ELF').is_file() or not (game / 'PSP_GAME').is_dir():
            raise ValueError('Prepared game folder missing: ' + str(game))
        if not exe.is_file():
            subprocess.run(['/bin/bash', binary], env=env, check=True)
        return ['/bin/bash', str(scripts / 'play_linux.sh'), str(game)]
    if mode == 'flatpak':
        app_id = Path(binary).stem
        stamp = directory / '.sesame-flatpak-ready'
        if not stamp.exists():
            subprocess.run(['/usr/bin/flatpak', '--user', 'install', '--bundle', '--or-update',
                            '--noninteractive', binary], check=True)
            atomic_text(stamp, app_id)
        return ['/usr/bin/flatpak', 'run', '--user', app_id]
    marker = next((arg[9:] for arg in sys.argv[1:] if re.fullmatch(r'--rom-id=[0-9A-F]{64}', arg)), None)
    if not marker:
        raise ValueError('Missing game reference. Sync the shortcut again.')
    config = directory.parent / 'data'
    path = config / (marker + '.json')
    if mode == 'ssx':
        target = directory / 'build'
        exe = target / 'source/dist/SSX'
        if not exe.is_file():
            args = ['/bin/bash', binary, '--folder', str(target), '--no-menu']
            if path.is_file():
                iso = Path(json.loads(path.read_text(encoding='utf-8'))[0])
                if iso.is_absolute() and iso.is_file() and iso.suffix.lower() == '.iso':
                    args.extend(['--iso', str(iso)])
            subprocess.run(args, env=env, check=True)
        if not exe.is_file():
            raise ValueError('SSX build incomplete. Retry in Desktop Mode.')
        os.chdir(exe.parent)
        return [str(exe)]
    if mode == 'setup' or not path.is_file():
        return [binary]
    source, _ = json.loads(path.read_text(encoding='utf-8'))
    if not Path(source).is_absolute() or not Path(source).is_file():
        raise ValueError('Original game file missing. Check the SD card or sync again.')
    prepare = []
    if mode == 'disc':
        common = ['--disc', source, '--data-dir', str(config), '--setup-dir', str(config / 'cache/setup')]
        prepare, play = ['--prepare'] + common, common + ['--direct']
    elif mode == 'prepare':
        prepare, play = ['--prepare', '--game=' + source], ['--play']
    elif mode == 'run':
        prepare, play = ['--prepare', source], ['--run', source]
    elif mode == 'prepare-game':
        prepare, play = ['--prepare', '--game', source], ['--game', source]
    elif mode == 'game':
        play = ['--game', source]
    elif mode == 'path':
        play = [source]
    elif mode == 'rom':
        play = ['--rom=' + source]
    else:
        raise ValueError('Unknown game import mode.')
    stamp = directory / ('.prepared-' + marker)
    if prepare and not stamp.is_file():
        subprocess.run([binary] + prepare, env=env, check=True)
        atomic_text(stamp, mode)
    return [binary] + play


def main():
    key, system, players, controls = globals().get('PROFILE', ('gc', 'gc', 0, ''))
    gc = 'BINARY' not in globals()
    if gc and '--probe' in sys.argv[1:]:
        default_hints(os.environ)
        print('SESAME:' + json.dumps(assess(connected(True), sys.argv[2], int(sys.argv[3]))))
        return
    if gc or '--manual' not in sys.argv[1:]:
        default_hints(os.environ)
        try:
            info = connected(gc or system != 'n64')
            pads = [d['name'] for d in info or []]
            report = dict(pads=pads, devices=info, selected=configure(pads, gc, os.environ),
                          advice=assess(info, key, players), controls=controls)
        except Exception as error:
            report = dict(error=str(error))
        try:
            logs = Path.home() / '.local/share/sesame'
            logs.mkdir(exist_ok=True, parents=True)
            atomic_text(logs / 'last-gamepads.json', json.dumps(dict(
                game='GameCube' if gc else BINARY, **report), indent=2))
        except OSError:
            pass
    if not gc:
        directory = Path(__file__).resolve().parent
        binary = str(directory / BINARY)
        os.chdir(Path(binary).parent)
        if system == 'generated':
            command = generated_launch(directory, binary, os.environ)
        else:
            command = [binary] + launch_args(directory, binary, key, system, os.environ)
        os.execv(command[0], command)


def show_launch_error(error):
    # A Steam shortcut normally has no visible terminal.
    import subprocess
    message = str(error)[:800]
    try:
        log = Path.home() / '.local/share/sesame'
        log.mkdir(exist_ok=True, parents=True)
        atomic_text(log / 'last-port-error.txt', BINARY + '\n' + message)
        if (os.getenv('DISPLAY') or os.getenv('WAYLAND_DISPLAY')) and Path('/usr/bin/zenity').is_file():
            subprocess.run(['/usr/bin/zenity', '--error', '--no-markup', '--title=SESAME',
                            '--text=Could not start this port. Try Desktop Mode for setup.\n\n' + message],
                           timeout=120, check=False)
    except (OSError, subprocess.SubprocessError):
        pass


if __name__ == '__main__':
    try:
        main()
    except Exception as error:
        if 'IMPORT_MODE' in globals():
            show_launch_error(error)
        raise
