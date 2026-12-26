"""OpenUninstall repository and Release/x64 input inventory. Evaluation only."""

import argparse
import csv
import hashlib
import io
import json
import os
from pathlib import Path
import posixpath
import re
import subprocess
import xml.etree.ElementTree as ET
from collections import Counter, defaultdict


ROOT = Path(__file__).resolve().parents[1]
BASE = "7561e2e2cd6e4c2056752a844a55580610d91ecc"
CSV = "docs/audit/file-inventory.csv"
JSON = "docs/audit/evidence/file-inventory.json"
OUTPUTS = {CSV, JSON}
METHOD = "docs/audit/inventory-method.md"
SCRIPT = "tools/audit-inventory.py"
SLN = "OpenUninstall.sln"
BUILD = "tools/build.mjs"
BCU = "third_party/bcu/source/"
UT = BCU + "UninstallTools/"
ENGINE = "src/OpenUninstall.Core/BcuEngineService.cs"
APP = UT + "Factory/ApplicationUninstallerFactory.cs"
JUNK = UT + "Junk/JunkManager.cs"
STARTUP = UT + "Startup/StartupManager.cs"
ADDER = UT + "Factory/InfoAdders/InfoAdderManager.cs"
ITEMS = ("Compile", "EmbeddedResource", "Content", "Resource", "Page",
         "ApplicationDefinition", "AdditionalFiles", "None", "ProjectReference")
PROPS = ("Configuration", "Platform", "AssemblyName", "OutputType", "ApplicationIcon",
         "ApplicationManifest", "MSBuildAllProjects")


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def git_files(*args):
    raw = subprocess.check_output(["git", "--no-optional-locks", "-c", "core.safecrlf=false", *args], cwd=ROOT)
    return set(raw.decode("utf-8").split("\0")) - {""}


def snapshot():
    base = git_files("ls-tree", "-r", "--name-only", "-z", BASE)
    listed = git_files("ls-files", "-co", "--exclude-standard", "-z")
    changed = git_files("diff", "--no-ext-diff", "--no-textconv", "--no-renames",
                        "--name-only", "-z", BASE, "--")
    # Count both products on the first run too. Their contents never enter either digest.
    paths = sorted(base | listed | OUTPUTS)
    status = {}
    for path in paths:
        if path not in OUTPUTS and not (ROOT / path).is_file():
            status[path] = "删除" if path in base else "新增后缺失"
        elif path not in base:
            status[path] = "新增"
        else:
            status[path] = "修改" if path in changed else "未变"
    return base, status


def release_projects():
    sln = read(SLN)
    mappings = dict(re.findall(r'^\s*(\{[^}]+\})\.Release\|x64\.Build\.0 = (.+)$', sln, re.M))
    projects = {}
    for path, guid in re.findall(r'^Project\(.*?\) = ".*?", "(.*?\.csproj)", "(.+?)"', sln, re.M):
        if guid in mappings:
            if mappings[guid] != "Release|x64":
                raise ValueError("检查解决方案平台映射 " + path)
            projects[guid] = path.replace("\\", "/")
    if not projects or projects.keys() != mappings.keys():
        raise ValueError("无法解析所有 Release|x64 工程")
    return sorted(projects.values())


def local_input(project, value):
    """Never export FullPath, absolute imports, build-output items or machine metadata."""
    if not value:
        return None
    full = Path(os.path.abspath(ROOT / Path(project).parent / value))
    try:
        rel = full.relative_to(ROOT)
    except ValueError:
        return None
    if any(part.lower() in {"bin", "obj", "generated"} for part in rel.parts):
        return None
    return rel.as_posix()


def evaluate(project):
    command = ["dotnet", "msbuild", project, "-nologo", "-m:1", "-nr:false",
               "-p:Configuration=Release", "-p:Platform=x64",
               "-getItem:" + ",".join(ITEMS), "-getProperty:" + ",".join(PROPS)]
    env = dict(os.environ, DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_PROCESSOR_COUNT="1")
    raw = subprocess.check_output(command, cwd=ROOT, env=env)
    result = json.loads(raw)
    props = result["Properties"]
    if (props["Configuration"], props["Platform"]) != ("Release", "x64"):
        raise ValueError("MSBuild 配置不符 " + project)
    return result


