"""Deck-side game identification and installation. All input paths stay local to the Deck."""
import array
import contextlib
import hashlib
import io
import json
import os
from pathlib import Path, PurePosixPath
import platform
import shutil
import struct
import zlib
import sys
import tarfile
import tempfile
import urllib.request
import zipfile

MIB = 1024 * 1024
EXTENSIONS = ('.n64', '.v64', '.z64')
# One N64 ROM per archive. Never use an archive member's name as a filesystem path.
MAX_ROM = 64 * MIB
GRAPHICS = dict(wm_option='Fullscreen', api_option='Vulkan', res_option='Auto',
                ar_option='Expand', rr_option='Display', msaa_option='MSAA2X')


def big_endian(data, magic):
    width = {b'\x80\x37\x12\x40': 1, b'\x37\x80\x40\x12': 2, b'\x40\x12\x37\x80': 4}.get(magic)
    if not width or len(data) % width:
        raise ValueError('Unrecognized N64 byte order.')
    if width == 1:
        return data
    words = array.array('H' if width == 2 else 'I')
    words.frombytes(data)
    words.byteswap()
    return words.tobytes()


@contextlib.contextmanager
def source(path):
    if not path.is_file():
        raise ValueError('ROM not found.')
    if path.suffix.lower() == '.zip':
        if path.stat().st_size > MAX_ROM + MIB:
            raise ValueError('Archive too large.')
        with zipfile.ZipFile(path) as archive:
            entries = [e for e in archive.infolist() if not e.is_dir()
                       and not e.filename.startswith('__MACOSX/') and e.filename.lower().endswith(EXTENSIONS)]
            if len(entries) != 1 or entries[0].flag_bits & 1:
                raise ValueError('Expected one unencrypted N64 ROM in the ZIP.')
            with archive.open(entries[0]) as stream:
                yield stream, entries[0].file_size
    elif path.suffix.lower() in EXTENSIONS:
        with path.open('rb') as stream:
            yield stream, os.fstat(stream.fileno()).st_size
    else:
        raise ValueError('Use .z64, .v64, .n64 or a single-ROM ZIP.')


def read_at(stream, offset, size):
    stream.seek(offset)
    data = stream.read(size)
    if len(data) != size:
        raise ValueError('Truncated image.')
    return data


def xbox_id(stream, length, system):
    """Only inspect the root directory and title metadata in plain disc images."""
    wanted = b'default.xbe' if system == 'xbox' else b'default.xex'
    for base in (0, 0x18300000, 0xfd90000, 0x2080000, 0x89d80000):
        if base + 0x10000 + 28 > length:
            continue
        header = read_at(stream, base + 0x10000, 28)
        if not header.startswith(b'MICROSOFT*XBOX*MEDIA'):
            continue
        sector, size = struct.unpack_from('<II', header, 20)
        if not 14 <= size <= 4 * MIB:
            continue
        root = read_at(stream, base + sector * 2048, size)
        pos = 0
        seen = set()
        while pos not in seen and pos + 14 <= size:
            seen.add(pos)
            left, right, block, count, attr, n = struct.unpack_from('<HHIIBB', root, pos)
            name = root[pos + 14:pos + 14 + n].lower()
            if name != wanted:
                pos = (left if wanted < name else right) * 4
                continue
            start = base + block * 2048
            if count < 0x120 or start + count > length or attr & 0x10:
                return ''
            data = read_at(stream, start, min(count, 65536))
            if system == 'xbox' and data.startswith(b'XBEH'):
                cert = struct.unpack_from('<I', data, 0x118)[0] - struct.unpack_from('<I', data, 0x104)[0]
                if 0x120 <= cert <= len(data) - 12:
                    return '%08X' % struct.unpack_from('<I', data, cert + 8)[0]
            if system == 'x360' and data.startswith(b'XEX2'):
                for i in range(min(512, struct.unpack_from('>I', data, 20)[0])):
                    key, offset = struct.unpack_from('>II', data, 24 + 8 * i)
                    if key == 0x40006 and 24 <= offset <= len(data) - 24:
                        return '%08X' % struct.unpack_from('>I', data, offset + 12)[0]
            break
    return ''


