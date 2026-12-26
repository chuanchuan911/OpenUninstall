"""Validate the Release resource inputs without opening images in the shell or loading old binaries."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import struct
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
BCU = "third_party/bcu/source/"
GROUPS = ("KlocTools/Properties/Localisation", "KlocTools/Resources/CommonStrings",
          "UninstallTools/Properties/Localisation")
LOCALES = "ar cs de el es fr hu it ja ko nl pl pt pt-BR ru sl sv tr uk vi zh-Hans zh-Hant".split()
ICONS = {"assets/icon.ico": [16, 24, 32, 48, 64, 128, 256],
         BCU + "SteamHelper/steam.ico": [50], BCU + "StoreAppHelper/icon.ico": [50]}
SVG = "assets/icon.svg"
HISTORIC = [BCU + "NBug_custom/NBug.Configurator/" + name for name in
            ("NBug.Configurator.exe", "NBug.Examples.WinForms.exe", "NBug.dll")] + [BCU + "es.exe"]


def require(ok, detail):
    if not ok:
        raise ValueError(detail)


def xml(data):
    text = data.decode("utf-8-sig")
    require(not re.search(r"<!\s*(?:DOCTYPE|ENTITY)", text, re.I), "external XML declarations")
    return ET.fromstring(text)


def strings(data):
    root = xml(data)
    require(root.tag == "root", "not RESX")
    result = {}
    for node in root.findall("data"):
        name = node.get("name")
        text = node.findtext("value")
        require(name and name not in result and text and text.strip(), f"missing or repeated value {name}")
        require("mimetype" not in node.attrib and "type" not in node.attrib, f"non-string resource {name}")
        result[name] = text
    require(result, "empty RESX")
    return result


def parameters(value):
    # These three resource families use only numbered, unformatted parameters.
    matches = sorted(re.findall(r"\{[0-9]+\}", value))
    require(not re.search("[{}]", re.sub(r"\{[0-9]+\}", "", value)), "malformed braces")
    return matches


def check_ico(data, sizes):
    require(struct.unpack_from("<HHH", data) == (0, 1, len(sizes)), "invalid ICO directory")
    end = 6 + len(sizes) * 16
    kinds = []
    for i, size in enumerate(sizes):
        w, h, _, spare, planes, bits, length, offset = struct.unpack_from("<BBBBHHII", data, 6 + i * 16)
        require((w or 256) == (h or 256) == size and (spare, planes, bits) == (0, 1, 32), "invalid frame")
        require(offset == end and length > 0 and offset + length <= len(data), "invalid frame range")
        end += length
        frame = data[offset:end]
        if frame.startswith(b"\x89PNG\r\n\x1a\n"):
            require(frame[12:16] == b"IHDR" and struct.unpack_from(">II", frame, 16) == (size, size)
                    and frame[-8:-4] == b"IEND", "invalid PNG metadata")
            kinds.append("PNG")
        else:
            require(struct.unpack_from("<IiiHH", frame) == (40, size, size * 2, 1, 32)
                    and length >= 40 + 4 * size * size, "invalid DIB metadata")
            kinds.append("DIB")
    require(end == len(data), "unreferenced ICO bytes")
    return sorted(set(kinds))


def check_svg(data):
    root = xml(data)
    require(root.tag == "{http://www.w3.org/2000/svg}svg" and root.get("viewBox") == "0 0 256 256", "SVG root")
    ids = {node.get("id") for node in root.iter() if node.get("id")}
    for node in root.iter():
        require(node.tag.rsplit("}", 1)[-1] in {"defs", "svg", "path", "rect", "linearGradient",
                                                 "radialGradient", "stop"}, "active or unexpected SVG element")
        for name, value in node.attrib.items():
            require(not name.rsplit("}", 1)[-1].lower().startswith("on")
                    and name.rsplit("}", 1)[-1].lower() not in {"href", "style"}, "active SVG attribute")
            if "url(" in value.lower():
                require(value in {f"url(#{key})" for key in ids}, "non-local SVG reference")
    return len(ids)


def inspect(root):
    results = {}
    problems = []

    def read(name, role):
        data = (root / name).read_bytes()
        results[name] = {"role": role, "bytes": len(data), "sha256": hashlib.sha256(data).hexdigest()}
        return data

    for group in GROUPS:
        base = BCU + group
        names = [base + ".resx", *(base + "." + loc + ".resx" for loc in LOCALES)]
        actual = {p.relative_to(root).as_posix() for p in (root / base).parent.glob(Path(base).name + "*.resx")}
        require(set(names) == actual, f"changed locale set for {group}")
        neutral = None
        for name in names:
            values = strings(read(name, "resx"))
            if neutral is None:
                neutral = values
            require(values.keys() <= neutral.keys(), f"unknown translations in {name}")
            count = 0
            for key, text in values.items():
                try:
                    expected = parameters(neutral[key])
                    require(parameters(text) == expected, "parameter mismatch")
                    count += len(expected)
                except ValueError as error:
                    problems.append(f"{name} {key} {error}")
            results[name].update(entries=len(values), fallback=len(neutral) - len(values), parameters=count)
    for name, sizes in ICONS.items():
        kinds = check_ico(read(name, "ico"), sizes)
        results[name].update(sizes=sizes, formats=kinds)
    gradients = check_svg(read(SVG, "svg"))
    results[SVG]["gradients"] = gradients
    for name in HISTORIC:
        read(name, "not-compiled")
    return results, problems


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", type=Path, default=ROOT, help="alternate source tree for comparison")
    parser.add_argument("--report", action="store_true", help="write evidence for the current repository")
    args = parser.parse_args()
    files, problems = inspect(args.root.resolve())
    if problems:
        raise SystemExit("\n".join(problems))
    resx = {p: row for p, row in files.items() if row["role"] == "resx"}
    summary = {"resx": len(resx), **{key: sum(row[key] for row in resx.values())
                                   for key in ("entries", "parameters", "fallback")},
               "ico": len(ICONS), "svg": 1, "excluded": len(HISTORIC)}
    if args.report:
        require(args.root.resolve() == ROOT, "only write reports for the working tree")
        evidence = ROOT / "docs/audit/evidence"
        inventory = json.loads((evidence / "file-inventory.json").read_text(encoding="utf-8"))
        require(set(inventory["resx"]) == set(resx), "resource list differs from MSBuild")
        require(set(inventory["follow_up"]["inactive_bcu_binaries"]) == set(HISTORIC), "historic binary set changed")
        (evidence / "resources.json").write_text(json.dumps({"totals": summary, "files": files},
            indent=2, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")
    print(json.dumps(summary))


if __name__ == "__main__":
    main()