def project_inputs(project, result):
    props = result["Properties"]
    for kind in ITEMS:
        for item in result["Items"][kind]:
            yield kind, local_input(project, item["FullPath"])
    for key in ("ApplicationIcon", "ApplicationManifest"):
        yield key, local_input(project, props[key])
    for value in props["MSBuildAllProjects"].split(";"):
        path = local_input(project, value)
        if path != project:
            yield "Import", path
    yield "Project", project


def project_graph(present):
    projects = release_projects()
    inputs = defaultdict(lambda: defaultdict(set))
    summary = {}
    for project in projects:  # Keep at most one MSBuild process active.
        result = evaluate(project)
        for kind, path in project_inputs(project, result):
            if path:
                if path not in present:
                    raise ValueError(f"{project} 存在缺失或清单外的 {kind} 输入，请检查工作区")
                inputs[path][kind].add(project)
        refs = sorted(p for p, uses in inputs.items() if project in uses.get("ProjectReference", ()))
        counts = Counter(k for uses in inputs.values() for k, ps in uses.items() if project in ps)
        props = result["Properties"]
        summary[project] = {"assembly": props["AssemblyName"], "output": props["OutputType"],
                            "references": refs, "items": {k: counts[k] for k in ITEMS}}
    entry_list = check_source(BUILD, "const entryPoints =").split("const entryPoints =", 1)[1].split(";", 1)[0]
    names = set(re.findall(r'"([\w.]+)"', entry_list))
    entries = [p for p in projects if summary[p]["assembly"] in names and
               summary[p]["output"] in {"Exe", "WinExe"}]
    production = set()
    pending = list(entries)
    while pending:
        project = pending.pop()
        if project not in production:
            production.add(project)
            pending.extend(summary[project]["references"])
    tests = {p for p in projects if p.endswith(".Tests.csproj")}
    if not entries or len(entries) != len(names) or tests & production or production | tests != set(projects):
        raise ValueError("发行入口、引用闭包和测试工程与解决方案不符")
    for project, info in summary.items():
        info["role"] = "test" if project in tests else "entry" if project in entries else "library"
    compiled = {p for p, uses in inputs.items() if "Compile" in uses}
    prod = {p for p in compiled if inputs[p]["Compile"] & production}
    test = {p for p in compiled if inputs[p]["Compile"] & tests}
    msbuild = {
        "configuration": "Release|x64", "projects": summary, "entry_points": entries,
        "production_projects": len(production), "test_projects": len(tests),
        "item_instances": {k: sum(i["items"][k] for i in summary.values()) for k in ITEMS},
        "unique_files": {k: sum(k in uses for uses in inputs.values()) for k in ITEMS},
        "compile": {"production": len(prod), "own_production": sum(p.startswith("src/") for p in prod),
                    "bcu_production": sum(p.startswith(BCU) for p in prod),
                    "tests_including_links": len(test), "test_only": len(test - prod),
                    "production_and_tests": sorted(prod & test),
                    "shared": {p: sorted(inputs[p]["Compile"]) for p in sorted(compiled)
                               if len(inputs[p]["Compile"]) > 1}},
        "not_compiled_under_src": sorted(p for p in present - compiled
                                         if p.startswith("src/") and p.endswith(".cs")),
    }
    return inputs, prod, msbuild


def resource_counts(inputs):
    counts = {}
    for path, uses in sorted(inputs.items()):
        if "EmbeddedResource" not in uses or not path.endswith(".resx"):
            continue
        data = ET.parse(ROOT / path).getroot().findall("data")
        names = {item.get("name") for item in data}
        counts[path] = {"data": len(data), "duplicate_names": len(data) - len(names),
                        "file_refs": sum("ResXFileRef" in item.get("type", "") for item in data)}
    return counts


def check_source(path, *tokens):
    source = read(path)
    for token in tokens:
        if token not in source:
            raise ValueError(f"请重新核对 {path} 中的 {token}")
    return source


