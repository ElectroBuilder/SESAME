"""Offline release fixtures. No downloaded games, GUI or Linux process required."""
import hashlib
import io
import json
from pathlib import Path
import shutil
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch
import zipfile

from test_recomp import ROOT, LAUNCHER, pads

SCRIPTS = ROOT / 'Scripts'
INSTALLER = (SCRIPTS / 'recomp.py').read_text('utf8').replace(
    '# SESAME_PORT_INSTALLER', (SCRIPTS / 'port-install.py').read_text('utf8'))
ELF = b'\x7fELF\x02\x01\x01\x00' + bytes(8) + b'\x03\0\x3e\0'
APP = ELF[:8] + b'AI\x02' + ELF[11:]


class GeneratedTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.home = self.root / 'ports'
        self.rom = self.root / "Game '$();.iso"
        self.rom.write_bytes(b'test data')
        self.package = self.root / 'release.zip'
        self.game = dict(repo='example/Game', tag='v1.0', asset='Game-linux.zip', generated=True)
        self.m = {'__name__': 'test'}
        exec(INSTALLER, self.m)
        self.m['download'] = lambda g, dest: shutil.copyfile(self.package, dest)
        self.m['manifest'] = lambda *_: {}

    def archive(self, files):
        with zipfile.ZipFile(self.package, 'w') as z:
            for name, data in files.items():
                z.writestr(name, data)

    def install(self, rom=None, sha=None):
        self.game['sha256'] = sha or self.m['file_digest'](self.package)
        self.m['install'](self.home, 'port01', self.game, rom or self.rom, LAUNCHER)
        return self.home / 'port01' / self.game['sha256'][:16]

    def test_appimage_standalone_offline_reuse_and_tamper(self):
        self.package.write_bytes(APP)
        self.game['asset'] = 'Game.AppImage'
        origin = Path('sesame:/port/port01')
        first = self.install(origin)
        compile((first / 'sesame-recomp').read_text('utf8'), '<launcher>', 'exec')
        self.m['download'] = lambda *_: self.fail('unexpected download')
        self.assertEqual(self.install(origin), first)
        (first / 'Game.AppImage').write_bytes(b'changed')
        with self.assertRaisesRegex(ValueError, 'Changed program'):
            self.install(origin)

    def test_checksum_error_and_new_version_do_not_overwrite_old_files(self):
        self.archive({'demo': ELF})
        first = self.install()
        save = first / 'save'
        save.write_bytes(b'saved')
        self.game['tag'] = 'v2.0'
        self.archive({'demo': ELF + b'new'})
        with self.assertRaisesRegex(ValueError, 'checksum mismatch'):
            self.install(sha='0' * 64)
        self.assertFalse((first.parent / ('0' * 16)).exists())
        second = self.install()
        self.assertNotEqual(first, second)
        self.assertEqual((second / 'demo').read_bytes(), ELF + b'new')
        self.assertEqual(save.read_bytes(), b'saved')
        self.assertEqual((first / 'demo').read_bytes(), ELF)

    def test_ambiguous_malicious_and_non_linux_archives(self):
        for files in ({'A': ELF, 'B': ELF}, {'../escape': ELF}, {'/absolute': ELF},
                      {'foo.exe': b'MZ'}, {'helper': ELF}, {'a': ELF[:18] + b'\xb7\0'},
                      {'lib.so.1': ELF}, {'sesame-recomp': ELF}, {'Game.AppImage': ELF}):
            with self.subTest(files=list(files)):
                self.archive(files)
                with self.assertRaises(ValueError):
                    self.install()
        self.assertFalse((self.home / 'port01/escape').exists())

    def test_x86_allowed_only_on_known_projects(self):
        self.archive({'REDRIVER2': ELF[:4] + b'\x01' + ELF[5:18] + b'\x03\0'})
        with self.assertRaises(ValueError):
            self.install()
        self.game['repo'] = 'OpenDriver2/REDRIVER2'
        self.assertTrue((self.install() / 'REDRIVER2').exists())

    def test_nested_tar_and_links(self):
        buf = io.BytesIO()
        with tarfile.open(fileobj=buf, mode='w:gz') as t:
            for path in ('demo/Game', 'demo/lib/helper'):
                info = tarfile.TarInfo(path)
                info.size = len(ELF)
                t.addfile(info, io.BytesIO(ELF))
            info = tarfile.TarInfo('demo/lib/alias')
            info.type, info.linkname = tarfile.SYMTYPE, 'helper'
            t.addfile(info)
        self.archive({'Linux.tar.gz': buf.getvalue()})
        target = self.install()
        self.assertEqual((target / 'demo/lib/alias').read_bytes(), ELF)
        self.assertFalse((target / 'demo/lib/alias').is_symlink())
        self.assertEqual(json.loads((target / '.sesame-release.json').read_bytes())['binary'], 'demo/Game')

    def test_tar_escape(self):
        self.game['asset'] = 'game-linux.tar.gz'
        with tarfile.open(self.package, 'w:gz') as t:
            info = tarfile.TarInfo('symlink')
            info.type, info.linkname = tarfile.SYMTYPE, '../other'
            t.addfile(info)
        with self.assertRaises(ValueError):
            self.install()

    def test_prepares_only_once_and_passes_path_verbatim(self):
        spec = dict(prepare=dict(program='Game', args=['--prepare', '--game={input:game}']),
                    start=dict(program='Game', args=['--play']))
        self.m['manifest'] = lambda *_: spec
        self.archive({'Game': ELF, 'updater': ELF})
        target = self.install()
        mode = json.loads((target / '.sesame-release.json').read_bytes())['mode']
        self.assertEqual(mode, 'prepare')
        marker = hashlib.sha256(self.rom.as_posix().encode()).hexdigest().upper()
        with patch.object(pads, 'IMPORT_MODE', mode, create=True), patch.object(sys, 'argv', ['run', '--rom-id=' + marker]), \
                patch('subprocess.run') as run:
            for _ in range(2):
                self.assertEqual(pads.generated_launch(target, 'Game', {}), ['Game', '--play'])
            run.assert_called_once_with(['Game', '--prepare', '--game=' + str(self.rom)], env={}, check=True)
            self.rom.unlink()
            with self.assertRaises(ValueError):
                pads.generated_launch(target, 'Game', {})

    def test_source_build_requires_game_folder_and_reuses_compiled_binary(self):
        self.game['repo'] = 'elmasas/lcs-recomp'
        self.game['asset'] = 'lcs-recomp-f1371f6858ab077c6c3ad8214705c9b4f2efc10e.tar.gz'
        self.archive({'src/lcs/scripts/build_linux.sh': b'build', 'src/lcs/scripts/play_linux.sh': b'play'})
        app = self.install(Path('sesame:/port/port01'))
        exe = app / 'src/out/lcs-linux/lcs/LCSNative'
        script = str(app / 'src/lcs/scripts/build_linux.sh')
        with patch.object(pads, 'IMPORT_MODE', 'lcs', create=True), patch.object(Path, 'home', return_value=self.root), \
                patch('subprocess.run') as run:
            with self.assertRaisesRegex(ValueError, 'Prepared game folder'):
                pads.generated_launch(app, script, {})
            run.assert_not_called()
            local = self.root / 'Games/LCSNative/game'
            (local / 'PSP_GAME').mkdir(parents=True)
            (local / 'EBOOT.ELF').touch()
            self.assertEqual(pads.generated_launch(app, script, {})[-1], str(local))
            exe.parent.mkdir(parents=True)
            exe.touch()
            pads.generated_launch(app, script, {})
            run.assert_called_once_with(['/bin/bash', script], env={}, check=True)

    def test_original_rom_import_checks_hash_and_preserves_existing_file(self):
        rom = self.root / 'game.z64'
        data = b'\x80\x37\x12\x40' + bytes(60)
        rom.write_bytes(data)
        with self.assertRaisesRegex(ValueError, 'original US'):
            self.m['goldeneye_data'](rom, self.root)
        with patch.object(hashlib, 'sha1') as sha:
            sha.return_value.hexdigest.return_value = 'abe01e4aeb033b6c0836819f549c791b26cfde83'
            self.m['goldeneye_data'](rom, self.root)
            original = self.root / 'data/ge007.ntsc-final.z64'
            self.assertEqual(original.read_bytes(), data)
            original.write_bytes(b'other')
            with self.assertRaisesRegex(ValueError, 'Kept the original'):
                self.m['goldeneye_data'](rom, self.root)
            self.assertEqual(original.read_bytes(), b'other')

    def test_remote_instructions_have_no_execution_path(self):
        for spec in (dict(inputs=True), dict(start='command'), dict(start={'args': ['sh', '-c', '{game}']}),
                     dict(start=dict(env={'LD_PRELOAD': 'custom.so'}, args=['{game}'])),
                     dict(inputs=[1, 2], start=dict(args=['{game}']))):
            self.assertEqual(self.m['import_mode'](spec), 'setup')

    def test_local_profile_does_not_download(self):
        self.game['repo'] = 'josiahg2502-glitch/NewSuperPaperBros'
        self.m['download'] = lambda *_: self.fail('remote request')
        self.archive({'Game': ELF})
        with patch.object(Path, 'home', return_value=self.root):
            with self.assertRaisesRegex(ValueError, 'local release'):
                self.install()
            downloads = self.root / 'Downloads'
            downloads.mkdir()
            shutil.copyfile(self.package, downloads / self.game['asset'])
            self.assertTrue((self.install() / 'Game').is_file())
