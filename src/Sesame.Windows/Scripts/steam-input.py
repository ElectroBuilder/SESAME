"""Patch only UserLocalConfigStore/apps/<shortcut>/UseSteamControllerConfig."""
import json
import os
from pathlib import Path
import re
import sys
import tempfile


def parse(text):
    # Keep offsets into the original VDF. In particular, braces inside quoted
    # Steam cloud JSON are strings, not section delimiters.
    lexer = re.compile(r'\s+|//[^\n]*|"(?:\\.|[^"\\])*"|[{}]|[^\s{}"]+')
    tokens = iter(t for t in lexer.finditer(text) if not t[0].isspace() and not t[0].startswith('//'))

    def block(opening=None):
        items = []
        for key in tokens:
            if key[0] == '}' and opening:
                return opening.end(), items
            value = next(tokens, None)
            if key[0] in ('{', '}') or value is None or value[0] == '}':
                raise ValueError('Malformed localconfig.vdf')
            items.append((key[0].strip('"').lower(), block(value) if value[0] == '{' else value))
        if opening:
            raise ValueError('Unclosed VDF section')
        return 0, items

    return block()


def child(parent, name):
    matches = [v for k, v in parent[1] if k == name]
    if len(matches) > 1:
        raise ValueError('Ambiguous Steam configuration')
    return matches[0] if matches else None


def patch(text, modes):
    root = child(parse(text), 'userlocalconfigstore')
    if not isinstance(root, tuple):
        raise ValueError('Missing UserLocalConfigStore')
    apps = child(root, 'apps')
    if apps is not None and not isinstance(apps, tuple):
        raise ValueError('Unexpected apps section')
    edits, additions = [], []
    for key, mode in modes.items():
        if mode not in ('0', '2') or not re.fullmatch(r'-?\d+', key):
            raise ValueError('Invalid controller setting')
        entry = child(apps, key) if apps else None
        if entry is None and apps and key.startswith('-'):
            entry = child(apps, str(int(key) & 0xffffffff))
        flag = '"UseSteamControllerConfig"\t\t"' + mode + '"'
        if entry is None:
            additions.append('\n\t\t"' + key + '"\n\t\t{\n\t\t\t' + flag + '\n\t\t}')
        elif isinstance(entry, tuple):
            value = child(entry, 'usesteamcontrollerconfig')
            if value is None:
                edits.append((entry[0], entry[0], '\n\t\t\t' + flag + '\n'))
            elif isinstance(value, tuple):
                raise ValueError('Unexpected controller setting')
            elif value[0].strip('"') != mode:
                edits.append((value.start(), value.end(), '"' + mode + '"'))
        else:
            raise ValueError('Unexpected shortcut section')
    if additions:
        add = ''.join(additions) + '\n'
        if not apps:
            add = '\n\t"apps"\n\t{' + add + '\t}\n'
        pos = (apps or root)[0]
        edits.append((pos, pos, add))
    for start, end, value in sorted(edits, reverse=True):
        text = text[:start] + value + text[end:]
    return text


def replace(path, data):
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as f:
        f.write(data)
    os.replace(f.name, path)


def apply(path, modes):
    old = path.read_bytes()
    text = old.decode('utf-8-sig')
    updated = patch(text, modes)
    if updated != text:
        if patch(updated, modes) != updated or path.is_symlink() or path.read_bytes() != old:
            raise ValueError('Steam configuration changed during sync')
        replace(path.with_name(path.name + '.sesame-input.bak'), old)
        replace(path, (old[:3] if old.startswith(b'\xef\xbb\xbf') else b'') + updated.encode('utf-8'))


if __name__ == '__main__':
    try:
        apply(Path(sys.argv[1]), json.loads(sys.argv[2]))
        print('SESAME-INPUT-OK')
    except Exception as error:
        print(str(error))
        sys.exit(1)