def discovery(production):
    """Extract declarations and gates, checking the reviewed dispatch points for drift."""
    engine = check_source(ENGINE, "ApplicationUninstallerFactory.GetUninstallerEntries(",
                          "JunkManager.FindJunk(", "bool scanDrives = false")
    app = check_source(APP, "GetTypesImplementingBase<IIndependantUninstallerFactory>(",
                       "typeof(IIndependantUninstallerFactory)", "contract.Assembly.GetTypes()",
                       "if (factory.IsEnabled())", "Parallel.ForEach(StartupManager.Factories,",
                       "new ConcurrentApplicationFactory(", "MsiTools.MsiEnumProducts()")
    check_source(JUNK, "GetTypesImplementingBase<IJunkCreator>(new[] { typeof(IJunkCreator).Assembly })",
                 "type != typeof(ProgramFilesOrphans)", "targetEntries.All(target => JunkPath.IsProtected(",
                 "scanners.Remove(typeof(Finders.Registry.ComScanner))",
                 "targetEntries.All(target => target.UninstallerKind != UninstallerType.Steam)",
                 "scanners.Remove(typeof(Finders.Misc.ShortcutJunk))", "scanner is SteamFactory && !IsSteamGame(")
    lazy_icons = {"BasicIconGetter", "FileIconGetter", "KnownNameIconGetter"}
    check_source(ADDER, "typeof(IMissingInfoAdder)", "Assembly.GetExecutingAssembly().GetTypes()",
                 "lazyIcons = UninstallToolsGlobalConfig.FastStartupMode",
                 "x is not (BasicIconGetter or FileIconGetter or KnownNameIconGetter)")
    config = dict(re.findall(r"UninstallToolsGlobalConfig\.(Scan\w+|FastStartupMode) = (\w+);", engine))
    gates = {"IUninstallerFactory": "直接调用", "IIndependantUninstallerFactory": "反射"}
    states = {"true": "启用", "false": "禁用", "scanDrives": "按需，默认关闭"}
    startup = dict(re.findall(r", (\w+Factory)\.(\w+) \}", read(STARTUP)))
    roles = defaultdict(list)
    factories, finders, other, adders = {}, {}, {}, {}
    skip = {"ComScanner": "全部安装路径受保护时跳过",
            "ShortcutJunk": "全部安装路径受保护且无 Steam 目标时跳过",
            "SteamFactory": "限 IsSteamGame 验证的 Steam 目标",
            "ProgramFilesOrphans": "普通扫描排除，独立 FindProgramFilesJunk 入口"}
    for path in sorted(production):
        if not path.startswith(UT):
            if b"FindProgramFilesJunk(" in (ROOT / path).read_bytes():
                raise ValueError("出现新的孤儿扫描调用 " + path)
            continue
        source = read(path)
        for name, bases in re.findall(r"^\s*(?:public|internal) (?:sealed |partial )*class (\w+)\s*:\s*([^\n{]+)",
                                      source, re.M):
            for base in map(str.strip, bases.split(",")):
                if base in gates:
                    if base == "IUninstallerFactory":
                        flag = {"RegistryFactory": "ScanRegistry", "DirectoryFactory": "ScanDrives"}[name]
                        if f"if (UninstallToolsGlobalConfig.{flag})" not in app or f"new {name}(" not in app:
                            raise ValueError("直接调用条件改变 " + name)
                    else:
                        flag, = re.findall(r"bool IsEnabled\(\) => UninstallToolsGlobalConfig\.(\w+);", source)
                    state = states[config[flag]]
                    factories[name] = {"path": path, "dispatch": gates[base], "gate": flag, "state": state}
                    roles[path].append(f"软件发现·{gates[base]}·{flag} {state}")
                elif base in {"IJunkCreator", "JunkCreatorBase"}:
                    is_finder = path.startswith(UT + "Junk/Finders/")
                    group = finders if is_finder else other
                    rule = skip.get(name, "普通扫描候选")
                    group[name] = {"path": path, "rule": rule}
                    roles[path].append(("Finder" if is_finder else "IJunkCreator") + "·" + rule)
                elif base == "IMissingInfoAdder":
                    adders[name] = path
                    roles[path].append("信息补全·快速模式关闭，宿主按需读取图标" if name in lazy_icons else
                                       "信息补全·反射候选，按字段和优先级筛选")
        name = Path(path).stem
        if name in startup:
            roles[path].append("启动项枚举·已注册 " + startup[name])
    if (len(finders), set(other), len(factories), len(startup), len(adders)) != (
            21, {"SteamFactory", "ProgramFilesOrphans"}, 11, 4, 21):
        raise ValueError("发现类型与复核记录不符，请核查声明、接口或编译项变动")
    roles[APP].append("清单调度、MSI 枚举、合并和启动项关联")
    roles[UT + "Factory/ConcurrentApplicationFactory.cs"].append("独立工厂并发调度")
    roles[JUNK].append("残留发现、过滤、去重")
    roles[ADDER].append("信息补全调度")
    return roles, {"host_flags": config, "factories": factories,
                   "factory_states": dict(Counter(f["state"] for f in factories.values())),
                   "startup_factories": startup, "finders": finders, "other_junk_creators": other,
                   "info_adders": adders, "deferred_icons": sorted(lazy_icons),
                   "dispatch_sources": [ENGINE, APP, STARTUP, JUNK, ADDER]}