def cartridge_id(stream, length, system, ext):
    if system in ('xbox', 'x360') and ext in ('.iso', '.xiso'):
        return xbox_id(stream, length, system)
    header = read_at(stream, 0, 512)
    if system == 'gc':
        if ext in ('.rvz', '.wia') and header[:4] in (b'RVZ\x01', b'WIA\x01'):
            header = header[0x58:]
        elif ext not in ('.iso', '.gcm'):
            return ''
        if header[28:32] == b'\xc2\x33\x9f\x3d' and header[7] == 0:
            return header[:6].decode('ascii')
    if system == 'nds' and ext == '.nds':
        return header[12:16].decode('ascii')
    if system == '3ds' and ext in ('.cci', '.3ds', '.cxi'):
        if header[256:260] == b'NCSD':
            header = read_at(stream, 512 * struct.unpack_from('<I', header, 0x120)[0], 512)
        if header[256:260] == b'NCCH' and header[0x18f] & 4:
            return '%016X' % struct.unpack_from('<Q', header, 0x118)[0]
    return ''


def identify_port(path, catalog, system):
    with path.open('rb') as stream:
        size = os.fstat(stream.fileno()).st_size
        serial = cartridge_id(stream, size, system, path.suffix.lower())
        for key, game in catalog.items():
            if serial not in game['ids']:
                continue
            if system == 'nds':
                checks = [d['crc32'] for d in game['dumps'] if size == d['size'] <= 512 * MIB]
                if not checks:
                    return '!' + key, None
                crc = 0
                stream.seek(0)
                for block in iter(lambda: stream.read(MIB), b''):
                    crc = zlib.crc32(block, crc)
                if '%08x' % crc not in checks:
                    return '!' + key, None
            return key, serial
    return '', None

def identify(path, catalog):
    system = next(iter(catalog.values())).get('system', 'n64')
    if system != 'n64':
        return identify_port(path, catalog, system)
    with source(path) as (stream, size):
        first = stream.read(64)
        header = big_endian(first, first[:4])
        # Filter by cartridge code before reading megabytes from an SD card.
        for key, game in catalog.items():
            if header[59:62] != game['serial'][:3].encode('ascii'):
                continue
            if header[59:63] == game['serial'].encode('ascii') and size == game['bytes'] <= MAX_ROM:
                data = big_endian(first + stream.read(size - 64 + 1), first[:4])
                if len(data) == size and hashlib.sha1(data).hexdigest() == game['sha1']:
                    return key, data
            return '!' + key, None  # Known cartridge, incompatible region, revision or modification.
    return '', None


def scan(path, catalog):
    try:
        return identify(path, catalog)[0]
    except Exception:
        # A broken or encrypted archive cannot invalidate the rest of the library.
        return ''


def download(game, target):
    url = 'https://github.com/{repo}/releases/download/{tag}/{asset}'.format(**game)
    if game['repo'] == 'elmasas/lcs-recomp' and game['asset'] == 'lcs-recomp-f1371f6858ab077c6c3ad8214705c9b4f2efc10e.tar.gz':
        url = 'https://github.com/elmasas/lcs-recomp/archive/f1371f6858ab077c6c3ad8214705c9b4f2efc10e.tar.gz'
    request = urllib.request.Request(url, headers={'User-Agent': 'SESAME-Deck'})
    with urllib.request.urlopen(request, timeout=40) as response, target.open('xb') as out:
        if not response.geturl().startswith('https://'):
            raise ValueError('Unexpected download redirect.')
        for part in iter(lambda: response.read(MIB), b''):
            if out.tell() + len(part) > (2048 if game.get('generated') else 200) * MIB:
                raise ValueError('Release exceeds size limit.')
            out.write(part)


def file_digest(path):
    digest = hashlib.sha256()
    with path.open('rb') as f:
        for part in iter(lambda: f.read(MIB), b''):
            digest.update(part)
    return digest.hexdigest()


