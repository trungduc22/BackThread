"""Validate real ARM64 artifacts, package scope, determinism and corruption detection."""
import hashlib
import io
import json
import os
import pathlib
import plistlib
import shutil
import struct
import sys
import tarfile
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'scripts'))
from ios_build_support import debian, debian_rootless, macho, verify_adhoc, write_debian, write_ipa, write_tipa

BUILD = (ROOT / os.environ.get('BACKTHREAD_IOS_BUILD_DIR', 'artifacts/ios-build')).resolve()
if not BUILD.is_relative_to(ROOT / 'artifacts') or BUILD == ROOT / 'artifacts':
    raise ValueError('Select a build directory under this repository artifacts directory')
APP = BUILD / 'stage/BackThread.app'


def members(path):
    data = path.read_bytes()
    if data[:8] != b'!<arch>\n':
        raise ValueError('Not a Debian ar archive')
    result, offset = {}, 8
    while offset < len(data):
        header = data[offset:offset + 60]
        if len(header) != 60 or header[-2:] != b'`\n':
            raise ValueError('Invalid ar member header')
        size = int(header[48:58])
        name = header[:16].decode().strip().rstrip('/')
        if name in result or offset + 60 + size > len(data):
            raise ValueError('Duplicate or truncated ar member')
        result[name] = data[offset + 60:offset + 60 + size]
        offset += 60 + size + size % 2
    return result


