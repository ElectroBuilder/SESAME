"""Synthetic disc headers, controller capabilities and launch contracts. No game data."""
import base64
import gzip
import hashlib
import json
import os
from pathlib import Path
import shutil
import struct
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile
import zlib

from test_recomp import ROOT, ELF, LAUNCHER, recomp, pads

PROFILES = json.loads((ROOT / 'Data/native-ports.json').read_text(encoding='utf-8'))


def make_disc(system):
    image = bytearray(0x20000)
    image[0x10000:0x10014] = b'MICROSOFT*XBOX*MEDIA'
    struct.pack_into('<II', image, 0x10014, 35, 2048)
    name = b'default.xbe' if system == 'xbox' else b'default.xex'
    struct.pack_into('<HHIIBB11s', image, 35 * 2048, 0, 0, 40, 4096, 0, len(name), name)
    exe = 40 * 2048
    if system == 'xbox':
        struct.pack_into('4s', image, exe, b'XBEH')
        struct.pack_into('<I', image, exe + 0x104, 0x10000)
        struct.pack_into('<I', image, exe + 0x118, 0x10200)
        struct.pack_into('<I', image, exe + 0x208, 0x4D570029)
    else:
        struct.pack_into('4s', image, exe, b'XEX2')
        struct.pack_into('>III', image, exe + 20, 1, 0x40006, 0x200)
        struct.pack_into('>I', image, exe + 0x20c, 0x454108E6)
    return image


class NativeTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)

    def test_xbox_title_from_executable_not_name(self):
        for system, key in [('xbox', 'openshao'), ('x360', 'skate3')]:
            path = self.root / 'arbitrary.iso'
            catalog = {key: PROFILES[key]}
            data = make_disc(system)
            path.write_bytes(data)
            self.assertEqual(key, recomp.scan(path, catalog))
            data[40 * 2048 + 0x208:40 * 2048 + 0x210] = bytes(8)
            path.write_bytes(data)
            self.assertEqual('', recomp.scan(path, catalog))
            path.write_bytes(data[:55])
            self.assertEqual('', recomp.scan(path, catalog))

    def test_xbox_disc_partition_offsets(self):
        image = make_disc('x360')
        for base in (0x18300000, 0xfd90000, 0x2080000, 0x89d80000):
            # Present a zero-filled prefix without allocating a multi-gigabyte image.
            def read_disc(stream, offset, size):
                if offset < base:
                    return bytes(size)
                return image[offset - base:offset - base + size]

            with self.subTest(base=base), patch.object(recomp, 'read_at', read_disc):
                self.assertEqual('454108E6', recomp.xbox_id(None, base + len(image), 'x360'))

    def test_gamecube_id_region_and_container(self):
        header = bytearray(512)
        header[:6] = b'GLMP01'
        header[28:32] = b'\xc2\x33\x9f\x3d'
        for ext, prefix in [('iso', b''), ('rvz', b'RVZ\x01' + bytes(0x54))]:
            path = self.root / ('sample.' + ext)
            path.write_bytes(prefix + header)
            catalog = {'luigi': PROFILES['luigi']}
            self.assertEqual(('luigi', 'GLMP01'), recomp.identify(path, catalog))
            path.write_bytes(prefix + header[:7] + b'\x02' + header[8:])
            self.assertEqual('', recomp.scan(path, catalog))

    def test_three_ds_plain_header(self):
        path = self.root / 'sample.cci'
        data = bytearray(1024)
        data[256:260] = b'NCSD'
        data[0x120] = 1
        data[768:772] = b'NCCH'
        struct.pack_into('<Q', data, 512 + 0x118, 0x0004000000030100)
        catalog = {'uprising': PROFILES['uprising']}
        path.write_bytes(data)
        self.assertEqual('', recomp.scan(path, catalog))
        data[512 + 0x18f] = 4
        path.write_bytes(data)
        self.assertEqual('uprising', recomp.scan(path, catalog))

    def test_ds_checks_exact_dump(self):
        path = self.root / 'sample.nds'
        data = bytes(12) + b'BEEF' + bytes(600)
        path.write_bytes(data)
        profile = dict(PROFILES['ie2firestorm'], dumps=[dict(size=len(data), crc32='%08x' % zlib.crc32(data))])
        self.assertEqual('ie2firestorm', recomp.scan(path, {'ie2firestorm': profile}))
        path.write_bytes(data[:-1] + b'X')
        self.assertEqual('!ie2firestorm', recomp.scan(path, {'ie2firestorm': profile}))

    def test_install_launch_and_repair_zip(self):
        path = self.root / "sample '$(x)'.iso"
        path.write_bytes(make_disc('x360'))
        z = self.root / 'sample.zip'
        profile = PROFILES['skate3'].copy()
        with zipfile.ZipFile(z, 'w') as archive:
            for name in profile['files']:
                archive.writestr(name, ELF)
            archive.writestr('../outside', b'bad')
        profile['sha256'] = recomp.file_digest(z)
        sample = self.root / 'sample'
        sample.mkdir()
        recomp.unpack(z, sample, profile)
        profile['payload'] = recomp.payload_digest(sample, profile)
        self.assertFalse((self.root / 'outside').exists())
        with patch.object(recomp, 'download', lambda game, dest: shutil.copyfile(z, dest)):
            recomp.install(self.root, 'skate3', profile, path, LAUNCHER)
        app = self.root / 'skate3' / profile['sha256'][:16]
        launcher = app / 'sesame-recomp'
        marker = hashlib.sha256(path.as_posix().encode()).hexdigest().upper()
        self.assertFalse(str(path) in launcher.read_text(encoding='utf-8'))
        with patch.object(sys, 'argv', [str(launcher), '--rom-id=' + marker]), patch.dict(os.environ, {}), \
             patch.object(os, 'chdir'), patch.object(os, 'execv') as run, patch('ctypes.CDLL', side_effect=OSError), \
             patch.object(Path, 'home', return_value=self.root):
            exec(compile(launcher.read_bytes(), str(launcher), 'exec'), {'__file__': str(launcher), '__name__': '__main__'})
            exe = str(app / 'skate3')
            run.assert_called_once_with(exe, [exe])
            self.assertEqual(str(path), os.environ['SKATE3_INSTALL_ISO'])
        self.assertTrue((app / 'skate3.toml').exists())
        (app / 'librexruntime.so').write_bytes(b'changed')
        with self.assertRaisesRegex(ValueError, 'Changed program'):
            recomp.install(self.root, 'skate3', profile, path, LAUNCHER)

    def test_revised_gc_profile_keeps_the_existing_install_and_saves(self):
        path = self.root / 'game.iso'
        header = bytearray(512)
        header[:6] = b'GLMP01'
        header[28:32] = b'\xc2\x33\x9f\x3d'
        path.write_bytes(header)
        package = self.root / 'release.zip'
        profile = dict(PROFILES['luigi'], asset=package.name)
        with zipfile.ZipFile(package, 'w') as archive:
            for name in profile['files']:
                archive.writestr(name, ELF)
        profile['sha256'] = recomp.file_digest(package)
        old = dict(profile, files={k: v for k, v in profile['files'].items() if v != 'pipelines.bin'})
        del old['revision']
        home = self.root / 'luigi'
        first = home / profile['sha256'][:16]
        second = home / (first.name + '-r2')
        with patch.object(recomp, 'download', lambda game, dest: shutil.copyfile(package, dest)):
            for game in [old, profile]:
                with tempfile.TemporaryDirectory() as tmp:
                    recomp.unpack(package, Path(tmp), game)
                    game['payload'] = recomp.payload_digest(Path(tmp), game)
                recomp.install(self.root, 'luigi', game, path, LAUNCHER)
                if game is old:
                    save = home / 'data/save.bin'
                    save.write_bytes(b'progress')
                    previous = (first / 'sesame-recomp').read_bytes()
        with patch.object(recomp, 'download') as download:
            recomp.install(self.root, 'luigi', profile, path, LAUNCHER)
            download.assert_not_called()
        self.assertEqual(previous, (first / 'sesame-recomp').read_bytes())
        self.assertFalse((first / 'pipelines.bin').exists())
        self.assertEqual(ELF, (second / 'pipelines.bin').read_bytes())
        self.assertEqual(b'progress', save.read_bytes())

    def test_per_port_arguments_and_one_time_build(self):
        directory = self.root / 'version'
        config = self.root / 'data'
        config.mkdir()
        source = self.root / 'file with spaces'
        source.write_bytes(b'')
        marker = 'D' * 64
        (config / (marker + '.json')).write_text(json.dumps([str(source), 'GLMJ01']))
        def args(key):
            return pads.launch_args(directory, 'exe', key, PROFILES[key]['system'], {})
        with patch.object(sys, 'argv', ['launcher', '--rom-id=' + marker]), patch('subprocess.run') as prepare:
            self.assertIn('--jpn-disc', args('luigi'))
            self.assertEqual([str(source)], args('uprising'))
            self.assertIn('--disc', args('openshao'))
            self.assertIn('--game=ie1', args('ie1'))
            self.assertIn('--ie1=' + str(source), prepare.call_args.args[0])
            (config / 'game').mkdir()
            (config / 'game/prepared.txt').touch()
            args('ie1')
            prepare.assert_called_once()
            source.unlink()
            with self.assertRaises(ValueError):
                args('ie1')
        with patch.object(sys, 'argv', ['launcher', '--rom-id=../../etc']):
            with self.assertRaises(ValueError):
                args('luigi')

    def test_gc_slots_follow_live_identical_pads_and_keep_manual_edits(self):
        steam = 'Steam Virtual Gamepad'
        slots = pads.gc_slots([steam, 'Steam Deck Controller', steam, 'Nintendo Pro'])
        self.assertEqual(['SDL/0/' + steam, 'SDL/1/' + steam, 'SDL/0/Nintendo Pro'], slots)
        ini = self.root / 'Dolphin.ini'
        gc = self.root / 'GCPadNew.ini'
        ini.write_text('[Core]\nSIDevice0 = 6\nSIDevice1 = 0\n[Other]\nOption = 1\n')
        gc.write_text('[GCPad1]\nDevice = SDL/0/' + steam + '\nButtons/A = SOUTH\n[GCPad4]\nDevice = My adapter\n')
        pads.bind_extra_gc(self.root, slots)
        self.assertIn('SIDevice1 = 6', ini.read_text())
        self.assertIn('SIDevice2 = 6', ini.read_text())
        self.assertIn('Device = SDL/1/' + steam, gc.read_text())
        self.assertIn('[GCPad4]\nDevice = My adapter', gc.read_text())
        gc.write_text(gc.read_text().replace('SDL/0/Nintendo Pro', 'SDL/0/Custom'))
        pads.bind_extra_gc(self.root, slots[:1])
        self.assertIn('SIDevice1 = 0', ini.read_text())
        self.assertIn('SIDevice2 = 6', ini.read_text())
        self.assertIn('Device = SDL/0/Custom', gc.read_text())
        pads.bind_extra_gc(self.root, slots[:2])
        self.assertIn('SIDevice1 = 6', ini.read_text())
        self.assertIn('[Other]\nOption = 1', ini.read_text())

    def test_gc_slots_limit_and_device_names(self):
        virtual = 'Steam Virtual Gamepad'
        names = ['Steam Deck Controller', 'Bad[Pad]', 'Invalid\nDevice', 'Pad', virtual, 'Pad', 'Pad', 'Pad']
        self.assertEqual(['SDL/0/' + virtual, 'SDL/0/Pad', 'SDL/1/Pad', 'SDL/2/Pad'], pads.gc_slots(names))
        self.assertEqual(['SDL/0/Pad', 'SDL/0/Steam Deck Controller'], pads.gc_slots([names[0], 'Pad']))

    def test_gc_fill_preserves_next_section_when_first_pad_has_no_final_newline(self):
        ini = self.root / 'Dolphin.ini'
        gc = self.root / 'GCPadNew.ini'
        ini.write_text('[Core]\nSIDevice0 = 6\n[Other]\nOption = 1\n')
        gc.write_text('[GCPad2]\n[GCPad3]\nDevice = My adapter\n[GCPad1]\nDevice = SDL/0/Pad A\nButtons/A = SOUTH')
        pads.bind_extra_gc(self.root, pads.gc_slots(['Pad A', 'Pad B']))
        self.assertIn('[GCPad2]\nDevice = SDL/0/Pad B\nButtons/A = SOUTH\n[GCPad3]\nDevice = My adapter\n', gc.read_text())

    def test_gc_manually_disabled_pad_is_not_moved_to_another_port(self):
        ini = self.root / 'Dolphin.ini'
        gc = self.root / 'GCPadNew.ini'
        ini.write_text('[Core]\nSIDevice0 = 6\n')
        gc.write_text('[GCPad1]\nDevice = SDL/0/Pad A\nButtons/A = SOUTH\n')
        slots = pads.gc_slots(['Pad A', 'Pad B'])
        pads.bind_extra_gc(self.root, slots)
        self.assertIn('SIDevice1 = 6', ini.read_text())
        ini.write_text(ini.read_text().replace('SIDevice1 = 6', 'SIDevice1 = 0'))
        original = (ini.read_bytes(), gc.read_bytes())
        for _ in range(2):
            pads.bind_extra_gc(self.root, slots)
            self.assertEqual(original, (ini.read_bytes(), gc.read_bytes()))

    def test_mapping_overrides_and_live_capabilities(self):
        good = dict(name='Steam Virtual Gamepad', left=True, right=True, buttons=True, triggers=True)
        duplicate = dict(good, name='Steam Deck Controller')
        missing = dict(good, name='Generic', right=False)
        text = pads.assess([good, duplicate, missing], 'uprising', 1)
        self.assertIn('right stick', text)
        self.assertNotIn('Steam Deck Controller', text)
        self.assertIn('1 mapped', text)
        self.assertIn('2 mapped', pads.assess([good, good], 'openshao', 2))
        self.assertIn('Extra pads', pads.assess([good, good], 'skate3', 1))
        self.assertIn('No mapped', pads.assess([], 'luigi', 1))
        self.assertIn('unavailable', pads.assess(None, 'luigi', 1))
        with patch.object(Path, 'home', return_value=self.root), \
             patch.object(pads, 'MAPPINGS', base64.b64encode(gzip.compress(b'db')).decode()):
            env = {}
            pads.default_hints(env)
            self.assertEqual(b'db', Path(env['SDL_GAMECONTROLLERCONFIG_FILE']).read_bytes())
            env = {'SDL_GAMECONTROLLERCONFIG_FILE': '/mine'}
            pads.default_hints(env)
            self.assertEqual('/mine', env['SDL_GAMECONTROLLERCONFIG_FILE'])
