#!/usr/bin/env python3
"""Offline, read-only verification of the OpenUninstall 2.0.1 Windows x64 package."""

import argparse
import hashlib
from html.parser import HTMLParser
from io import BytesIO
import json
import os
from pathlib import Path
import re
import stat
import struct
import sys
import zipfile
import zlib


ROOT = Path(__file__).resolve().parents[1]
VERSION = "2.0.1"
APPS = ("OpenUninstall", "oucli", "StoreAppHelper", "OculusHelper", "SteamHelper")
DOCS = {name: name for name in ("LICENSE", "NOTICE", "README.md", "SECURITY.md", "THIRD_PARTY.md")}
DOCS["BCU-LICENSE.txt"] = "third_party/bcu/Licence.txt"
MAX_BYTES = 128 * 1024 * 1024
SCHEMA = "OpenUninstall.portable.v1"


class Invalid(Exception):
    """Only emit fixed diagnostics and trusted project identifiers."""


def require(condition, message):
    if not condition:
        raise Invalid(message)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def summary(files):
    # Hash an unambiguous SHA256SUMS stream. Names are validated ASCII paths.
    manifest = hashlib.sha256()
    for name, data in sorted(files.items()):
        manifest.update(f"{sha(data)}  {name}\n".encode("ascii"))
    return {"files": len(files), "bytes": sum(map(len, files.values())),
            "content_sha256": manifest.hexdigest()}


def check_name(name):
    # This release has only portable ASCII names. Check raw input BEFORE Path
    # or zipfile can collapse empty segments, backslashes, dots or NUL bytes.
    for part in name.split("/"):
        require(re.fullmatch(r"[A-Za-z0-9_][A-Za-z0-9_.-]{0,254}", part)
                and not part.endswith(".")
                and not re.fullmatch(r"CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9]",
                                     part.split(".")[0], re.I), "unsafe relative path")


def plain(path):
    info = path.lstat()
    require(not stat.S_ISLNK(info.st_mode) and
            not getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT,
            "link or reparse point")
    return info


if os.name == "nt":
    import ctypes
    from ctypes import wintypes

    class StreamData(ctypes.Structure):
        _fields_ = [("size", ctypes.c_longlong), ("name", ctypes.c_wchar * 296)]

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.FindFirstStreamW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, ctypes.POINTER(StreamData), wintypes.DWORD]
    kernel.FindFirstStreamW.restype = wintypes.HANDLE
    kernel.FindNextStreamW.argtypes = [wintypes.HANDLE, ctypes.POINTER(StreamData)]
    kernel.FindClose.argtypes = [wintypes.HANDLE]


def check_streams(path):
    """NTFS named streams are invisible to iterdir(), including on directories."""
    if os.name != "nt":
        return
    entry = StreamData()
    handle = kernel.FindFirstStreamW(str(path), 0, ctypes.byref(entry), 0)
    if handle == wintypes.HANDLE(-1).value:
        require(ctypes.get_last_error() == 38, "cannot enumerate data streams")  # ERROR_HANDLE_EOF
        return
    try:
        require(entry.name == "::$DATA" and not kernel.FindNextStreamW(handle, ctypes.byref(entry)),
                "alternate data stream in package")
        require(ctypes.get_last_error() == 38, "cannot enumerate data streams")
    finally:
        kernel.FindClose(handle)


def inventory(root):
    files, seen = {}, set()
    remaining = MAX_BYTES

    def visit(path, depth):
        nonlocal remaining
        require(depth <= 8 and len(seen) <= 1024, "package inventory limit exceeded")
        info = plain(path)
        directory = stat.S_ISDIR(info.st_mode)
        require(directory or (depth and stat.S_ISREG(info.st_mode) and info.st_nlink == 1),
                "expected a directory with regular, unlinked files")
        check_streams(path)
        if directory:
            children = list(path.iterdir())
            require(children, "empty directory in package")
            for child in children:
                check_name(child.name)
                key = child.relative_to(root).as_posix().casefold()
                require(key not in seen, "case-insensitive duplicate in package")
                seen.add(key)
                visit(child, depth + 1)
        else:
            require(0 < info.st_size <= remaining, "empty file or oversized package")
            data = path.read_bytes()
            require(len(data) == info.st_size, "package changed while reading")
            remaining -= len(data)
            files[path.relative_to(root).as_posix()] = data

    visit(root, 0)
    return files