def unpack_port(package, dest, game):
    # The allowlist is from the embedded release profile, never from downloaded metadata.
    mapping = game['files']
    def extract(entries):
        remaining = set(mapping)
        budget = 640 * MIB
        for name, size, regular, opener in entries:
            if name not in mapping:
                continue
            if name not in remaining or not regular or not 0 <= size <= budget:
                raise ValueError('Invalid native release entry.')
            remaining.remove(name)
            budget -= size
            path = PurePosixPath(mapping[name])
            if not path.parts or path.is_absolute() or '..' in path.parts or '\\' in str(path) or ':' in str(path):
                raise ValueError('Invalid program path.')
            target = dest.joinpath(*path.parts)
            target.parent.mkdir(parents=True, exist_ok=True)
            with opener() as src, target.open('xb') as out:
                shutil.copyfileobj(src, out)
        if remaining:
            raise ValueError('Incomplete native release.')
    if game['asset'].endswith('.AppImage'):
        shutil.copyfile(package, dest / game['exe'])
    elif game['asset'].endswith('.zip'):
        with zipfile.ZipFile(package) as z:
            extract((m.filename, m.file_size, not m.is_dir(), lambda: z.open(m)) for m in z.infolist())
    else:
        with tarfile.open(package, mode='r:gz') as t:
            extract((m.name, m.size, m.isfile(), lambda: t.extractfile(m)) for m in t)


def unpack(package, dest, game):
    if file_digest(package) != game['sha256']:
        raise ValueError('Release checksum mismatch. No executable installed.')
    if 'files' in game:
        unpack_port(package, dest, game)
    else:
        unpack_n64(package, dest, game)
    binary = dest / game['exe']
    with binary.open('rb') as f:
        header = f.read(20)
    if header[:6] != b'\x7fELF\x02\x01' or header[18:20] != b'\x3e\x00':
        raise ValueError('Expected a Linux x86-64 executable.')
    binary.chmod(0o755)


def unpack_n64(package, dest, game):
    # Some project releases wrap the Linux tarball in a ZIP. Others have one extra directory.
    if game['asset'].endswith('.zip'):
        with zipfile.ZipFile(package) as archive:
            entry, = archive.infolist()
            if entry.filename != game['exe'] + '.tar.gz' or entry.file_size > 64 * MIB:
                raise ValueError('Unexpected release layout.')
            tar = tarfile.open(fileobj=io.BytesIO(archive.read(entry)), mode='r:gz')
    else:
        tar = tarfile.open(package, mode='r:gz')
    with tar:
        total = 0
        for i, member in enumerate(tar):
            path = PurePosixPath(member.name)
            total += member.size
            if (i >= 1024 or total > 192 * MIB or member.size < 0 or not path.parts
                    or path.is_absolute() or '..' in path.parts or '\\' in member.name
                    or ':' in member.name or not (member.isdir() or member.isfile())):
                raise ValueError('Invalid release entry.')
            if member.isdir():
                continue
            if path.parts[0] == game['asset'].removesuffix('.tar.gz'):
                path = path.relative_to(path.parts[0])
            target = dest.joinpath(*path.parts)
            target.parent.mkdir(parents=True, exist_ok=True)
            with tar.extractfile(member) as src, target.open('xb') as out:
                shutil.copyfileobj(src, out)
    if not (dest / 'assets').is_dir() or not (dest / 'recompcontrollerdb.txt').is_file():
        raise ValueError('Incomplete release.')


def atomic_write(path, data, mode=0o600):
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as stream:
        tmp = Path(stream.name)
        try:
            stream.write(data)
            stream.close()
            tmp.chmod(mode)
            os.replace(tmp, path)
        finally:
            tmp.unlink(missing_ok=True)


def payload_digest(directory, game):
    """Verify the runtime, assets and controller database. Ignore generated logs and caches."""
    digest = hashlib.sha256()
    for path in sorted(directory.rglob('*'), key=lambda p: p.as_posix()):
        relative = path.relative_to(directory)
        if 'files' in game:
            if relative.as_posix() not in game['files'].values() and '.so' not in path.name:
                continue
        elif relative.parts[0] not in ('assets', game['exe'], 'recompcontrollerdb.txt', 'portable.txt') \
                and '.so' not in path.name:
            continue
        if path.is_symlink():
            raise ValueError('Unexpected link in ' + str(directory))
        if not path.is_file():
            continue
        digest.update(relative.as_posix().encode() + b'\0')
        with path.open('rb') as stream:
            file_hash = hashlib.sha256()
            for block in iter(lambda: stream.read(MIB), b''):
                file_hash.update(block)
            digest.update(file_hash.digest())
    return digest.hexdigest()