def web_graph(present):
    """Follow this frontend's relative static imports, including type-only edges."""
    entry, = re.findall(r'<script type="module" src="/([^"]+)"', read("web/index.html"))
    pending = ["web/" + entry]
    edges = defaultdict(set)
    visited = set()
    while pending:
        source = pending.pop()
        if source in visited:
            continue
        visited.add(source)
        if source.endswith(".css"):
            continue
        for kind, target in re.findall(r'^import\s+(type\s+)?(?:[^;]*?\s+from\s+)?["\'](\.[^"\']+)["\']',
                                       read(source), re.M):
            stem = posixpath.normpath(posixpath.join(posixpath.dirname(source), target))
            path, = (stem + ext for ext in ("", ".ts", ".tsx") if stem + ext in present)
            edges[path].add((source, bool(kind)))
            pending.append(path)
    edges["web/" + entry].add(("web/index.html", False))
    return {p: {"imported_by": sorted({src for src, _ in calls}),
                "types_only": all(t for _, t in calls)} for p, calls in sorted(edges.items())}


def report_links(present):
    """Index historical file tables separately from incidental filename mentions."""
    tables = defaultdict(list)
    mentions = defaultdict(list)
    docs = sorted(p for p in present if p.startswith("docs/audit/") and p.endswith(".md") and p != METHOD)
    bases = {"libraries": "", "bcu-providers": BCU, "host": "src/OpenUninstall.Host/",
             "cli-process": "", "web": "web/", "resources": "", "core-integration": "",
             "notices": ""}
    junk_files = {Path(p).name: p for p in present if p.startswith(UT + "Junk/") and p.endswith(".cs")}
    tokens = defaultdict(set)
    for p in present:
        if p.startswith(("src/", "tools/", ".github/", "web/", "assets/", "third_party/notices/")) or (
                p.startswith(UT) and p.endswith(".cs")) or "/" not in p:
            tokens[Path(p).name].add(p)
            if p.endswith(("Tests.cs", "useReviewPage.tsx", "Factory.cs", "MsiCommandIdentity.cs")):
                tokens[Path(p).stem].add(p)
    unique = {key: next(iter(paths)) for key, paths in tokens.items() if len(paths) == 1}
    pattern = re.compile(r"(?<!\w)(?:" + "|".join(map(re.escape, sorted(unique, key=len, reverse=True)))
                         + r")(?!\w)")
    for doc in docs:
        title = Path(doc).stem
        seen = set()
        for n, line in enumerate(read(doc).splitlines(), 1):
            ref = f"{doc}:{n}"
            for hit in pattern.findall(line):
                path = unique[hit]
                if path not in seen:
                    mentions[path].append(ref)
                    seen.add(path)
            if not line.startswith("|"):
                continue
            cells = [cell.strip() for cell in line.split("|")[1:-1]]
            if len(cells) < 2:
                continue
            if title in bases:
                for token in re.findall(r"\x60([^\x60]+)\x60", cells[0]):
                    path = posixpath.normpath(bases[title] + token)
                    if path in present and (title != "libraries" or path.startswith(BCU)):
                        tables[path].append(ref)
            if title == "bcu-scanners":
                if cells[0].isdigit():
                    path = UT + "Junk/Finders/" + cells[1].replace(".", "/") + ".cs"
                    if path in present:
                        tables[path].append(ref)
                for name in re.findall(r"(\w+\.cs)\b", cells[0]):
                    if name in junk_files:
                        tables[junk_files[name]].append(ref)
    return tables, mentions


