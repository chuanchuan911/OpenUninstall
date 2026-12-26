# OpenUninstall 2.0.1

[![CI](https://github.com/chuanchuan911/OpenUninstall/actions/workflows/ci.yml/badge.svg)](https://github.com/chuanchuan911/OpenUninstall/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![BCU Engine: Apache-2.0](https://img.shields.io/badge/Engine-BCUninstaller%206.3%20(Apache--2.0)-green.svg)](third_party/bcu/Licence.txt)
[![Platform: Windows x64](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6.svg)](#快速构建与验证)

OpenUninstall 是 Windows x64 的批量卸载与残留清理工具。桌面版和命令行共用基于 Bulk Crap Uninstaller 6.3 的引擎。你可以先检查卸载计划，再决定是否执行、清理哪些残留，以及是否从本地记录还原。

> **下载前请注意**　`main` 已包含本轮复审修复，版本号仍为 2.0.1。原有 [v2.0.1 Release](https://github.com/chuanchuan911/OpenUninstall/releases/tag/v2.0.1) 不包含这些修复。要试用修订版，请从 [GitHub Actions](https://github.com/chuanchuan911/OpenUninstall/actions/workflows/ci.yml?query=branch%3Amain) 选择对应提交的成功运行，在 Artifacts 中下载 `OpenUninstall-win-x64-portable`，再解压其中的 ZIP。测试包未签名，保留 14 天。也可以按下文从源码构建。

[复审结论](FINAL-WALKTHROUGH.md) · [安全边界](SECURITY.md) · [本地测试记录](TEST-REPORT.md)

## 启动与使用

在 Windows 10/11 x64 上准备 **.NET 8 Desktop Runtime（x64）**。桌面界面还需要 **Microsoft Edge WebView2 Runtime**。便携包依赖系统安装的共享运行时。请将整个包解压至可信的本地目录，保留辅助程序、DLL、`runtimes` 和 `wwwroot` 等文件，运行 `OpenUninstall.exe`。仅在确有需要时使用「提权」，更换账户会影响可见的应用和恢复记录。

1. **查找应用。** 在「应用」搜索名称、发布商或路径。点应用查看详情，勾选多项可建立队列。Shift 连选和「全选普通项」会跳过高危项和 Oculus。详情显示的证书主体未经文件签名验证。
2. **核对计划。** 选择「查看卸载计划」或「标准卸载」，逐项核对目标、命令、备份范围和权限。若显示「回收站接管」，先检查安装目录里的个人文件，点「开始卸载」就可能移走整个目录。初始设置优先请求静默卸载，实际方式以各项计划为准。高危项须单独确认，受保护项可能无法操作。
3. **检查结果。** 桌面版默认对符合条件的已卸载项扫描残留，清理要另行确认。「停止等待 / 跳过」不会终止已启动的卸载器。遇到超时、来源读取失败或结果不明，先核实程序状态。提示需要重启时，重启后再检查。
4. **复核残留。** 可在卸载结果中选择，或到「深度残留」按名称另扫。**整目录、整个注册表键和启动项须手选**。卸载后仅部分高置信文件和注册表值可能预选，按名称另扫不预选。先检查目录里的文档、存档和共享配置。存在受保护或未选的子候选项时，父项可能被拦截。
5. **需要还原时**，进入「恢复」，找到相应批次或注册表备份，点「预演」，检查冲突后再点「还原」并确认。还原仅覆盖记录中的项目。厂商卸载器删除的应用文件通常需要重新安装才能找回。

「设置」可切换四套主题、调整静默与扫描偏好、打开回收站、备份和日志目录。默认数据目录为 `%LOCALAPPDATA%\OpenUninstall`。移入批次回收站的文件仍占用空间，清除备份会影响恢复。卸载前请另行备份重要数据，详见 [安全与恢复说明](SECURITY.md)。

### 默认扫描范围

- 查询 Win32 卸载注册表、当前用户 Microsoft Store、Steam、Scoop、Chocolatey 和 Oculus 的本地信息。启动项作为关联信息或残留候选出现。Steam 通过客户端交互卸载，Oculus 仅供查看，请在 Meta Quest 官方客户端管理。
- 默认隐藏系统组件和更新条目。「应用」中的「系统组件」可显示已发现的相关条目。Windows 功能和更新的专用扫描器保持关闭。额外查找未注册便携软件需在「设置」开启。
- 可识别的来源受权限、辅助程序和本地安装布局影响。有来源读取不完整时，仍可查看已发现的应用，但会暂停相应来源的卸载、所有整目录回收和残留清理。请检查提示并刷新列表。列表缺项不能证明应用已卸载，扫描无结果也不能证明没有残留。

## 命令行

在解压目录打开 PowerShell。以下示例只查询或预演，`Example App` 代表要核对的完整应用名。扫描和预演仍可能生成缓存或日志。

```powershell
.\oucli.exe help
.\oucli.exe version
.\oucli.exe list --search "Example" --json
.\oucli.exe uninstall --target "Example App" --interactive --json
.\oucli.exe residue --target "Example App" --json | ConvertFrom-Json | Select-Object -ExpandProperty items
.\oucli.exe clean --target "Example App" --json
.\oucli.exe history --json | ConvertFrom-Json | Select-Object -ExpandProperty items
```

- `list --search` 匹配名称或发布商，`--verbose` 将扫描进度写到标准错误。`uninstall` 每次指定一个完整名称或 `--id`。同名时用 `list` 返回的唯一 ID，也可同时传名称和 ID 相互核对。默认请求静默，`--silent` 与 `--interactive` 互斥。高危目标另需 `--force-critical --interactive`，仍受计划限制。CLI 卸载后需单独扫描残留。
- `clean` 每次按名称重新扫描。省略 `--select` 时只取默认勾选且允许处理的项，本版按名称扫描默认选中零项。可重复传 `--select`，只采用本次扫描中唯一匹配且允许处理的文件、目录或注册表键。请原样使用结果中的 `path`，不支持通配符、相对路径、单独的注册表值或启动项。任何选择冲突都会阻止提交。
- `restore --in` 使用 `history` 返回的完整 `filePath`，仅接受当前回收站中的 `manifest.json` 或备份目录中的 `*.regbak.json`。预演真实位置时单独加 `--allow-real`，否则可能因目标在沙箱外而被拒绝。

```powershell
# 逐项粘贴前面已核对的路径，两条命令都不带 --apply
$path = Read-Host "residue 返回的完整 path"
.\oucli.exe clean --target "Example App" --select $path --json
$record = Read-Host "history 返回的完整 filePath"
.\oucli.exe restore --in $record --allow-real --json
```

**真实卸载、清理或还原都需同时传入 `--apply --allow-real`。** 仅加 `--apply` 会被拒绝。CLI 各次调用独立，执行时不会沿用上次预演的确认，务必重新核对参数。自动化脚本请同时检查退出码和 JSON 结果，特别留意 `pendingReboot`、失败或拦截的条目。

## 快速构建与验证

在 Windows x64 上准备 .NET 8 SDK、Node.js 24 和 pnpm 11.22.0，与仓库工作流配置对齐。从源码根目录执行下列命令，还原依赖可能需要联网。

```powershell
node tools/build.mjs
```

构建脚本生成 `dist/OpenUninstall/` 目录，包含 WPF + WebView2 桌面宿主、React 19 界面、CLI、共享引擎、三个辅助程序及相关依赖。默认跳过 Authenticode 签名。可选的本地签名仅针对 `OpenUninstall.exe` 和 `oucli.exe`。构建本身不会运行整套测试、生成发布 ZIP 或发布到 GitHub。

本地验包另需 PowerShell 7、Python 3 和 NSIS 3。下列命令会创建 ZIP、核对包内容和解压结果，并在解压副本上**真实安装、卸载测试夹具**，会写入当前用户的注册表及本地文件。请在独立测试环境运行。分项测试、工具配置和签名方式见源码中的 [贡献指南](CONTRIBUTING.md)。

```powershell
pwsh -File .github/scripts/Test-PortablePackage.ps1 -Local
```

## 开源协议与致谢

OpenUninstall 自有代码采用 [MIT License](LICENSE)。内置的 [BCUninstaller 6.3](https://github.com/Klocman/Bulk-Crap-Uninstaller) 衍生代码保留 [Apache License 2.0](third_party/bcu/Licence.txt)。修改说明及其他组件归属见 [NOTICE](NOTICE) 和 [THIRD_PARTY.md](THIRD_PARTY.md)。便携包根目录提供 `BCU-LICENSE.txt`，`notices/` 收录 19 份许可、声明及元数据材料。
