"""Inserted into recomp.py by NativeRecomp for an installation. No release scripts run during sync."""
import re
import stat


def member_path(name):
    p = PurePosixPath(name)
    if (not p.parts or p.is_absolute() or '..' in p.parts or '\\' in name or ':' in name or
            not name.isprintable() or len(name) > 1024 or len(p.parts) > 48):
        raise ValueError('Unsafe release entry.')
    return p


def unpack_release(package, stage, game):
    name = game['asset'].lower()
    if name.endswith(('.appimage', '-linux')) or name in ('burnoutdominator.py', 'ssx-linux-installer.sh'):
        shutil.copyfile(package, stage / game['asset'])
        return
    budget = 4096 * MIB
    count = 0

    def unpack_archive(archive, target, nested=False):
        nonlocal budget, count
        links = []

        def write(path, size, mode, stream):
            nonlocal budget
            if size < 0 or size > budget:
                raise ValueError('Release exceeds expanded size limit.')
            budget -= size
            dest = target.joinpath(*path.parts)
            dest.parent.mkdir(parents=True, exist_ok=True)
            with dest.open('xb') as f:
                shutil.copyfileobj(stream, f, MIB)
            if dest.stat().st_size != size:
                raise ValueError('Incomplete release member.')
            if mode & 0o111:
                dest.chmod(0o755)

        def entry(name):
            nonlocal count
            count += 1
            if count > 32768:
                raise ValueError('Too many files in release.')
            return member_path(name)

        if zipfile.is_zipfile(archive):
            with zipfile.ZipFile(archive) as z:
                for m in z.infolist():
                    if m.is_dir():
                        continue
                    path = entry(m.filename)
                    mode = m.external_attr >> 16
                    if m.flag_bits & 1 or stat.S_IFMT(mode) not in (0, stat.S_IFREG):
                        raise ValueError('Unsupported ZIP member.')
                    with z.open(m) as s:
                        write(path, m.file_size, mode, s)
        else:
            with tarfile.open(archive, mode='r:*') as t:
                for m in t:
                    if m.isdir():
                        continue
                    path = entry(m.name)
                    if m.issym() or m.islnk():
                        src = member_path(m.linkname)
                        links.append((path, path.parent / src if m.issym() else src))
                    elif m.isfile() and not m.issparse():
                        with t.extractfile(m) as s:
                            write(path, m.size, m.mode, s)
                    else:
                        raise ValueError('Unsupported tar member.')
        # Copy internal file aliases. No symlink, hard link or device is ever created.
        for path, src in links:
            source = target.joinpath(*src.parts)
            if not source.is_file():
                raise ValueError('Unsupported archive link.')
            with source.open('rb') as s:
                write(path, source.stat().st_size, source.stat().st_mode, s)
        if not nested:
            inner = [f for f in target.rglob('*') if f.is_file() and f.name.lower().endswith(('.tar.gz', '.tar.xz', '.tgz'))]
            if len(inner) == 1 and not any(is_program(f) for f in target.rglob('*') if f.is_file()):
                unpack_archive(inner[0], inner[0].parent, True)

    unpack_archive(package, stage)


def is_program(path, allow_x86=False):
    if '.so' in path.name or path.suffix.lower() in ('.exe', '.dll', '.bin.so'):
        return False
    with path.open('rb') as f:
        h = f.read(20)
    if h[16:18] not in (b'\x02\x00', b'\x03\x00'):
        return False
    if path.suffix.lower() == '.appimage' and h[8:11] not in (b'AI\x01', b'AI\x02'):
        return False
    return (h[:6] == b'\x7fELF\x02\x01' and h[18:20] == b'\x3e\x00' or
            allow_x86 and h[:6] == b'\x7fELF\x01\x01' and h[18:20] == b'\x03\x00')


def manifest(stage, game):
    local = list(stage.rglob('recomplauncher.json'))
    try:
        if len(local) == 1 and local[0].stat().st_size <= MIB:
            raw = local[0].read_bytes()
        else:
            url = 'https://raw.githubusercontent.com/{repo}/{tag}/recomplauncher.json'.format(**game)
            with urllib.request.urlopen(url, timeout=8) as response:
                raw = response.read(MIB + 1)
        if len(raw) <= MIB:
            obj = json.loads(raw)
            if isinstance(obj, dict) and obj.get('format') == 1 and str(obj.get('repo', '')).lower() == game['repo'].lower():
                return obj
    except (OSError, ValueError, RecursionError):
        pass
    return {}