def module(path):
    parts = path.split("/")
    if path.startswith(BCU):
        return "BCU/" + (parts[3] if len(parts) > 4 else "共享")
    if path.startswith("third_party/bcu/"):
        return "BCU/仓库"
    if path.startswith("src/"):
        return parts[1]
    return parts[0] if len(parts) > 1 else "根目录"


def scope(path, uses, web, prod):
    if "Compile" in uses:
        if path not in prod:
            return "测试源码"
        return "BCU 产品源码" if path.startswith(BCU) else "自有产品源码"
    if path in {SLN, "src/BcuHelpers.targets"} or uses.keys() & {"Project", "Import"}:
        return "项目与构建配置"
    if uses.keys() - {"None"}:
        return "资源与清单输入"
    if path.startswith("third_party/notices/") or path in {
            "LICENSE", "NOTICE", "README.md", "SECURITY.md", "THIRD_PARTY.md", "third_party/bcu/Licence.txt"}:
        return "随包材料"
    if path == "third_party/bcu/NOTICE":
        return "随包声明来源"
    if path.startswith("third_party/bcu/"):
        return "BCU 仅 None" if uses else "BCU 未纳入"
    if path.startswith("web/tests/"):
        return "Web 测试与样本"
    if path in web:
        return "Web 类型引用" if web[path]["types_only"] else "Web 入口依赖"
    if path == "web/index.html" or path.startswith("web/public/"):
        return "Web 入口与静态资源"
    if path.startswith("web/src/"):
        return "Web 未匹配入口"
    if path.startswith("web/"):
        return "Web 工具与依赖"
    if path.startswith(".github/") or path in {BUILD, ".gitignore", "tools/verify-portable.py", "tools/check-resources.py"}:
        return "构建、验包与 CI"
    if path.startswith(("tools/test", "tools/fixture-")) or path == "tools/measure-startup.ps1":
        return "测试脚本与夹具"
    if path == "assets/icon.svg":
        return "验包对照资源"
    if path in OUTPUTS or path in {SCRIPT, METHOD} or path.startswith("docs/audit/evidence/"):
        return "清单工具与证据"
    if path.startswith("docs/") or path.endswith(".md"):
        return "文档与审计记录"
    return "其他仓库文件"


RISKS = {
    "测试源码": "夹具隔离、临时数据与断言边界", "Web 测试与样本": "宿主模拟、交互断言和基准数据",
    "项目与构建配置": "编译范围、引用、平台和依赖版本", "资源与清单输入": "界面、权限声明与本地化",
    "随包材料": "发行说明、署名与许可完整性", "随包声明来源": "来源和副本一致性",
    "BCU 未纳入": "存量源码、授权和未来误引入", "BCU 仅 None": "项目元数据与误打包",
    "Web 入口依赖": "目标选择、消息桥与交互状态", "Web 类型引用": "前后端协议与空值",
    "Web 入口与静态资源": "加载入口、图标与相对路径", "Web 工具与依赖": "锁文件、工具链与构建配置",
    "Web 未匹配入口": "遗漏引用或过期代码", "构建、验包与 CI": "依赖、签名、发布权限和产物完整性",
    "测试脚本与夹具": "进程、注册表写入和夹具回收", "验包对照资源": "包内图标一致性",
    "清单工具与证据": "覆盖口径、路径隐私与可重现性", "文档与审计记录": "证据时效、隐私与适用范围",
    "其他仓库文件": "范围遗漏与配置漂移",
}


def risk(path, group):
    if group == "BCU 未纳入" and path.lower().endswith((".dll", ".exe")):
        return "存量二进制来源与误执行"
    if group in RISKS:
        return RISKS[group]
    if path.startswith("src/OpenUninstall.Host/"):
        return "宿主权限、生命周期与 WebView 消息"
    if path.startswith("src/OpenUninstall.Cli/"):
        return "命令解析、显式确认与退出码"
    if path.startswith("src/"):
        if re.search("Recovery|Rollback|Transfer|Fingerprint|Backup", path):
            return "备份完整性、冲突与恢复写入"
        if re.search("Log|IconCache", path):
            return "路径、缓存和敏感信息"
        return "对象归属、卸载、清理和执行权限"
    if path.startswith(UT):
        if "/Junk/" in path:
            return "残留误认、资源归属与置信度"
        if "/Startup/" in path:
            return "启动项关联与系统配置"
        if "/Factory/" in path:
            return "来源识别、命令补全与清单完整性"
        return "卸载调度、状态判断与数据契约"
    if path.startswith((BCU + "SteamHelper/", BCU + "OculusHelper/", BCU + "StoreAppHelper/")):
        return "平台身份、辅助器查询和卸载限制"
    return "共享实现、路径、系统 API 与资源访问"