class IosProfileAndPlistTests(unittest.TestCase):
    def _synthetic_macho(self, min_major, dyld_cmd):
        # 32-byte header + LC_BUILD_VERSION (24 bytes) + dyld link metadata command (16 bytes)
        lc_build = struct.pack('<6I', 0x32, 24, 2, min_major << 16, 15 << 16, 0)
        lc_dyld = struct.pack('<4I', dyld_cmd, 16, 0, 0)
        cmds = lc_build + lc_dyld
        header = struct.pack('<8I', 0xfeedfacf, 0x100000c, 0, 2, 2, len(cmds), 0, 0)
        return header + cmds

    def test_info_plist_ios12_and_ios15_keys(self):
        info = plistlib.loads((ROOT / 'src/iOS/Resources/Info.plist').read_bytes())
        self.assertRegex(info['CFBundleShortVersionString'], r'^0\.3\.\d+$')
        self.assertGreaterEqual(int(info['CFBundleVersion']), 7)
        self.assertEqual('12.0', info['MinimumOSVersion'])
        self.assertEqual('Dark', info['UIUserInterfaceStyle'])
        self.assertIn('_backthread._tcp', info['NSBonjourServices'])
        self.assertTrue(info['NSLocalNetworkUsageDescription'])
        self.assertTrue(info['NSCameraUsageDescription'])
        self.assertTrue(info['NSSpeechRecognitionUsageDescription'])
        self.assertIn('UILaunchScreen', info)
        self.assertIn('UILaunchImages', info)

    def test_macho_dual_profile_validation(self):
        with tempfile.TemporaryDirectory() as tmp:
            ios12_bin = pathlib.Path(tmp) / 'ios12'
            ios12_bin.write_bytes(self._synthetic_macho(12, 0x80000022))
            self.assertEqual('12.0.0', macho(ios12_bin, profile='ios12-universal')['minimumOS'])
            self.assertEqual('legacy dyld info', macho(ios12_bin, profile='ios15')['linkMetadataFormat'])

            ios15_bin = pathlib.Path(tmp) / 'ios15'
            ios15_bin.write_bytes(self._synthetic_macho(15, 0x80000034))
            with self.assertRaisesRegex(ValueError, 'legacy dyld'):
                macho(ios15_bin, profile='ios12-universal')
            parsed = macho(ios15_bin, profile='ios15')
            self.assertEqual('15.0.0', parsed['minimumOS'])
            self.assertEqual('chained fixups', parsed['linkMetadataFormat'])

            ios13_bin = pathlib.Path(tmp) / 'ios13'
            ios13_bin.write_bytes(self._synthetic_macho(13, 0x80000034))
            parsed13 = macho(ios13_bin, profile='ios13')
            self.assertEqual('13.0.0', parsed13['minimumOS'])
            self.assertEqual('chained fixups', parsed13['linkMetadataFormat'])

    def test_rootful_rootless_deb_and_deterministic_ipa_tipa(self):
        import zipfile
        with tempfile.TemporaryDirectory() as tmp:
            app = pathlib.Path(tmp) / 'BackThread.app'
            app.mkdir()
            (app / 'BackThread').write_bytes(b'\xcf\xfa\xed\xfe' + b'\x00' * 28)
            (app / 'Info.plist').write_bytes((ROOT / 'src/iOS/Resources/Info.plist').read_bytes())

            ipa1 = pathlib.Path(tmp) / 'a.ipa'
            ipa2 = pathlib.Path(tmp) / 'b.ipa'
            write_ipa(ipa1, app, epoch=1700000000)
            write_ipa(ipa2, app, epoch=1700000000)
            self.assertEqual(ipa1.read_bytes(), ipa2.read_bytes())
            with zipfile.ZipFile(ipa1, 'r') as zf:
                self.assertIn('Payload/BackThread.app/BackThread', zf.namelist())
                self.assertIn('Payload/BackThread.app/Info.plist', zf.namelist())

            tipa = pathlib.Path(tmp) / 'BackThread.tipa'
            write_tipa(tipa, app, epoch=1700000000)
            self.assertEqual(ipa1.read_bytes(), tipa.read_bytes())

            deb_rootful = pathlib.Path(tmp) / 'rootful.deb'
            debian(deb_rootful, (ROOT / 'src/iOS/control').read_bytes(), app, epoch=0)
            rf_archive = members(deb_rootful)
            with tarfile.open(fileobj=io.BytesIO(rf_archive['control.tar.gz'])) as tar:
                self.assertIn('Architecture: iphoneos-arm\n', tar.extractfile('./control').read().decode())
            with tarfile.open(fileobj=io.BytesIO(rf_archive['data.tar.gz'])) as tar:
                self.assertIn('./Applications/BackThread.app/BackThread', set(tar.getnames()))

            deb = pathlib.Path(tmp) / 'rootless.deb'
            debian_rootless(deb, (ROOT / 'src/iOS/control').read_bytes(), app, epoch=0)
            archive = members(deb)
            with tarfile.open(fileobj=io.BytesIO(archive['control.tar.gz'])) as tar:
                self.assertIn('Architecture: iphoneos-arm64', tar.extractfile('./control').read().decode())
            with tarfile.open(fileobj=io.BytesIO(archive['data.tar.gz'])) as tar:
                names = set(tar.getnames())
                self.assertIn('./var/jb/Applications/BackThread.app/BackThread', names)