def import_mode(spec):
    """Match a small set of explicit import contracts. Never evaluate arbitrary manifest arguments."""
    start, prepare = spec.get('start') or {}, spec.get('prepare') or {}
    if not isinstance(start, dict) or not isinstance(prepare, dict) or start.get('env') or prepare.get('env'):
        return 'setup'
    if prepare and start.get('program') != prepare.get('program'):
        return 'setup'
    if not isinstance(spec.get('inputs', []), (list, dict)) or len(spec.get('inputs', [])) > 1:
        return 'setup'
    a, b = start.get('args', []), prepare.get('args', [])
    disc = ['--disc', '{input:game}', '--data-dir', '{data}', '--setup-dir', '{data}/cache/setup']
    if b == ['--prepare'] + disc and a == disc + ['--direct']:
        return 'disc'
    if b == ['--prepare', '--game={input:game}'] and a == ['--play']:
        return 'prepare'
    if b == ['--prepare', '{input:game}'] and a == ['--run', '{input:game}']:
        return 'run'
    if b == ['--prepare', '--game', '{game}'] and a == ['--game', '{game}']:
        return 'prepare-game'
    if prepare:
        return 'setup'
    if a in (['--game', '{game}'], ['--game', '{input:game}']):
        return 'game'
    if a in (['{game}'], ['{input:game}']):
        return 'path'
    if a == ['--rom={input:game}']:
        return 'rom'
    return 'setup'


def choose_program(stage, game, spec):
    files = [p for p in stage.rglob('*') if p.is_file()]
    repo = game['repo']
    adapter = game.get('adapter') or {}
    def unique(found):
        if len(found) != 1:
            raise ValueError('No unambiguous Linux program. The previous installation is unchanged.')
        return found[0].relative_to(stage).as_posix()
    if repo == 'literalynn/BurnoutDominatorReversed' and game['asset'] == 'BurnoutDominator.py':
        return 'BurnoutDominator.py', 'python'
    if repo == 'AsobiCodes/rac-rs':
        return unique([f for f in files if f.name == 'setup.sh']), 'bash'
    if repo in ('hedge-dev/UnleashedRecomp', 'sonicnext-dev/MarathonRecomp') and 'flatpak' in game['asset'].lower():
        bundles = [f for f in files if re.fullmatch(r'[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+){2,}\.flatpak', f.name)]
        return unique(bundles), 'flatpak'
    if repo == 'elmasas/lcs-recomp' and game['asset'] == 'lcs-recomp-f1371f6858ab077c6c3ad8214705c9b4f2efc10e.tar.gz':
        build = unique([p for p in files if p.as_posix().endswith('/lcs/scripts/build_linux.sh')])
        if not (stage / build).with_name('play_linux.sh').is_file():
            raise ValueError('Missing Linux launcher in source release.')
        return build, 'lcs'
    if repo == 'AmarilloNL/ssx-recomp' and game['asset'] == 'ssx-linux-installer.sh':
        return game['asset'], 'ssx'
    launchers = {
        'Legend-of-Dragoon-Modding/Severed-Chains': ('launch', 'launch.sh', 'launch-steam-deck.sh'),
        'MysteriousAeon/rayman3-hd-recompiled': ('Play.sh',),
        'rwwo8/OdysseyRecomp': ('OdysseyRecomp.sh',),
        'gustavomorinaga/project-vekta': ('project-vekta',),
        'Mango77x/MHForever': ('MHForever',),
        'MnkyArts/ProjectAvalanche': ('project-avalanche',),
        'openmoh/openmohaa': ('openmohaa',),
        'wivi514/Dead_Rising_2_Case_Zero_Xenon_Recomp': ('cz_runtime',),
        'wivi514/Dead_Rising_2_Case_West_Xenon_Recomp': ('cw_runtime',),
        'u0rhs/burnout3-native': ('b3launcher',),
        'PaulCombal/mw2-recompiled': ('mw2-launcher',),
        'jkdansereau/goldeneye-pc-port': ('ge007', 'ge007.x86_64'),
        'OpenDriver2/REDRIVER2': ('REDRIVER2',),
        'ecruells/resident-evil-pc-decomp': ('residentevil',),
    }
    preferred = [p for p in files if p.name in launchers.get(repo, ())]
    if preferred:
        chosen = unique(preferred)
        with (stage / chosen).open('rb') as f:
            if f.read(2) == b'#!':
                if repo == 'MysteriousAeon/rayman3-hd-recompiled' and (stage / chosen).with_name('Settings.sh').is_file():
                    return chosen, 'rayman'
                return chosen, 'bash'
    allow_x86 = repo in ('OpenDriver2/REDRIVER2', 'ecruells/resident-evil-pc-decomp')
    programs = [p for p in files if is_program(p, allow_x86)]
    for p in programs:
        p.chmod(0o755)
    if preferred and not adapter:
        return unique([p for p in preferred if p in programs]), import_mode(spec)
    if adapter:
        if adapter.get('system') == 'nds':
            return unique([p for p in programs if p.suffix.lower() == '.appimage']), 'adapter'
        found = [p for p in programs if p.name == adapter['exe']]
        if len(found) == 1:
            if adapter.get('system', 'n64') == 'n64' and not (found[0].parent / 'assets').is_dir():
                raise ValueError('New N64 release has a different layout.')
            return unique(found), 'adapter'
        raise ValueError('Updated program differs from this game adapter. Keep the existing version.')
    hints = (spec.get('start') or {}).get('program', []) if isinstance(spec.get('start'), dict) else []
    if isinstance(hints, str):
        hints = [hints]
    if not isinstance(hints, list):
        hints = []
    def norm(text):
        return re.sub('[^a-z0-9]', '', text.lower())
    ranked = []
    for path in programs:
        name = path.name.lower()
        if re.search('crashpad|crashreport|crashhandler|helper|uninstall|unins[0-9]|server|updater|reporter|[.]so|ffmpeg|ffprobe|compiler|clang|ld[.]lld|[.]debug|benchmark|appimagetool|^java$|^python|^wine|^sh$|^bash$', name):
            continue
        if any(s.lower() in ('binutils', 'llvm', 'tools', 'jre', 'runtime', 'redist', 'lib', 'libs', 'prepare-assets') for s in path.relative_to(stage).parts[:-1]):
            continue
        score = 0
        if path.name in hints or path.relative_to(stage).as_posix() in hints:
            score += 100
        if name.endswith('.appimage'):
            score += 40
        if 'launcher' in name or 'setup' in name:
            score += 30
        if norm(path.stem) == norm(repo.split('/')[1]):
            score += 20
        if len(norm(path.stem)) >= 4 and norm(path.stem) in norm(game['asset']):
            score += 10
        ranked.append((score, path))
    best = max((score for score, _ in ranked), default=-1)
    return unique([p for score, p in ranked if score == best]), import_mode(spec)