def unpack(fmt, data, offset):
    try:
        return struct.unpack_from("<" + fmt, data, offset)
    except struct.error:
        raise Invalid("truncated binary structure") from None


def block(data, start, size):
    require(0 <= start <= len(data) - size, "out-of-bounds binary data")
    return data[start:start + size]


def pe_header(data, x64=False):
    pe, = unpack("I", data, 60)
    require(data[:2] == b"MZ" and data[pe:pe + 4] == b"PE\0\0", "invalid PE signature")
    machine, count, opt_size, flags = unpack("HH12xHH", data, pe + 4)
    opt = pe + 24
    magic, = unpack("H", data, opt)
    require(0 < count <= 96 and flags & 2 and magic in (0x10B, 0x20B) and opt_size >= 96
            and opt + opt_size + 40 * count <= len(data), "invalid PE header")
    if x64:
        require(machine == 0x8664 and magic == 0x20B and not flags & 0x2000,
                "expected an AMD64 application")
    return opt, opt_size, count


def resources(data):
    """Map the PE32+ resource data directory via sections, never via byte search."""
    opt, opt_size, count = pe_header(data, x64=True)
    require(opt_size >= 136 and unpack("I", data, opt + 108)[0] >= 3,
            "missing PE resources")
    rva, size = unpack("II", data, opt + 128)
    sections = [unpack("IIII", data, opt + opt_size + 40 * i + 8) for i in range(count)]
    offsets = [raw + rva - addr for virtual, addr, length, raw in sections
               if addr <= rva and rva + size <= addr + min(virtual, length)]
    require(size > 0 and len(offsets) == 1, "invalid PE resource section")
    table = block(memoryview(data), offsets[0], size)
    result, visited = {}, set()

    def walk(offset, ids):
        require(offset not in visited and len(visited) < 256, "repeated or oversized PE resource tree")
        visited.add(offset)
        named, total = unpack("HH", table, offset + 12)
        require(named == 0 and 0 < total <= 256, "unexpected PE resource directory")
        keys = set()
        for i in range(total):
            key, pointer = unpack("II", table, offset + 16 + 8 * i)
            require(key <= 0xFFFF and key not in keys, "invalid PE resource ID")
            keys.add(key)
            path = ids + (key,)
            require(bool(pointer & 0x80000000) == (len(path) < 3), "invalid PE resource depth")
            if len(path) < 3:
                walk(pointer & 0x7FFFFFFF, path)
            else:
                start, length, _, _ = unpack("IIII", table, pointer)
                result[path] = block(table, start - rva, length)

    walk(0, ())
    return result


def product_version(items):
    # VS_VERSION_INFO has a 6-byte header, UTF-16 key and aligned VS_FIXEDFILEINFO.
    info = items[16, 1, 0]
    length, value_size, kind = unpack("HHH", info, 0)
    require(length == len(info) and length >= 92 and value_size == 52 and kind == 0
            and info[6:38] == "VS_VERSION_INFO\0".encode("utf-16le"), "invalid RT_VERSION")
    signature, _, file_hi, file_lo, product_hi, product_lo = unpack("6I", info, 40)
    version = (product_hi >> 16, product_hi & 65535, product_lo >> 16, product_lo & 65535)
    require(signature == 0xFEEF04BD and (file_hi, file_lo) == (product_hi, product_lo)
            and ".".join(map(str, version)) == VERSION + ".0", "PE version mismatch")
    return ".".join(map(str, version))