def evidence(path, group, uses, web, roles):
    if uses:
        refs = {proj for projects in uses.values() for proj in projects}
        if path in refs:
            refs.remove(path)
            refs.add(SLN)
        if path in roles:
            refs.add(ENGINE)
            if "/Junk/" in path or path.endswith("/SteamFactory.cs"):
                refs.add(JUNK)
            if "/Junk/" not in path:
                refs.add(APP)
            if "/Startup/" in path:
                refs.add(STARTUP)
            if "/InfoAdders/" in path:
                refs.add(ADDER)
        return sorted(refs - {path})
    if path in web:
        return web[path]["imported_by"]
    if path.startswith("web/tests/"):
        return ["web/package.json", "web/tests/run-tests.mjs"]
    if path.startswith("web/"):
        return [BUILD, "web/package.json"]
    if path.startswith(".github/"):
        return [".github/workflows/ci.yml", ".github/workflows/release.yml",
                ".github/actions/verify-windows/action.yml"]
    if path.startswith("tools/fixture-recovery/"):
        return ["tools/test-crash.ps1"]
    if path.startswith("tools/fixture-"):
        return ["tools/test-e2e.mjs"]
    if path in {"tools/test-render.ps1", "tools/measure-startup.ps1"}:
        return ["src/OpenUninstall.Host/StartupOptions.cs", "src/OpenUninstall.Host/MainWindow.xaml.cs"]
    if path.startswith("tools/tests/") or path in {"tools/test-e2e.mjs", "tools/verify-portable.py",
                                                  "tools/check-resources.py", "tools/test-crash.ps1"}:
        return [".github/scripts/Test-PortablePackage.ps1"]
    if path == "assets/icon.svg":
        return ["tools/verify-portable.py"]
    if group == "BCU 未纳入":
        return [SLN, BUILD]
    if path == SLN or group == "随包材料":
        return [BUILD]
    if group == "随包声明来源":
        return ["third_party/notices/BCU-NOTICE.txt"]
    if path == BUILD:
        return [".github/actions/verify-windows/action.yml"]
    return [SCRIPT if path == METHOD else METHOD]


def digest(path):
    with (ROOT / path).open("rb") as f:
        h = hashlib.sha256()
        for block in iter(lambda: f.read(1024 * 1024), b""):
            h.update(block)
        return h.hexdigest()


