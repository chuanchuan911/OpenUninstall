"""Offline fixtures only. No build, installed software, real ZIP or package required."""

from contextlib import redirect_stdout
import importlib.util
import io
import json
import os
from pathlib import Path
import stat
import struct
import tempfile
from types import SimpleNamespace
import unittest
import warnings
import zipfile
import zlib


SPEC = importlib.util.spec_from_file_location(
    "verify_portable", Path(__file__).resolve().parents[1] / "verify-portable.py")
verify = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(verify)


def fixture_resources():
    ico = (verify.ROOT / "assets/icon.ico").read_bytes()
    group = bytearray(ico[:6])
    icons = {}
    for i in range(struct.unpack_from("<H", ico, 4)[0]):
        pos = 6 + i * 16
        length, offset = struct.unpack_from("<II", ico, pos + 8)
        key = 21 - i  # force a real group-to-resource lookup
        icons[key] = ico[offset:offset + length]
        group.extend(ico[pos:pos + 12] + struct.pack("<H", key))
    version = bytearray(92)
    struct.pack_into("<HHH", version, 0, len(version), 52, 0)
    version[6:38] = "VS_VERSION_INFO\0".encode("utf-16le")
    struct.pack_into("<6I", version, 40, 0xFEEF04BD, 0x10000, 131072, 65536, 131072, 65536)
    return {3: icons, 14: {32512: bytes(group)}, 16: {1: bytes(version)}}


def fixture_pe(app="test", tree=None):
    """Small non-executable byte buffers with an AMD64 header and a resource directory."""
    table = bytearray()

    def emit(node):
        here = len(table)
        if isinstance(node, bytes):
            table.extend(struct.pack("<IIII", 4096 + here + 16, len(node), 0, 0))
            table.extend(node)
            return here
        table.extend(struct.pack("<12xHH", 0, len(node)) + bytes(8 * len(node)))
        for i, (key, value) in enumerate(sorted(node.items())):
            child = emit(value)
            struct.pack_into("<II", table, here + 16 + 8 * i, key, child)
        return here | 0x80000000

    if tree:
        emit({kind: {key: {0: data} for key, data in entries.items()}
              for kind, entries in tree.items()})
    header = bytearray(512)
    header[:2] = b"MZ"
    struct.pack_into("<I", header, 60, 64)
    struct.pack_into("<4sHH12xHHH", header, 64, b"PE\0\0", 0x8664, 1, 240, 0x22, 0x20B)
    struct.pack_into("<I", header, 88 + 108, 16)
    struct.pack_into("<II", header, 88 + 128, 4096, len(table))
    struct.pack_into("<8sIIII", header, 88 + 240, b".rsrc", len(table), 4096, len(table), 512)
    return bytes(header + table) + app.encode() + b".dll\0"


def fixture_files():
    files = {n: (verify.ROOT / src).read_bytes() for n, src in verify.DOCS.items()}
    for path in (verify.ROOT / "third_party/notices").glob("*.txt"):
        files["notices/" + path.name] = path.read_bytes()
    for ext in ("ico", "svg"):
        files["wwwroot/favicon." + ext] = (verify.ROOT / ("assets/icon." + ext)).read_bytes()
    files["wwwroot/index.html"] = (
        b'<link rel="icon" href="./favicon.ico"><link rel="icon" href="./favicon.svg">'
        b'<script src="./assets/index-test.js"></script>'
        b'<link rel="stylesheet" href="./assets/index-test.css">')
    files["wwwroot/assets/index-test.js"] = b"JS"
    files["wwwroot/assets/index-test.css"] = b"CSS"
    target = ".NETCoreApp,Version=v8.0"
    for app in verify.APPS:
        files[app + ".exe"] = fixture_pe(app, fixture_resources() if app in verify.APPS[:2] else None)
        frameworks = [{"name": "Microsoft.NETCore.App", "version": "8.0.0"}]
        if app != "StoreAppHelper":
            frameworks.append({"name": "Microsoft.WindowsDesktop.App", "version": "8.0.0"})
        config = {"runtimeOptions": {"tfm": "net8.0", "frameworks": frameworks}}
        files[app + ".runtimeconfig.json"] = json.dumps(config).encode()
        key = app + ("/2.0.1" if app in verify.APPS[:2] else "/6.3")
        group = {"runtime": {}, "resources": {}, "runtimeTargets": {}}
        for path in sorted(verify.expected_dlls(app)):
            files[path] = fixture_pe()
            if path.startswith("runtimes/"):
                rid, kind = path.split("/")[1:3]
                group["runtimeTargets"][path] = {"rid": rid, "assetType": "native" if kind == "native" else "runtime"}
            elif "/" in path:
                group["resources"][path] = {"locale": path.split("/")[0]}
            else:
                group["runtime"][path] = {}
        deps = {"runtimeTarget": {"name": target}, "targets": {target: {key: group}},
                "libraries": {key: {"type": "project"}}}
        files[app + ".deps.json"] = json.dumps(deps).encode()
    return files


class PackageTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.files = fixture_files()

    def check(self, files):
        report = {"errors": []}
        verify.check_package(files, report)
        return report

    def test_cli_success_repeatability_and_output_boundary(self):
        with tempfile.TemporaryDirectory() as temp:
            package = Path(temp) / "private-test-name"
            for key, data in self.files.items():
                path = package / key
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(data)
            out = Path(temp) / "audit.json"

            def run(dst, code):
                stdout = io.StringIO()
                with redirect_stdout(stdout):
                    self.assertEqual(verify.main(["--package", str(package), "--json", str(dst)]), code)
                self.assertNotIn(package.name, stdout.getvalue())
                return json.loads(stdout.getvalue())

            report = run(out, 0)
            self.assertEqual(report, run(out, 0))
            self.assertEqual(report, json.loads(out.read_bytes()))
            self.assertEqual(report["package"]["files"], 121)
            self.assertEqual(report["dlls"], 76)
            self.assertEqual([report["entries"][a]["dlls"] for a in verify.APPS], [72, 66, 3, 28, 28])
            self.assertEqual([f["size"] for f in report["icon"]["frames"]], [16, 24, 32, 48, 64, 128, 256])
            self.assertFalse(run(package / "bad.json", 1)["ok"])
            self.assertFalse((package / "bad.json").exists())
            self.assertEqual(verify.inventory(package), self.files)
            out.write_bytes(b"unrelated")
            self.assertFalse(run(out, 1)["ok"])
            self.assertEqual(out.read_bytes(), b"unrelated")
            (package / "private-test-name.log").write_bytes(b"private-test-name")
            self.assertFalse(run(Path(temp) / "failure.json", 1)["ok"])
            (package / "wwwroot/index.html").write_bytes(b"<![private-test-name]>")
            self.assertFalse(run(Path(temp) / "failure.json", 1)["ok"])

    def test_changed_or_missing_legal_documents(self):
        for key in [*verify.DOCS, "notices/MIT-terms.txt"]:
            with self.subTest(key=key):
                files = self.files.copy()
                del files[key]
                self.assertTrue(self.check(files)["errors"])
                files[key] = b"changed"
                self.assertTrue(self.check(files)["errors"])

    def test_missing_dependency_and_unexpected_output(self):
        for app in verify.APPS:
            for suffix in (".exe", ".dll", ".deps.json", ".runtimeconfig.json"):
                with self.subTest(app=app, suffix=suffix), self.assertRaises(verify.Invalid):
                    self.check({k: v for k, v in self.files.items() if k != app + suffix})
        for key in ("ar/KlocTools.resources.dll", "System.Management.dll",
                    "runtimes/win/lib/net8.0/System.Management.dll", "StoreAppHelper.dll"):
            with self.subTest(key=key), self.assertRaises(verify.Invalid):
                self.check({k: v for k, v in self.files.items() if k != key})
        for key in ("ObjectListView.dll", "profile/Preferences", "helper.log", "unknown.json",
                    "notices/extra.txt", "wwwroot/assets/index-unused.js", "backup/secret.pdb"):
            with self.subTest(key=key), self.assertRaises(verify.Invalid):
                self.check({**self.files, key: b"extra"})

    def test_corrupt_favicons_config_and_binary_identity(self):
        for key, value in (
            ("wwwroot/favicon.svg", b"mismatch"), ("wwwroot/favicon.ico", b"mismatch"),
            ("wwwroot/index.html", b"<html></html>"), ("oucli.exe", self.files["OpenUninstall.exe"]),
            ("SteamHelper.dll", b"not a PE"), ("OpenUninstall.exe", self.files["OpenUninstall.exe"][:512]),
            ("OpenUninstall.runtimeconfig.json", b'{"runtimeOptions":{},"runtimeOptions":{}}'),
            ("oucli.deps.json", self.files["oucli.deps.json"].replace(b"2.0.1", b"2.0.2")),
        ):
            with self.subTest(key=key), self.assertRaises(verify.Invalid):
                self.check({**self.files, key: value})

    def test_manifest_cannot_expand_approved_package(self):
        for extra in ("extra.dll", "../KlocTools.dll", "C:/outside.dll", "a:ads.dll"):
            deps = json.loads(self.files["SteamHelper.deps.json"])
            group = next(iter(deps["targets"].values()))["SteamHelper/6.3"]
            group["native"] = {extra: {}}
            with self.subTest(extra=extra), self.assertRaises(verify.Invalid):
                self.check({**self.files, "SteamHelper.deps.json": json.dumps(deps).encode(),
                            extra: fixture_pe()})

    def test_icon_and_version_tampering(self):
        for kind, key, index in ((3, 21, -1), (3, 15, -1), (14, 32512, 6),
                                 (14, 32512, 18), (16, 1, 56)):
            tree = fixture_resources()
            blob = bytearray(tree[kind][key])
            blob[index] ^= 1
            tree[kind][key] = bytes(blob)
            with self.subTest(kind=kind, key=key, index=index), self.assertRaises(verify.Invalid):
                self.check({**self.files, "OpenUninstall.exe": fixture_pe("OpenUninstall", tree)})

    def test_malformed_pe_resource_directory_and_unreferenced_icon(self):
        exe = bytearray(self.files["OpenUninstall.exe"])
        struct.pack_into("<I", exe, 512 + 20, 0x80000000)
        with self.assertRaises(verify.Invalid):
            verify.resources(exe)
        tree = fixture_resources()
        tree[3][99] = tree[3][21]
        with self.assertRaises(verify.Invalid):
            self.check({**self.files, "OpenUninstall.exe": fixture_pe("OpenUninstall", tree)})

    def test_link_and_reparse_point(self):
        for mode, attrs in ((stat.S_IFLNK, 0), (stat.S_IFDIR, stat.FILE_ATTRIBUTE_REPARSE_POINT)):
            path = SimpleNamespace(lstat=lambda: SimpleNamespace(st_mode=mode, st_file_attributes=attrs))
            with self.assertRaises(verify.Invalid):
                verify.plain(path)
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            (root / "item").write_bytes(b"data")
            os.link(root / "item", root / "alias")
            self.assertFalse(verify.verify(root)["ok"])
            with self.assertRaises(verify.Invalid):
                verify.inventory(root)

    @unittest.skipUnless(os.name == "nt", "NTFS named streams")
    def test_real_ads_in_temporary_directory(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            (root / "item").write_bytes(b"data")
            (root / "item:extra").write_bytes(b"hidden")
            with self.assertRaisesRegex(verify.Invalid, "alternate data stream"):
                verify.inventory(root)


class ZipTests(unittest.TestCase):
    files = {"OpenUninstall.exe": b"host", "wwwroot/index.html": b"page"}

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.archive = Path(temp.name) / "test.zip"

    def write(self, entries):
        with warnings.catch_warnings(), zipfile.ZipFile(self.archive, "w", zipfile.ZIP_DEFLATED) as z:
            warnings.simplefilter("ignore", UserWarning)
            for key, payload in entries:
                z.writestr(key, payload)

    def test_valid_layouts_with_and_without_directory_markers(self):
        for prefix in ("", "OpenUninstall/"):
            files = [(prefix + name, data) for name, data in self.files.items()]
            dirs = ([(prefix, b"")] if prefix else []) + [(prefix + "wwwroot/", b"")]
            for entries in (files, dirs + files):
                self.write(entries)
                report = verify.check_zip(self.archive, self.files)
                self.assertEqual(report["files"], 2)
                self.assertEqual(report["layout"], prefix or "flat")
                with self.assertRaises(verify.Invalid):
                    verify.write_report(self.archive, self.archive.parent / "p", self.archive, "{}")

    def test_full_inventory_and_duplicate_rejection(self):
        files = list(self.files.items())
        for entries in (files[:1], files + [files[0]], files + [("OPENUNINSTALL.EXE", b"host")],
                        files + [("other/", b"")], files + [("wwwroot/", b"payload")],
                        files + [("wwwroot/", b"")] * 2, files + [("secret.txt", b"secret")],
                        [files[0], ("wwwroot/index.html", b"fake")],
                        [files[0], ("OpenUninstall/wwwroot/index.html", b"page")],
                        [("Other/" + key, data) for key, data in files]):
            self.write(entries)
            with self.subTest(names=[key for key, _ in entries]), self.assertRaises(verify.Invalid):
                verify.check_zip(self.archive, self.files)

    def test_unsafe_names_even_for_directory_markers(self):
        for name in ("../escape", "/absolute", "C:/drive", "a/../b", "a//b", "./name",
                     "file:stream", "CON.txt", "nul", "A.", "B ", "COM1", "a\\b",
                     "\\\\host\\share", "name\x00other", "a\x01b"):
            with self.subTest(name=name):
                with self.assertRaises(verify.Invalid):
                    verify.check_name(name)
                info = zipfile.ZipInfo("bad")
                info.filename = name + "/"
                self.write(list(self.files.items()) + [(info, b"")])
                with self.assertRaises(verify.Invalid):
                    verify.check_zip(self.archive, self.files)

    def test_symlink_reparse_special_and_alternate_zip_paths(self):
        for attr, extra in ((stat.S_IFLNK << 16, b""), (stat.S_IFIFO << 16, b""),
                            (0x400, b""), (0x10, b""), (32, b"\x75\x70\x00\x00")):
            info = zipfile.ZipInfo("OpenUninstall.exe")
            info.create_system = 3
            info.external_attr = attr
            info.extra = extra
            self.write([(info, b"host"), ("wwwroot/index.html", b"page")])
            with self.subTest(attr=attr), self.assertRaises((verify.Invalid, zipfile.BadZipFile)):
                verify.check_zip(self.archive, self.files)

    def test_local_name_differs_from_central_directory(self):
        self.write(list(self.files.items()))
        data = self.archive.read_bytes()
        self.archive.write_bytes(data.replace(b"OpenUninstall.exe", b"../hiddenfile.exe", 1))
        with self.assertRaises((verify.Invalid, zipfile.BadZipFile)):
            verify.check_zip(self.archive, self.files)

    def test_declared_size_cannot_hide_an_extra_payload(self):
        for method in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED):
            with zipfile.ZipFile(self.archive, "w", compression=method) as z:
                z.writestr("item", b"good+unexpected")
            data = bytearray(self.archive.read_bytes())
            central = data.index(b"PK\x01\x02")
            for offset in (14, central + 16):
                struct.pack_into("<I", data, offset, zlib.crc32(b"good"))
                struct.pack_into("<I", data, offset + 8, 4)
            self.archive.write_bytes(data)
            with self.subTest(method=method), self.assertRaises(verify.Invalid):
                verify.check_zip(self.archive, {"item": b"good"})


if __name__ == "__main__":
    unittest.main()