def icon_report(items, ico):
    groups = [key for key in items if key[0] == 14]
    require(len(groups) == 1 and groups[0][2] == 0, "expected one neutral RT_GROUP_ICON")
    group = items[groups[0]]
    reserved, kind, count = unpack("HHH", ico, 0)
    require((reserved, kind, count) == (0, 1, 7) and group[:6] == ico[:6]
            and len(group) == 6 + count * 14, "icon group header mismatch")
    frames, used = [], set()
    for i, side in enumerate((16, 24, 32, 48, 64, 128, 256)):
        src, dst = 6 + 16 * i, 6 + 14 * i
        width, height, _, _, _, _, size, offset = unpack("BBBBHHII", ico, src)
        resource_id, = unpack("H", group, dst + 12)
        key = (3, resource_id, 0)
        require((width or 256) == (height or 256) == side and size > 0
                and offset >= 6 + 16 * count and ico[src:src + 12] == group[dst:dst + 12],
                "icon frame metadata mismatch")
        frame = block(ico, offset, size)
        require(key not in used and items.get(key) == frame, "RT_ICON payload mismatch")
        used.add(key)
        frames.append({"size": side, "bytes": size, "sha256": sha(frame)})
    require(used == {key for key in items if key[0] == 3}, "unreferenced RT_ICON")
    return {"ico_sha256": sha(ico), "frames": frames}


def expected_dlls(app):
    """Independent baseline. Removing or adding both a file and its deps entry must fail."""
    paths = {app + ".dll", "Microsoft.Windows.SDK.NET.dll", "WinRT.Runtime.dll"}
    if app == "StoreAppHelper":
        return paths
    locales = "ar cs de el es fr hu it ja ko nl pl pt pt-BR ru sl sv tr uk vi zh-Hans zh-Hant"
    paths.update({"KlocTools.dll", "System.Management.dll",
                  "runtimes/win/lib/net8.0/System.Management.dll"})
    paths.update(f"{lang}/KlocTools.resources.dll" for lang in locales.split())
    if app in ("SteamHelper", "OculusHelper"):
        return paths
    paths.update({"OpenUninstall.Core.dll", "UninstallTools.dll", "Microsoft.Win32.TaskScheduler.dll",
                  "System.Diagnostics.EventLog.dll", "runtimes/win/lib/net8.0/System.Diagnostics.EventLog.dll"})
    paths.update(f"{lang}/UninstallTools.resources.dll" for lang in locales.split())
    paths.update(f"{lang}/Microsoft.Win32.TaskScheduler.resources.dll"
                 for lang in "de es fr it ja pl ru sv tr zh-CN zh-Hant".split())
    if app == "OpenUninstall":
        paths.update(f"Microsoft.Web.WebView2.{lib}.dll" for lib in ("Core", "WinForms", "Wpf"))
        paths.update(f"runtimes/win-{arch}/native/WebView2Loader.dll" for arch in ("x86", "x64", "arm64"))
    return paths


def unique_object(pairs):
    obj = dict(pairs)
    require(len(obj) == len(pairs), "duplicate JSON key")
    return obj


