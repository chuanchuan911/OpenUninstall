# 参与 OpenUninstall 开发

当前工作区沿用 2.0.1 版本号。报告问题时请附上所用的提交号或 GitHub Actions 运行链接，以便区分修订版和既有的 Release。请在 Windows 10/11 x64 上从仓库根目录运行以下 PowerShell 命令。本文列出复现步骤，实际结果以对应源码和产物的运行记录为准。

## 工具与构建

- 参照 [Windows 验证工作流](.github/actions/verify-windows/action.yml)，使用 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)、[Node.js 24](https://nodejs.org/) 和 [pnpm 11.22.0](https://pnpm.io/)。安装了多个 SDK 时先核对 `dotnet --version`。桌面运行需 x64 .NET 8 Desktop Runtime 和 Microsoft Edge WebView2 Runtime。
- 验包另需 PowerShell 7、命令名为 `python` 的 Python 3 和 [NSIS 3](https://nsis.sourceforge.io/)。若编译器不在默认的 `Program Files (x86)\NSIS` 目录，设置 `NSIS_EXE` 指向 `makensis.exe` 的完整路径。纯构建无需 NSIS。
- 首次构建可能需联网还原 NuGet 和 pnpm 依赖。使用独立测试账户或虚拟机，退出正在使用输出目录的程序，避免并行运行其他卸载、清理或恢复任务。

```powershell
node tools/build.mjs
```

[构建脚本](tools/build.mjs) 编译 Store、Steam、Oculus 辅助程序，在 `web/` 中执行 `pnpm install --frozen-lockfile` 和 `pnpm build`，再构建 WPF 宿主及 CLI。脚本根据五个入口的依赖清单整理 DLL、语言资源和平台文件，复制网页资源、根文档及 `third_party/notices/` 中的 19 份材料。输出为 `dist/OpenUninstall/`，替换前的有效旧目录会移至 `out/`。`--candidate` 改为输出到 `out/OpenUninstall-candidate/`，下面的验包命令固定读取 `dist/OpenUninstall/`。

默认跳过本项目签名。若有可用的本地代码签名证书及 Windows SDK 的 x64 SignTool，可设置 `OU_SIGN_THUMBPRINT` 为证书的 SHA-1 指纹，并确保未设置 `OU_NO_SIGN`。脚本用 SHA-256 签署 `OpenUninstall.exe` 和 `oucli.exe`，未覆盖 DLL、辅助程序和 ZIP。请求签名时缺工具或签名失败会中断构建。

## 分项验证

先完成上述构建。部分 .NET 测试会读取当前安装清单、启动进程、创建临时文件与 HKCU 测试键或占用应用互斥锁。以下命令与 CI 的主要测试入口对应，请逐步检查退出状态。

```powershell
pnpm --dir web test
dotnet test src/OpenUninstall.Tests/OpenUninstall.Tests.csproj -c Release -p:Platform=x64 -m:1 --nologo -- RunConfiguration.TreatNoTestsAsError=true
dotnet test src/OpenUninstall.Host.Tests/OpenUninstall.Host.Tests.csproj -c Release -p:Platform=x64 -m:1 --nologo -- RunConfiguration.TreatNoTestsAsError=true
dotnet test src/OpenUninstall.ProviderAudit.Tests/OpenUninstall.ProviderAudit.Tests.csproj -c Release -p:Platform=x64 -m:1 --nologo -- RunConfiguration.TreatNoTestsAsError=true
```

- `pnpm --dir web bench` 用合成列表测量前端交互，结果不能代表实际系统扫描或桌面冷启动。
- `python -B .github/scripts/check-ci.py` 可单独静态检查工作流，另需 PyYAML、PowerShell 7 和 Node.js。它不执行 Actions 作业。
- `python -B tools/verify-portable.py --package dist/OpenUninstall` 可单独检查当前目录中的包结构、依赖、版本、图标及许可材料，不运行产品。修改随包文档后请重新构建，验证器会与当前检出逐字节比较。

## 本地验包与真实夹具

**验包会运行解压后的 CLI，真实安装、卸载 NSIS 测试程序并清理和还原测试数据。** 夹具使用随机标识的 HKCU 键、用户本地目录和独立的引擎数据路径。它仍会读取本机应用清单，部分写入位于测试数据根目录外。请在隔离环境运行。

```powershell
pwsh -File .github/scripts/Test-PortablePackage.ps1 -Local
```

[验包脚本](.github/scripts/Test-PortablePackage.ps1) 检查默认构建目录并运行 Python 验证器的回归测试，创建 ZIP 后校验目录和压缩包，解压后逐文件比对哈希，再对解压副本运行 [NSIS 端到端夹具](tools/test-e2e.mjs)，最后复核 ZIP 摘要。`out/accept-*/` 保留本地证据，包含 ZIP、解压副本、`package-check.json` 和 `e2e.log` 等。单独运行 `node tools/test-e2e.mjs` 默认使用原构建目录，不能验证 ZIP 往返。运行后的目录可能新增日志，请避免直接打包。

[CI](.github/workflows/ci.yml) 对 main、master 的推送和面向这些分支的拉取请求运行共享验证流程。[发布工作流](.github/workflows/release.yml) 由 `v*` 标签推送触发。两者构建时均设置 `OU_NO_SIGN=1`。发布作业需等待验证成功，再下载同一 ZIP、核对 SHA-256，按标签重命名并发布 ZIP 与 `SHA256SUMS.txt`。本地 `-Local` 不上传工件，也不验证云端运行器、权限和发布流程。

## 调试桌面界面

先完成构建，关闭其他桌面实例。在两个普通权限的 PowerShell 窗口中分别执行。仅连接自己启动的开发服务，确认端口与 `OU_DEV_URL` 一致。

```powershell
# 窗口一
pnpm --dir web dev --host 127.0.0.1 --port 5173 --strictPort
```

```powershell
# 窗口二
$env:OU_DEV_URL = "http://127.0.0.1:5173"
dotnet run --project src/OpenUninstall.Host/OpenUninstall.Host.csproj -c Debug -p:Platform=x64
```

只有非提权且非自动化的 Debug 宿主接受回环开发源。开发页可读取应用和恢复列表，卸载、残留扫描、清理和还原调用受限。Release、提权及自动化模式忽略该变量，改用包内页面。需要测试写入时请使用隔离夹具。

## 提交前

1. 涉及路径、命令、来源、备份与恢复的改动，应对身份不明、读取失败、冲突和部分成功补充相应项目的回归测试。不要用个人软件或真实用户数据作写入样本。提交说明请列出运行环境、验证范围、失败和未验证项。
2. 检查 Release x64 和前端类型检查、构建的错误及警告。前端测试单独运行，`pnpm build` 只执行 `tsc -b` 和 `vite build`。
3. 优先将集成逻辑放在 `src/OpenUninstall.*`。修改 `third_party/bcu/` 时保留原归属，在改动文件显著标注修改，更新 [NOTICE](NOTICE)。增删依赖时同步核对 [THIRD_PARTY.md](THIRD_PARTY.md)、[随包材料](third_party/notices/)、构建脚本和验证器。
4. 不提交 `dist/`、`out/`、本机绝对路径、应用清单、原始截图、备份、日志或签名证书信息。漏洞请按 [安全说明](SECURITY.md) 私下报告。