@unittest.skipUnless(APP.is_dir(), 'Requires pre-built artifacts/ios-build bundle')
class NativeArtifactTests(unittest.TestCase):
    def test_arm64_ios12_and_public_linkage(self):
        for binary in (APP / 'BackThread', BUILD / 'BackThread.Agent'):
            image = macho(binary)
            self.assertEqual(('arm64', 2, '12.0.0', True),
                             (image['architecture'], image['platform'], image['minimumOS'], image['signed']))
            self.assertTrue(all('/PrivateFrameworks/' not in p for p in image['linkedLibraries']))

    def test_rejects_arm64e_and_wrong_deployment(self):
        data = bytearray((BUILD / 'BackThread.Agent').read_bytes())
        with tempfile.TemporaryDirectory(dir=ROOT / 'artifacts') as temporary:
            path = pathlib.Path(temporary) / 'invalid'
            struct.pack_into('<I', data, 8, 2)
            path.write_bytes(data)
            with self.assertRaises(ValueError):
                macho(path)
            struct.pack_into('<I', data, 8, 0)
            offset = 32
            for _ in range(struct.unpack_from('<I', data, 16)[0]):
                command, length = struct.unpack_from('<II', data, offset)
                if command == 0x32:
                    struct.pack_into('<I', data, offset + 12, 13 << 16)
                offset += length
            path.write_bytes(data)
            with self.assertRaises(ValueError):
                macho(path)

    def test_code_and_resources_signature_hashes(self):
        self.assertGreater(verify_adhoc(APP / 'BackThread', APP)['codePages'], 0)
        self.assertGreater(verify_adhoc(BUILD / 'BackThread.Agent')['codePages'], 0)

    def test_rejects_newer_required_dyld_load_commands(self):
        data=bytearray((BUILD/'BackThread.Agent').read_bytes())
        offset=32
        for _ in range(struct.unpack_from('<I',data,16)[0]):
            command,length=struct.unpack_from('<II',data,offset)
            if command==0x26:
                struct.pack_into('<I',data,offset,0x80000034)
                break
            offset+=length
        with tempfile.TemporaryDirectory(dir=ROOT/'artifacts') as temporary:
            path=pathlib.Path(temporary)/'newer-dyld';path.write_bytes(data)
            with self.assertRaisesRegex(ValueError,'legacy dyld'):macho(path)

    def test_rejects_corrupted_code(self):
        with tempfile.TemporaryDirectory(dir=ROOT / 'artifacts') as temporary:
            path = pathlib.Path(temporary) / 'corrupt'
            data = bytearray((BUILD / 'BackThread.Agent').read_bytes())
            data[8192] ^= 1
            path.write_bytes(data)
            with self.assertRaisesRegex(ValueError, 'page hash'):
                verify_adhoc(path)

    def test_rejects_corrupted_plist_and_launch_image(self):
        with tempfile.TemporaryDirectory(dir=ROOT / 'artifacts') as temporary:
            bundle = pathlib.Path(temporary) / 'BackThread.app'
            shutil.copytree(APP, bundle)
            for resource in ('Info.plist', 'LaunchLandscape@2x.png'):
                path = bundle / resource
                original = path.read_bytes()
                path.write_bytes(original + b'corrupt')
                with self.assertRaisesRegex(ValueError, 'hash mismatch'):
                    verify_adhoc(bundle / 'BackThread', bundle)
                path.write_bytes(original)

    def test_iphone6_bundle_resources(self):
        info = plistlib.loads((APP / 'Info.plist').read_bytes())
        self.assertEqual('12.0', info['MinimumOSVersion'])
        self.assertEqual(['arm64'], info['UIRequiredDeviceCapabilities'])
        self.assertEqual(['audio'], info['UIBackgroundModes'])
        png = (APP / 'LaunchLandscape@2x.png').read_bytes()
        self.assertEqual((1334, 750), struct.unpack_from('>II', png, 16))
        self.assertEqual(png, (ROOT / 'src/iOS/Resources/LaunchLandscape@2x.png').read_bytes())

    def test_debian_scope_permissions_and_embedded_executables(self):
        for name, prefix, binary, target in (
            ('app.backthread.companion', './Applications/BackThread.app/', APP / 'BackThread', 'BackThread'),
            ('app.backthread.agent', './var/mobile/BackThread/bin/', BUILD / 'BackThread.Agent', 'BackThread.Agent')):
            version=plistlib.loads((APP/'Info.plist').read_bytes())['CFBundleShortVersionString']
            archive = members(BUILD / f'{name}_{version}_iphoneos-arm.deb')
            self.assertEqual({'debian-binary', 'control.tar.gz', 'data.tar.gz'}, set(archive))
            self.assertEqual(b'2.0\n', archive['debian-binary'])
            with tarfile.open(fileobj=io.BytesIO(archive['data.tar.gz'])) as tar:
                entries = tar.getmembers()
                self.assertTrue(entries)
                directories={e.name.rstrip('/') for e in entries if e.isdir()}
                self.assertNotIn('./Applications',directories)
                self.assertNotIn('./var/mobile',directories)
                for entry in entries:
                    if entry.isdir():
                        own_root='./Applications/BackThread.app' if name.endswith('.companion') else './var/mobile/BackThread'
                        self.assertTrue(entry.name.rstrip('/')==own_root or entry.name.startswith(own_root+'/'))
                        self.assertEqual((0,0) if name.endswith('.companion') else (501,501),(entry.uid,entry.gid))
                        if entry.name.rstrip('/')=='./var/mobile/BackThread':self.assertEqual(0o700,entry.mode)
                        continue
                    self.assertTrue(entry.isfile())
                    self.assertTrue(entry.name.startswith(prefix))
                    self.assertNotIn('..', pathlib.PurePosixPath(entry.name).parts)
                    self.assertFalse(entry.name.endswith(('.key', '.pem')))
                    self.assertEqual(0o755 if entry.name == prefix + target else 0o644, entry.mode)
                    parent='./'+pathlib.PurePosixPath(entry.name).parent.as_posix()
                    self.assertIn(parent,directories,'dpkg requires an explicit app-owned parent directory')
                self.assertEqual(binary.read_bytes(), tar.extractfile(prefix + target).read())
            with tarfile.open(fileobj=io.BytesIO(archive['control.tar.gz'])) as tar:
                self.assertIn('Architecture: iphoneos-arm', tar.extractfile('./control').read().decode())
                self.assertEqual({'./control'} if name.endswith('.agent') else {'./control', './postinst', './prerm'}, set(tar.getnames()))
                if name.endswith('.companion'):
                    for script in ('./postinst', './prerm'):
                        self.assertIn('/Applications/BackThread.app', tar.extractfile(script).read().decode())

    def test_debian_determinism_and_manifest(self):
        with tempfile.TemporaryDirectory(dir=ROOT / 'artifacts') as temporary:
            one, two = (pathlib.Path(temporary) / p for p in ('a.deb', 'b.deb'))
            for path in (one, two):
                write_debian(path, [('./control', b'example', 0o644)], [('./own/data', b'value', 0o600)])
            self.assertEqual(one.read_bytes(), two.read_bytes())
        manifest = json.loads((BUILD / 'build-manifest.json').read_text())
        for name, expected in manifest['artifacts'].items():
            path = APP / name if name == 'BackThread' else BUILD / name
            self.assertEqual(expected['sha256'], hashlib.sha256(path.read_bytes()).hexdigest())
            self.assertEqual(expected['bytes'], path.stat().st_size)
        self.assertFalse(manifest['speakerVerified'])
        self.assertFalse(manifest['nativeRuntimeTested'])

    def test_ipa_archive_and_version(self):
        import zipfile
        info = plistlib.loads((APP / 'Info.plist').read_bytes())
        self.assertEqual('0.3.0', info['CFBundleShortVersionString'])
        self.assertGreaterEqual(int(info['CFBundleVersion']), 7)
        ipa = BUILD / 'BackThread.ipa'
        self.assertTrue(ipa.is_file())
        with zipfile.ZipFile(ipa, 'r') as zf:
            names = set(zf.namelist())
            self.assertIn('Payload/BackThread.app/BackThread', names)
            self.assertIn('Payload/BackThread.app/Info.plist', names)
            self.assertIn('Payload/BackThread.app/_CodeSignature/CodeResources', names)
            self.assertEqual(zf.read('Payload/BackThread.app/BackThread'), (APP / 'BackThread').read_bytes())
            self.assertEqual(zf.read('Payload/BackThread.app/Info.plist'), (APP / 'Info.plist').read_bytes())


if __name__ == '__main__':
    unittest.main(verbosity=2)