def dependencies(app, files):
    config = json.loads(files[app + ".runtimeconfig.json"], object_pairs_hook=unique_object)["runtimeOptions"]
    frameworks = config["frameworks"] if "frameworks" in config else [config["framework"]]
    expected = {"Microsoft.NETCore.App"}
    if app != "StoreAppHelper":
        expected.add("Microsoft.WindowsDesktop.App")
    require(config["tfm"] == "net8.0" and len(frameworks) == len(expected)
            and ("framework" in config) != ("frameworks" in config)
            and {f["name"] for f in frameworks if f["version"] == "8.0.0"} == expected,
            app + " runtime framework mismatch")

    deps = json.loads(files[app + ".deps.json"], object_pairs_hook=unique_object)
    target = deps["runtimeTarget"]["name"]
    groups = deps["targets"][target]
    version = VERSION if app in APPS[:2] else "6.3"
    entry = app + "/" + version
    require(target == ".NETCoreApp,Version=v8.0" and len(deps["targets"]) == 1
            and set(groups) == set(deps["libraries"])
            and entry in groups and deps["libraries"][entry]["type"] == "project"
            and app + ".dll" in groups[entry]["runtime"], app + " deps target or version mismatch")
    pending, seen, paths = [entry], set(), set()
    while pending:
        key = pending.pop()
        if key in seen:
            continue
        seen.add(key)
        group = groups[key]
        for name, ver in group.get("dependencies", {}).items():
            pending.append(name + "/" + ver)
        for asset_type in ("runtime", "native", "resources", "runtimeTargets"):
            for asset, meta in group.get(asset_type, {}).items():
                check_name(asset)
                leaf = asset.split("/")[-1]
                if asset_type == "resources":
                    locale = meta["locale"]
                    require(asset.split("/")[-2:-1] == [locale], "invalid resource locale")
                    path = locale + "/" + leaf
                elif asset_type == "runtimeTargets":
                    require(asset.split("/")[:2] == ["runtimes", meta["rid"]]
                            and meta["assetType"] == ("native" if "/native/" in asset else "runtime"),
                            "invalid runtime asset")
                    path = asset
                else:
                    path = leaf
                require(path not in paths, "duplicate dependency destination")
                paths.add(path)
    require(seen == set(groups) and paths == expected_dlls(app), app + " dependency manifest mismatch")
    require(paths <= files.keys(), app + " missing dependency")
    return paths


class WebIndex(HTMLParser):
    def __init__(self):
        super().__init__()
        self.icons = set()
        self.assets = set()

    def handle_starttag(self, tag, attrs):
        attr = dict(attrs)
        if tag == "link" and attr.get("rel") == "icon":
            self.icons.add(attr["href"])
            return
        if tag == "script":
            source, ext = attr["src"], ".js"
        elif tag == "link" and attr.get("rel") == "stylesheet":
            source, ext = attr["href"], ".css"
        else:
            return
        require(re.fullmatch(r"\./assets/index-[A-Za-z0-9_-]+\.(js|css)", source)
                and source.endswith(ext), "invalid web asset reference")
        self.assets.add("wwwroot/" + source[2:])


def web_assets(files, ico):
    index = WebIndex()
    try:
        index.feed(files["wwwroot/index.html"].decode("utf-8-sig"))
        index.close()
    except AssertionError:
        # HTMLParser may echo arbitrary marked-section text in its exception.
        raise Invalid("invalid web index") from None
    require(index.icons == {"./favicon.ico", "./favicon.svg"}
            and files["wwwroot/favicon.ico"] == ico == (ROOT / "web/public/favicon.ico").read_bytes()
            and files["wwwroot/favicon.svg"] == (ROOT / "assets/icon.svg").read_bytes()
            == (ROOT / "web/public/favicon.svg").read_bytes(),
            "favicon mismatch")
    require(len(index.assets) == 2 and {Path(name).suffix for name in index.assets} == {".js", ".css"}
            and index.assets <= files.keys(), "missing web bundle")
    return index.assets | {"wwwroot/index.html", "wwwroot/favicon.ico", "wwwroot/favicon.svg"}