# SESAME_PORT_INSTALLER


def install(root, key, game, rom, launcher):
    if game.get('generated'):
        return generated_install(root, key, game, rom, launcher)
    actual, data = identify(rom, {key: game})
    if actual != key:
        raise ValueError('ROM changed or does not match. Rescan the library.')
    home = root / key
    config = home / 'data'
    if any(p.is_symlink() for p in (root, home, config)):
        raise ValueError('Unexpected link in the installation path.')
    config.mkdir(parents=True, exist_ok=True, mode=0o700)
    if game.get("system", "n64") == "n64":
        stored = config / game['rom']
        if stored.is_symlink() or (stored.exists() and (not stored.is_file() or stored.stat().st_size != len(data)
                                                       or stored.read_bytes() != data)):
            raise ValueError('Different game data already exists in ' + str(config))
    # Keep saves and options outside the versioned program directory. A failed
    # update never replaces the previous release or touches Steam.
    # A revised file list can use the same archive. Keep the previous install intact.
    revision = game.get('revision', 1)
    suffix = f'-r{revision}' if revision > 1 else ''
    app = home / (game['sha256'][:16] + suffix)
    if not app.exists():
        with tempfile.TemporaryDirectory(dir=home) as tmp:
            package = Path(tmp) / 'release'
            stage = Path(tmp) / 'app'
            stage.mkdir()
            download(game, package)
            unpack(package, stage, game)
            if payload_digest(stage, game) != game['payload']:
                raise ValueError('Extracted release did not match the catalog.')
            stage.rename(app)
    elif app.is_symlink() or payload_digest(app, game) != game['payload']:
        raise ValueError('Changed program files. Move this version folder aside and sync again: ' + str(app))
    (app / game['exe']).chmod(0o755)
    for tool in game.get('tools', []):
        (app / tool).chmod(0o755)
    if game.get('system', 'n64') == 'n64':
        if not stored.exists():
            atomic_write(stored, data)
        graphics = config / 'graphics.json'
        if not graphics.exists():
            atomic_write(graphics, json.dumps(GRAPHICS, indent=2).encode())
    else:
        marker = hashlib.sha256(str(rom).replace(chr(92), '/').encode()).hexdigest().upper()
        atomic_write(config / (marker + '.json'), json.dumps([str(rom.absolute()), data]).encode())
        if key == 'skate3' and not (app / 'skate3.toml').exists():
            atomic_write(app / 'skate3.toml', (app / 'steamdeck/skate3.toml').read_bytes())
    # Executable name comes exclusively from the embedded catalog. No ROM
    # path or command from the library is interpolated into this launcher.
    profile = (key, game.get('system', 'n64'), game.get('players', 0), game.get('controls', ''))
    script = '#!/usr/bin/python3\nPROFILE = ' + repr(profile) + '\nBINARY = ' + repr(game['exe']) + '\n' + launcher
    atomic_write(app / 'sesame-recomp', script.encode(), 0o755)


def main():
    mode, raw, *args = sys.argv[1:]
    catalog = json.loads(raw)
    if mode == 'scan':
        return [scan(Path(path), catalog) for path in args]
    if mode != 'install' or sys.platform != 'linux' or platform.machine() != 'x86_64':
        raise ValueError('Native releases require a Linux x86-64 Deck.')
    key, rom, launcher = args
    install(Path.home() / '.local/share/sesame/recomp', key, catalog[key], Path(rom), launcher)
    return 'installed'


if __name__ == '__main__':
    try:
        print('SESAME:' + json.dumps(main()))
    except Exception as error:
        print('SESAME:' + json.dumps(str(error)))
        sys.exit(1)
