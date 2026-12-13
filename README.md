# OpenUninstall v2

[![CI](https://github.com/chuanchuan911/OpenUninstall/actions/workflows/ci.yml/badge.svg)](https://github.com/chuanchuan911/OpenUninstall/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![BCU Engine: Apache-2.0](https://img.shields.io/badge/Engine-BCUninstaller%206.3%20(Apache--2.0)-green.svg)](third_party/bcu/Licence.txt)
[![Platform: Windows x64](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6.svg)](#快速构建与验证)

**一款现代、极速且以防误删/防蓝屏为第一原则的 Windows 批量卸载与深度残留清理工具。**
底层复用成熟的开源卸载内核 **Bulk Crap Uninstaller (BCUninstaller v6.3, Apache-2.0)**，在其之上构建了 **OpenUninstall 纵深安全闸门（Fail-Closed `SafetyGate`）**、**全类型无损注册表备份与批次回收站一键回滚引擎**，以及 **C# .NET 8 WPF + WebView2 + React 19 多主题现代桌面界面**。

> **Modern, fast, safety-first Windows bulk uninstaller & leftover cleaner.**
> Powered by vendored **Bulk Crap Uninstaller v6.3 (Apache-2.0)** for multi-source discovery & deep residue scanning, wrapped in a Fail-Closed anti-BSOD `SafetyGate`, lossless registry snapshots + manifest-backed rollback trash, Win32 Job Object process-tree tracking, and a minimalist multi-theme WebView2 desktop UI.

---

## 核心特性

### 1. 强力多源引擎 + 极速冷启动
- **全来源程序识别**：覆盖 Win32 注册表（MSI / WiX Burn / NSIS / Inno Setup / Squirrel / InstallShield）、Microsoft Store (UWP / MSIX)、Steam、Scoop、Chocolatey、Oculus 及开机启动项。
- **热路径性能优化**：对 BCU 扫描管线进行有界 NSIS 头尾二进制特征检测、并行商店与工厂扫描、防重解析点有界目录体积估算，并与 WebView2 初始化并行预热，260+ 程序冷启动扫描压缩至数秒级。
- **Win32 Job Object + UAC 跨提权进程树追踪**：解决 NSIS (`Au_.exe`) / Inno Setup (`_isetup`) 父进程提前退出导致的残留误扫竞态；自动忽略卸载器弹出的浏览器反馈页；遇到 `ERROR_ELEVATION_REQUIRED (740)` 自动回退 UAC 并结合进程创建时间戳追踪子孙进程树（防 PID 复用挂死）。

### 2. Fail-Closed 纵深防误删 / 防蓝屏体系
- **核心红线永久拒绝（`SafetyGate`）**：
  - **防蓝屏与系统损坏**：永久阻断 Windows 服务（`ServiceEntry` / `HKLM\SYSTEM`）、内核驱动文件（`.sys`）及包含 `.sys` 的目录、系统引导/EFI/分页文件、`Windows` / `Program Files` / `WindowsApps` / `Windows Defender` / `EdgeWebView` / `Package Cache`、以及任意用户（含 `Default` 与跨账户提权场景下其他用户）受保护容器与重定向 `SpecialFolder`。
  - **防注册表破坏**：永久阻断 `SAM`/`SECURITY`/`SYSTEM`/`HARDWARE`/`BCD`、MSI 数据库（`Installer` / `Classes\Installer`）、COM `Interface` / `ShellEx` / `PersistentHandler`、可执行关联子树（`exefile`/`.exe`/`lnkfile`/`batfile`/`msifile` 等）、Explorer 右键菜单容器（`*\shell`、`Directory\shell`、`Directory\Background\shell` 等）、一级硬件/系统厂商共享根键，并严格对齐 32/64 位 `Wow6432Node` 与 `HKEY_USERS\<SID>` 别名。
  - **防符号链接与命名空间逃逸**：拒绝 `\\.\` / `\??\` / UNC / ADS / 相对路径 / 8.3 短名与尾随点号绕过；支持 >260 字符扩展路径，逐跳解析多跳 NTFS 联接点与重解析点，对循环链接、悬空 `Volume{GUID}` / `GLOBALROOT` 目标及无权限枚举目录严格 Fail-Closed。
  - **高危组件与危险命令行护栏**：自动识别硬件驱动、系统隐藏组件（`SystemComponent` / `Windows\SystemApps`）与核心运行库，强制禁用静默卸载并要求显式确认；彻底接管 `SimpleDelete` 与含删除/编码混淆的 `cmd.exe`/`powershell.exe` 命令，改走安全可回滚回收站。
- **全类型无损注册表快照（`.regbak.json`）**：卸载与清理前自动完整保存 `REG_SZ` / `REG_EXPAND_SZ` / `REG_MULTI_SZ` / 无符号 `DWORD` / `QWORD` / `REG_BINARY` / `REG_NONE`、空默认值与 32/64 位视图；遇未知类型或无权限子项 Fail-Closed 中止删除。
- **独立批次回收站与无覆写回滚（`manifest.json`）**：
  - 同盘原子移动优先，同盘遇文件锁定直接中止、绝不退化为复制+半毁目录；仅真实跨卷才启用无跟随复制+清理。
  - 在「恢复中心」支持先预演校验（Dry-Run）再一键还原，自动检测目标路径冲突，绝不覆写重装后新产生的文件。

### 3. 现代极简双栏桌面界面
- **顶部胶囊分段导航 + 宽阔双栏主从工作台**：单选展示应用详情、数字签名验证态（Authenticode）、安装位置（Win32 `SHOpenFolderAndSelectItems` 精准定位，兼容空格/逗号/中文路径）与注册表/静默命令一键复制；多选（支持 `Shift` 范围选择）平滑切换为批量卸载舞台。
- **4 套专业低疲劳主题**（实时同步 Windows 11 原生 DWM 深浅标题栏与圆角）：
  - **墨玉黑曜** (`Obsidian`)
  - **素纸暖白** (`Paper`)
  - **北欧雾蓝** (`Nordic`)
  - **松烟黛绿** (`Forest`)

---

## 目录结构

```text
src/
  OpenUninstall.Core/     # 核心编排、SafetyGate、JobProcessRunner、RegBackupService、RollbackTrashService、IconCacheService
  OpenUninstall.Host/     # .NET 8 WPF + WebView2 无边框单进程宿主、虚拟主机图标流式缓存与 JSON-RPC 桥
  OpenUninstall.Cli/      # 命令行工具 oucli.exe（默认 Dry-Run，需显式 --apply --allow-real）
  OpenUninstall.Tests/    # xUnit 核心与红队安全回归测试套件（31 项测试）
web/                      # React 19 + TypeScript + Tailwind CSS v4 多主题桌面前端
third_party/bcu/          # 完整内置的 Bulk Crap Uninstaller v6.3 (Apache-2.0) 源码与合规修改标注
tools/
  build.mjs               # 一键全量构建与便携版打包脚本（支持 OU_SIGN_THUMBPRINT 可选签名）
  test-e2e.mjs            # 真实 Unicode NSIS 两轮端到端闭环验证脚本
  fixture-nsis/           # E2E 测试用 NSIS 夹具脚本
.github/workflows/        # GitHub Actions CI 自动构建测试与 Tag 自动发布工作流
```

---

## 快速构建与验证

环境要求：Windows 10/11 x64、`.NET 8 SDK`、`Node.js 22+`、`pnpm 11+`（可选：NSIS `makensis.exe` 用于运行端到端测试）。

```powershell
# 1. 一键全量构建（BCU Helpers + React 前端 + Host/CLI）并输出便携包至 dist/OpenUninstall
node tools/build.mjs

# （可选）使用本地代码签名证书 SHA-1 指纹对便携包签名
# $env:OU_SIGN_THUMBPRINT = "<YOUR_CERT_SHA1>"; node tools/build.mjs

# 2. 运行全部核心与安全红队单元测试（31/31）
dotnet test src/OpenUninstall.Tests/OpenUninstall.Tests.csproj -c Release -p:Platform=x64

# 3. 运行真实 NSIS 两轮端到端闭环验证（安装 → 识别 → 拦截 → 备份 → JobObject 静默卸载 → 扫残留 → 回收站 → 无损回滚）
node tools/test-e2e.mjs

# 4. 启动现代桌面版
.\dist\OpenUninstall\OpenUninstall.exe
```

### CLI 用法示例 (`oucli.exe`)

```powershell
# 列出已安装程序（支持 JSON 输出）
.\dist\OpenUninstall\oucli.exe list --search "Example" --json

# 预演卸载（默认 Dry-Run，不会产生任何修改）
.\dist\OpenUninstall\oucli.exe uninstall --target "Example App"

# 执行真实静默卸载（必须显式 --apply --allow-real）
.\dist\OpenUninstall\oucli.exe uninstall --target "Example App" --apply --allow-real --silent

# 扫描残留与回滚恢复
.\dist\OpenUninstall\oucli.exe residue --target "Example App"
.\dist\OpenUninstall\oucli.exe history
.\dist\OpenUninstall\oucli.exe restore --in "<manifest.json 或 *.regbak.json>" --apply --allow-real
```

---

## 安全与参与贡献

- 安全架构、红队防御边界与漏洞反馈流程请见 [SECURITY.md](SECURITY.md)。
- 本地开发、测试规范与第三方内核修改约定请见 [CONTRIBUTING.md](CONTRIBUTING.md)。

## 开源协议与致谢

- OpenUninstall 自有代码采用 [MIT License](LICENSE) 开源。
- 内置的 **Bulk Crap Uninstaller (BCUninstaller v6.3)**（位于 `third_party/bcu/`）遵循其原有 [Apache License 2.0](third_party/bcu/Licence.txt)，全部二次修改声明与第三方组件清单详见 [NOTICE](NOTICE) 与 [THIRD_PARTY.md](THIRD_PARTY.md)。