def check_documents(files, report):
    for name, source in DOCS.items():
        if files.get(name) != (ROOT / source).read_bytes():
            report["errors"].append(name + " missing or different from source")
    sources = ROOT / "third_party/notices"
    require(stat.S_ISDIR(plain(sources).st_mode), "missing reference notices")
    originals = {}
    for path in sources.iterdir():
        check_name(path.name)
        info = plain(path)
        require(stat.S_ISREG(info.st_mode) and info.st_size and path.suffix == ".txt",
                "unexpected reference notice")
        originals["notices/" + path.name] = path.read_bytes()
    require(len(originals) == 19, "incomplete reference notice set")
    present = {name for name in files if name.startswith("notices/")}
    missing = len(originals.keys() - present)
    changed = sum(files[name] != originals[name] for name in originals.keys() & present)
    report["notices"] = {"expected": len(originals), "missing": missing, "changed": changed}
    if missing or changed:
        report["errors"].append(f"notices differ from source ({missing} missing, {changed} changed)")
    return DOCS.keys() | originals.keys()


def check_package(files, report):
    allowed = check_documents(files, report)
    for app in APPS:
        for ext in (".exe", ".dll", ".deps.json", ".runtimeconfig.json"):
            require(app + ext in files, "missing " + app + ext)
            allowed.add(app + ext)
    ico = (ROOT / "assets/icon.ico").read_bytes()
    allowed.update(web_assets(files, ico))
    dlls = set()
    report["entries"] = {}
    for app in APPS:
        paths = dependencies(app, files)
        dlls.update(paths)
        exe = files[app + ".exe"]
        pe_header(exe, x64=True)
        pe_header(files[app + ".dll"], x64=True)
        require((app + ".dll\0").encode("ascii") in exe, app + " apphost binding mismatch")
        entry = {"dlls": len(paths), "exe_sha256": sha(exe)}
        if app in APPS[:2]:
            items = resources(exe)
            entry["product_version"] = product_version(items)
            if app == "OpenUninstall":
                report["icon"] = icon_report(items, ico)
        report["entries"][app] = entry
    for path in dlls:
        pe_header(files[path])
    report["dlls"] = len(dlls)
    extra = len(files.keys() - allowed - dlls)
    require(not extra, f"unexpected package files ({extra})")


def check_extra(extra):
    # Other readers may honor an alternate Unicode pathname or Unix link target.
    pos = 0
    while pos < len(extra):
        tag, length = unpack("HH", extra, pos)
        pos += 4 + length
        require(pos <= len(extra) and tag in (0x0001, 0x000A, 0x5455, 0x5855, 0x7875),
                "unsupported ZIP extra field")


def check_payload(archive, data, member, expected):
    # Let ZipFile validate the local name and overlapping entries, including
    # directory markers. ZipExtFile.read() silently truncates to file_size,
    # so independently bound DEFLATE output and require an exact stream end.
    with archive.open(member):
        pass
    start = member.header_offset
    flags, method, crc, packed, size, names, extra = unpack("HH4xIIIHH", data, start + 6)
    require((flags, method) == (member.flag_bits, member.compress_type)
            and member.file_size == len(expected) and member.CRC == zlib.crc32(expected),
            "ZIP header or content mismatch")
    if not flags & 8:  # sizes and CRC may instead follow the payload in a data descriptor
        require(crc == member.CRC and packed in (member.compress_size, 0xFFFFFFFF)
                and size in (member.file_size, 0xFFFFFFFF), "inconsistent ZIP sizes or CRC")
    check_extra(block(data, start + 30 + names, extra))
    payload = block(memoryview(data), start + 30 + names + extra, member.compress_size)
    if method == zipfile.ZIP_DEFLATED:
        inflater = zlib.decompressobj(-zlib.MAX_WBITS)
        payload = inflater.decompress(payload, len(expected) + 1)
        require(inflater.eof and not inflater.unused_data, "invalid ZIP compressed length")
    require(payload == expected, "ZIP file content mismatch")