def write_if_changed(path, data):
    target = ROOT / path
    if not target.is_file() or target.read_bytes() != data:
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true",
                        help="Read only. Fail on changed reports or a missing review row for active inputs.")
    args = parser.parse_args()
    base, status = snapshot()
    present = {p for p, s in status.items() if s not in {"删除", "新增后缺失"}}
    inputs, prod, build = project_graph(present)
    resources = resource_counts(inputs)
    roles, dynamic = discovery(prod)
    web = web_graph(present)
    tables, mentions = report_links(present)
    groups, links = {}, {}
    buf = io.StringIO(newline="")
    writer = csv.writer(buf)
    writer.writerow(["路径", "基线状态", "模块", "参与方式", "MSBuild 项及项目", "发现与启用条件",
                     "风险面", "本次核对方式", "证据引用", "既有审阅记录", "专题定位", "SHA256"])
    for path, state in status.items():
        uses = inputs.get(path, {})
        group = scope(path, uses, web, prod) if path in present else "工作树缺失"
        groups[path] = group
        details = [f"{kind}=" + ",".join(sorted(Path(p).stem for p in projects))
                   for kind, projects in sorted(uses.items())]
        checks = ["Git 与实存"]
        sha = ""
        if path in OUTPUTS:
            checks = ["本次生成，免自哈希"]
        elif path in present:
            sha = digest(path)
            checks.append("SHA256")
        if uses:
            checks.append("MSBuild 静态求值")
        elif group == "BCU 未纳入":
            checks.append("活动输入集差集")
        if path in roles:
            checks.append("静态分派规则")
        if path in resources:
            checks.append("RESX 结构计数")
        if path in web:
            checks.append("静态导入")
        prior = "逐文件表" if path in tables else "仅名称命中" if path in mentions else "未匹配"
        links[path] = prior
        refs = evidence(path, group, uses, web, roles)
        refs = [r for r in refs if r in present and r != path]
        pointers = tables.get(path, []) + [ref for ref in mentions.get(path, [])
                                          if not any(ref.split(":")[0] == t.split(":")[0]
                                                     for t in tables.get(path, []))]
        writer.writerow([path, state, module(path), group, " | ".join(details), "、".join(roles.get(path, [])),
                         risk(path, group) if path in present else "删除影响与引用残留",
                         "、".join(checks), " | ".join(refs), prior, " | ".join(pointers), sha])

    def tally(values):
        return dict(sorted(Counter(values).items()))

    compile_files = {p for p in inputs if "Compile" in inputs[p]}
    bcu = {p for p in present if p.startswith("third_party/bcu/")}
    unlinked = present - tables.keys() - mentions.keys()
    review_inputs = {path for path in present if groups[path] not in
                     {"文档与审计记录", "清单工具与证据", "BCU 未纳入"}} | {SCRIPT}
    summary = {
        "baseline": BASE,
        "counts": {"baseline": len(base), "union": len(status), "present": len(present),
                   "hashed": len(present - OUTPUTS), "by_status": tally(status.values()),
                   "by_scope": tally(groups.values()), "by_module": tally(map(module, status)),
                   "prior_records": tally(links.values()), "production_prior_records": tally(links[p] for p in prod),
                   "review_input_records": tally(links[p] for p in review_inputs)},
        "hash_exclusions": sorted(OUTPUTS),
        "absent": sorted(status.keys() - present),
        "msbuild": build, "resx": resources,
        "bcu": {"present": len(bcu), "by_scope": tally(groups[p] for p in bcu),
                "cs_present": sum(p.endswith(".cs") for p in bcu),
                "cs_not_compiled": sum(p.endswith(".cs") for p in bcu - compile_files),
                "inactive_projects": sorted(p for p in bcu - inputs.keys() if p.endswith((".csproj", ".vcxproj")))},
        "discovery": dynamic,
        "web": web,
        "follow_up": {
            "inputs_without_file_table": sorted(review_inputs - tables.keys()),
            "production_without_file_table": sorted(prod - tables.keys()),
            "production_without_name_or_table": sorted(prod & unlinked),
            "tests_without_name_or_table": sorted((compile_files - prod) & unlinked),
            "web_or_tools_without_name_or_table": sorted(p for p in unlinked if p != SCRIPT and
                                                          p.startswith(("web/", "tools/", ".github/"))),
            "resources_without_file_table": sorted(p for p in present - tables.keys()
                                                   if groups[p] == "资源与清单输入"),
            "unmatched_web_source": sorted(p for p in present if groups[p] == "Web 未匹配入口"),
            "inactive_bcu_binaries": sorted(p for p in bcu if groups[p] == "BCU 未纳入"
                                             and p.lower().endswith((".exe", ".dll"))),
        },
        "method": METHOD, "scope": "程序化静态盘点。专题指针仅定位历史记录，不证明最终版本逐行审阅或运行通过。",
    }
    outputs = {CSV: buf.getvalue().encode("utf-8-sig"),
               JSON: (json.dumps(summary, ensure_ascii=False, indent=2) + "\n").encode("utf-8")}
    if args.check:
        missing = summary["follow_up"]["inputs_without_file_table"]
        if missing:
            raise SystemExit("Missing review rows: " + ", ".join(missing))
        stale = [p for p, data in outputs.items() if not (ROOT / p).is_file() or (ROOT / p).read_bytes() != data]
        if stale:
            raise SystemExit("Outdated inventory: " + ", ".join(stale))
    else:
        for path, data in outputs.items():
            write_if_changed(path, data)
    print(f"{len(base)} baseline, {len(status)} rows, {len(present)} present, "
          f"{len(build['projects'])} projects, {len(compile_files)} unique Compile ({len(prod)} product), "
          f"{len(dynamic['finders'])} Finders, {len(dynamic['factories'])} inventory factories")


if __name__ == "__main__":
    main()