def goldeneye_data(rom, location):
    # Region filenames and hashes from the port's docs/user-guide.md.
    names = {
        'abe01e4aeb033b6c0836819f549c791b26cfde83': 'ge007.ntsc-final.z64',
        '167c3c433dec1f1eb921736f7d53fac8cb45ee31': 'ge007.pal-final.z64',
        '2a5dade32f7fad6c73c659d2026994632c1b3174': 'ge007.jpn-final.z64',
    }
    with source(rom) as (stream, length):
        if not 64 <= length <= MAX_ROM:
            raise ValueError('Invalid GoldenEye ROM size.')
        raw = read_at(stream, 0, length)
    normalized = big_endian(raw, raw[:4])
    name = names.get(hashlib.sha1(normalized).hexdigest())
    if not name:
        raise ValueError('GoldenEye needs an original US, EU or JP ROM.')
    folder = location / 'data'
    folder.mkdir(exist_ok=True)
    target = folder / name
    if folder.is_symlink() or target.is_symlink() or target.exists() and file_digest(target) != hashlib.sha256(normalized).hexdigest():
        raise ValueError('Existing GoldenEye data differs. Kept the original.')
    if not target.exists():
        atomic_write(target, normalized)


def generated_install(root, key, game, rom, launcher):
    if (not re.fullmatch('[a-z0-9]+', key) or not re.fullmatch('[a-f0-9]{64}', game['sha256']) or
            not re.fullmatch(r'[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+', game['repo']) or
            any(not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9_.+-]*', game[k]) or '..' in game[k]
                for k in ('tag', 'asset')) or '..' in game['repo']):
        raise ValueError('Invalid generated profile.')
    home = root / key
    data = home / 'data'
    app = home / game['sha256'][:16]
    if any(p.is_symlink() for p in (root, home, data, app)):
        raise ValueError('Unexpected link in the installation path.')
    data.mkdir(parents=True, exist_ok=True, mode=0o700)
    adapter = game.get('adapter') or {}
    standalone = rom.as_posix() == 'sesame:/port/' + key
    if not standalone and not rom.is_file():
        raise ValueError('Source file is missing. Check the SD card.')
    serial = None
    if adapter:
        if adapter['repo'] != game['repo']:
            raise ValueError('Unexpected adapter repository.')
        matched, serial = identify(rom, {key: adapter})
        if matched != key:
            raise ValueError('This dump no longer matches the adapter.')
    receipt = app / '.sesame-release.json'
    if not app.exists():
        with tempfile.TemporaryDirectory(dir=home) as tmp:
            package = Path(tmp) / 'release'
            stage = Path(tmp) / 'app'
            stage.mkdir()
            if game['repo'].lower() == 'josiahg2502-glitch/newsuperpaperbros':
                local = Path.home() / 'Downloads' / game['asset']
                if not local.is_file() or local.is_symlink() or local.stat().st_size > 1536 * MIB:
                    raise ValueError('Place your local release in ' + str(local))
                shutil.copyfile(local, package)
            else:
                download(game, package)
            if file_digest(package) != game['sha256']:
                raise ValueError('Release checksum mismatch. No executable installed.')
            unpack_release(package, stage, game)
            spec = {} if adapter or game['repo'].lower() == 'josiahg2502-glitch/newsuperpaperbros' else manifest(stage, game)
            binary, mode = choose_program(stage, game, spec)
            if (stage / '.sesame-release.json').exists() or (stage / 'sesame-recomp').exists():
                raise ValueError('Reserved launcher name in archive.')
            hashes = {p.relative_to(stage).as_posix(): file_digest(p) for p in stage.rglob('*')
                      if p.is_file() and (mode == 'lcs' or p == stage / binary or p.suffix == '.sh' or
                                         '.so' in p.name or is_program(p))}
            record = dict(repo=game['repo'], tag=game['tag'], sha256=game['sha256'], files=hashes,
                          binary=binary, mode=mode)
            atomic_write(stage / '.sesame-release.json', json.dumps(record).encode())
            stage.rename(app)
    if not receipt.is_file() or receipt.is_symlink():
        raise ValueError('No valid installation record. Keep the existing version.')
    record = json.loads(receipt.read_bytes())
    if record['sha256'] != game['sha256'] or record['repo'] != game['repo'] or record['binary'] not in record['files']:
        raise ValueError('Unexpected installation record.')
    for file, digest in record['files'].items():
        target = app.joinpath(*member_path(file).parts)
        if target.is_symlink() or not target.resolve().is_relative_to(app.resolve()) or file_digest(target) != digest:
            raise ValueError('Changed program files. Move this version folder aside, then sync again.')
    binary = record['binary']
    mode = record['mode']
    if adapter and mode != 'adapter':
        raise ValueError('Incompatible game adapter.')
    if adapter and adapter.get('system', 'n64') == 'n64':
        stored = data / adapter['rom']
        if stored.is_symlink() or (stored.exists() and stored.read_bytes() != serial):
            raise ValueError('Existing ROM data differs.')
        if not stored.exists():
            atomic_write(stored, serial)
        if not (data / 'graphics.json').exists():
            atomic_write(data / 'graphics.json', json.dumps(GRAPHICS, indent=2).encode())
    elif not standalone:
        marker = hashlib.sha256(rom.as_posix().encode()).hexdigest().upper()
        atomic_write(data / (marker + '.json'), json.dumps([str(rom.absolute()), serial]).encode())
    if not standalone and game['repo'] == 'jkdansereau/goldeneye-pc-port':
        goldeneye_data(rom, (app / binary).parent)
    if key == 'skate3':
        folder = (app / binary).parent
        defaults = folder / 'steamdeck/skate3.toml'
        if defaults.is_file() and not (folder / 'skate3.toml').exists():
            atomic_write(folder / 'skate3.toml', defaults.read_bytes())
    system = adapter.get('system', 'n64') if adapter else 'generated'
    profile = (key, system, adapter.get('players', 0), adapter.get('controls', ''))
    script = ('#!/usr/bin/python3\nPROFILE = ' + repr(profile) + '\nBINARY = ' + repr(binary)
              + '\nIMPORT_MODE = ' + repr(mode) + '\n' + launcher)
    atomic_write(app / 'sesame-recomp', script.encode(), 0o755)