def check_zip(path, files):
    info = plain(path)
    require(stat.S_ISREG(info.st_mode) and info.st_size <= MAX_BYTES, "invalid or oversized ZIP")
    data = path.read_bytes()
    with zipfile.ZipFile(BytesIO(data)) as archive:
        members = archive.infolist()
        prefix = "OpenUninstall/" if all(m.orig_filename.startswith("OpenUninstall/")
                                         for m in members) else ""
        expected = {prefix + name: value for name, value in files.items()}
        dirs = {name[:i] for name in expected for i, char in enumerate(name) if char == "/"}
        seen = set()
        for member in members:
            raw = member.orig_filename
            require(raw == member.filename and raw, "ambiguous ZIP name")
            directory = raw.endswith("/")
            name = raw[:-1] if directory else raw
            check_name(name)
            require(name.casefold() not in seen, "duplicate ZIP member")
            seen.add(name.casefold())
            attrs = member.external_attr
            mode = stat.S_IFMT(attrs >> 16)
            require(mode in (0, stat.S_IFDIR if directory else stat.S_IFREG)
                    and not attrs & stat.FILE_ATTRIBUTE_REPARSE_POINT
                    and (directory or not attrs & stat.FILE_ATTRIBUTE_DIRECTORY),
                    "link or special entry in ZIP")
            require(not member.flag_bits & 1 and member.compress_type in
                    (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED), "unsupported ZIP encoding")
            check_extra(member.extra)
            if directory:
                require(name in dirs, "unexpected ZIP directory")
                content = b""
            else:
                require(name in expected, "unexpected ZIP file or layout")
                content = expected.pop(name)
            check_payload(archive, data, member, content)
        require(not expected, f"missing ZIP files ({len(expected)})")
    return {"layout": prefix or "flat", "files": len(files), "bytes": len(data), "sha256": sha(data)}


def verify(package, archive=None):
    report = {"schema": SCHEMA, "errors": []}
    stage = "package inventory"
    try:
        files = inventory(package.absolute())
        report["package"] = summary(files)
        stage = "package metadata or required files"
        check_package(files, report)
        if archive is not None:
            stage = "ZIP"
            report["zip"] = check_zip(archive, files)
    except Invalid as error:
        report["errors"].append(str(error))
    except (OSError, ValueError, TypeError, KeyError, IndexError, AttributeError, OverflowError,
            RuntimeError, EOFError, struct.error, zipfile.BadZipFile, zlib.error):
        # Exception text may contain paths, archive member names or JSON values.
        report["errors"].append("invalid or unreadable " + stage)
    report["ok"] = not report["errors"]
    return report


def write_report(path, package, archive, text):
    # Resolve short names and redirected parents before testing containment.
    target = path.resolve()
    require(package.resolve() not in (target, *target.parents)
            and (archive is None or target != archive.resolve())
            and ":" not in path.name, "unsafe report destination")
    try:
        info = plain(path)
    except FileNotFoundError:
        with path.open("x", encoding="utf-8", newline="\n") as output:
            output.write(text)
        return
    require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and info.st_size <= 65536,
            "unsafe report destination")
    if info.st_size:
        previous = json.loads(path.read_bytes())
        require(isinstance(previous, dict) and previous.get("schema") == SCHEMA,
                "refusing to replace unrelated file")
    with path.open("w", encoding="utf-8", newline="\n") as output:
        output.write(text)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package", required=True, type=Path, metavar="DIR")
    parser.add_argument("--zip", type=Path, metavar="ARCHIVE")
    parser.add_argument("--json", type=Path, metavar="REPORT", help="also write JSON outside the package")
    args = parser.parse_args(argv)
    report = verify(args.package, args.zip)
    text = json.dumps(report, indent=2, sort_keys=True) + "\n"
    if args.json is not None:
        try:
            write_report(args.json, args.package, args.zip, text)
        except (Invalid, OSError, RuntimeError, ValueError):
            report["errors"].append("unsafe or unwritable report destination")
            report["ok"] = False
            text = json.dumps(report, indent=2, sort_keys=True) + "\n"
    sys.stdout.write(text)
    return 0 if report["ok"] else 1


if __name__ == "__main__":
    sys.exit(main())
