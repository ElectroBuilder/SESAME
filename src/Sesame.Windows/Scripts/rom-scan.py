"""Return metadata only. Platform selection and grouping live in RomScan.cs."""
import glob
import json
import os
import sys
import zipfile
import xml.etree.ElementTree as ET


def metadata(folder, path):
    """Use existing EmulationStation names and local covers, never external XML paths."""
    result = {}
    try:
        if os.path.getsize(path) > 16 * 1024 * 1024:
            return result
        with open(path, 'rb') as stream:
            xml = stream.read(16 * 1024 * 1024)
        if b'<!DOCTYPE' in xml or b'<!ENTITY' in xml:
            return result
        parent = os.path.realpath(folder)

        def local(value):
            if not value:
                return None
            target = os.path.realpath(os.path.join(folder, value))
            if os.path.commonpath((parent, target)) == parent and os.path.isfile(target):
                return target
            return None

        for game in ET.fromstring(xml).findall('game'):
            rom = local(game.findtext('path'))
            if not rom:
                continue
            fields = {}
            title = (game.findtext('name') or '').strip()
            if title and len(title) <= 180 and title.isprintable():
                fields['Title'] = title
            cover = local(game.findtext('image') or game.findtext('thumbnail'))
            if cover and cover.lower().endswith(('.png', '.jpg', '.jpeg')):
                fields['Cover'] = cover
            result[rom] = fields
    except (OSError, ValueError, ET.ParseError):
        pass
    return result


def scan(roots, skip, extensions):
    seen = set()
    known = {}
    for source in roots:
        source = os.path.normpath(source)
        for folder, dirs, files in os.walk(source, followlinks=True):
            real = os.path.realpath(folder)
            if real in seen or os.path.relpath(folder, source).count(os.sep) >= 24:
                dirs.clear()
                continue
            seen.add(real)
            dirs[:] = sorted(d for d in dirs if not d.startswith('.') and d.lower() not in skip
                             and os.path.realpath(os.path.join(folder, d)) != os.path.abspath(os.sep))
            if 'gamelist.xml' in files:
                known.update(metadata(folder, os.path.join(folder, 'gamelist.xml')))
            images = {f.lower(): f for f in files if f.lower().endswith(('.png', '.jpg', '.jpeg'))}
            for name in sorted(files):
                stem, ext = os.path.splitext(name)
                ext = ext.lower()
                if name.startswith('.') or ext not in extensions:
                    continue
                path = os.path.join(folder, name)
                if not os.path.isfile(path):
                    continue
                row = dict(Path=os.path.realpath(path), Folder=folder, Name=name)
                row.update(known.get(row['Path'], {}))
                for suffix in ('.png', '.jpg', '.jpeg', '-cover.png', '-cover.jpg'):
                    image = images.get(stem.lower() + suffix)
                    if image:
                        row['Cover'] = os.path.join(folder, image)
                        break
                try:
                    if ext == '.zip':
                        with zipfile.ZipFile(path) as archive:
                            row['Entries'] = [i.filename for i in archive.infolist()[:512]
                                              if not i.is_dir() and not i.filename.startswith('__MACOSX/')]
                    elif ext in ('.iso', '.bin', '.md', '.rvz', '.wia'):
                        with open(path, 'rb') as stream:
                            row['Header'] = stream.read(320).hex()
                    elif ext in ('.m3u', '.cue', '.gdi') and os.path.getsize(path) <= 131072:
                        with open(path, encoding='utf-8-sig', errors='replace') as stream:
                            row['Manifest'] = stream.read(131072)
                except (OSError, ValueError, zipfile.BadZipFile):
                    pass
                yield row


if __name__ == '__main__':
    roots = sys.argv[3:] + glob.glob('/run/media/deck/*/Emulation/roms') + glob.glob('/run/media/*/Emulation/roms')
    for row in scan(roots, set(sys.argv[1].split(',')), set(sys.argv[2].split(','))):
        print(json.dumps(row))
    print('SESAME-END')
