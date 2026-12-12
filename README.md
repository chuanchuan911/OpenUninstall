# OpenUninstall v2

**基于 Bulk Crap Uninstaller (BCUninstaller v6.3, Apache-2.0) 深度卸载与残留扫描内核，叠加 OpenUninstall 四重安全回滚引擎与现代多主题 WebView2 桌面界面的 Windows 高速批量卸载工具。**

---

## 核心亮点

- **强力多源内核（BCUninstaller v6.3）**：原生识别 Win32 注册表（MSI / NSIS / Inno / Squirrel / InstallShield）、Microsoft Store (UWP/MSIX)、Steam、Scoop、Chocolatey、Oculus 与开机启动项，并调用 BCU 多引擎 `JunkManager` 深度清扫 AppData、ProgramData、注册表软件键与快捷方式残留。
- **极速启动与批量清理**：
  - 针对 BCU 扫描热路径进行了精准优化（NSIS 头部/尾部有界二进制特征检测、并行商店/启动项扫描、防重解析点有界体积估算、启动期预热与 WebView2 初始化并行重叠），冷启动 260+ 程序全量扫描从 68 秒压缩至 ~3.5 秒。
  - 支持 **多选批量极速静默卸载**（Shift 连续选择 + 底部悬浮操作栏），基于 Win32 **Job Object** 精准等待整棵子进程树退出（彻底解决 NSIS `Au_.exe` 等自删子进程脱钩问题）。
- **四重防误删安全护栏**：
  1. **三态 `SafetyGate`**：强制路径规范化与段边界校验，拦截磁盘根目录、Windows / Program Files / System32 / Users 根容器及核心系统注册表枝；CLI 默认 Dry-Run，需显式 `--apply --allow-real`。
  2. **拒绝跟随 NTFS 符号链接/联接点**：遍历与清理目录时绝不穿透 Junction/Symlink 误删外部数据。
  3. **卸载前全类型无损注册表快照（`.regbak.json`）**：完整保留 `REG_SZ` / `REG_EXPAND_SZ` / `REG_MULTI_SZ` / 无符号 `REG_DWORD` / `REG_QWORD` / `REG_BINARY`。
  4. **独立批次回收站与一键回滚（`manifest.json`）**：所有残留清理均移入带清单的独立批次目录，在「恢复中心」支持先预演校验（Dry-Run）再一键完整还原。
- **现代多主题桌面壳（C# .NET 8 WPF + WebView2 + React 19 + Tailwind CSS）**：
  - 内置 **4 套无紫高质感专业配色**，支持标题栏与设置页即时切换并同步 Windows 11 原生 DWM 深浅标题栏边框：
    - **曜石蓝** (`Fluent Slate`)
    - **翡翠净域** (`Emerald Clean`)
    - **极简暗墨** (`Monochrome Studio`)
    - **瓷白清透** (`Ceramic Light`)
  - 虚拟滚动 60fps 列表、按需 48×48 原生高清图标流式缓存、右侧程序检查器（按需提取 Authenticode 数字签名、一键定位目录、一键复制注册表路径与静默卸载命令）。

---

## 目录结构

```text
src/
  OpenUninstall.Core/     # 核心编排、SafetyGate、JobProcessRunner、RegBackupService、RollbackTrashService、IconCacheService
  OpenUninstall.Host/     # WPF (.NET 8) + WebView2 无边框单进程宿主、虚拟主机图标拦截与 JSON-RPC 桥
  OpenUninstall.Cli/      # 命令行工具 oucli.exe（供自动化、脚本与 E2E 测试调用）
  OpenUninstall.Tests/    # xUnit 核心单元测试
web/                      # React 19 + TypeScript + Tailwind CSS v4 现代多主题前端
third_party/bcu/          # 完整内置的 Bulk Crap Uninstaller v6.3 (Apache-2.0) 源码与修改说明
tools/
  build.mjs               # 一键全量构建与便携版打包脚本（支持本地自签名）
  test-e2e.mjs            # 真实 Unicode NSIS 端到端两轮闭环验证脚本
  fixture-nsis/           # E2E 测试用 NSIS 夹具脚本
```

---

## 快速构建与验证

依赖环境：`.NET 8 SDK`、`Node.js 22+`、`pnpm`（可选：NSIS `makensis.exe` 用于 E2E 测试）。

```powershell
# 1. 一键全量构建（BCU Helpers + 前端 + Core/Host/CLI）并输出便携包到 dist/
node tools/build.mjs

# 2. 运行核心单元测试（5/5）
dotnet test src/OpenUninstall.Tests/OpenUninstall.Tests.csproj -c Release -p:Platform=x64

# 3. 运行真实 NSIS 两轮端到端闭环验证（检测 → 备份 → JobObject 卸载 → BCU 扫残留 → 批次回收站 → 逐字节无损回滚）
node tools/test-e2e.mjs

# 4. 启动现代桌面版
.\dist\OpenUninstall\OpenUninstall.exe
```

## 开源协议

- OpenUninstall 自有代码采用 [MIT License](LICENSE) 开源。
- 内置的 Bulk Crap Uninstaller (`third_party/bcu`) 遵循其原有 [Apache-2.0 协议](third_party/bcu/Licence.txt)，所有修改记录与声明详见 [NOTICE](NOTICE) 与 [THIRD_PARTY.md](THIRD_PARTY.md)。
