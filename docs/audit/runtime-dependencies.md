# OpenUninstall 2.0.1 运行时依赖复核

2026-12-26，Windows x64，.NET SDK 8.0.428，共享运行时 8.0.34。范围为根解决方案的五个程序入口、三个库和三个测试工程。对照组取自 `7561e2e` 上的共享工作区，已包含 Oculus 只读查询等并行修改。与 [早期审计](libraries.md) 的原始基线有差异。

## 复现与修改

| 旧行为和可复核证据 | 修改及结果 |
| --- | --- |
| `OpenUninstall.sln` 只有 Any CPU。指定 Debug x64 时 MSBuild 报 MSB4126。解决方案还显式构建 ObjectListView。 | 保留 Any CPU，补全 11 个工程的 Debug 和 Release x64 映射。移除 ObjectListView 项目、配置和嵌套映射，把 Host.Tests 和 ProviderAudit.Tests 加入 src 文件夹。 |
| 旧的 ProviderAudit.Tests 依赖图中六个 BCU 工程在 Debug 下各报一次 MSB3884。 | `third_party/bcu/source/Directory.Build.props` 仅在共享目录存在 `ExtendedDesignGuidelineRules.ruleset` 时引用它。保留 Debug 溢出检查和 SDK 分析器。由 SDK 按各项目设置选择桌面构建目标。 |
| `UninstallTools/Dialogs/StartupManagerWindow.Designer.cs` 创建 BrightIdeasSoftware 的 ObjectListView。旧 UninstallTools.dll 的 AssemblyRef 及 Core 清单均指向 ObjectListView。源代码标有 GPL-3.0-or-later，清单中的 6.3.0 来自 BCU。 | 在 UninstallTools.csproj 排除 Dialogs、Controls、相应设计器和窗体资源，移除项目引用。根解决方案、五份入口清单和产物均不再包含 ObjectListView。上游源码、声明及独立工程仍在仓库中。 |
| KlocTools 与 UninstallTools 直接引用 System.Windows.Forms。两个库的主程序集原有 19 和 5 项嵌入资源，包括旧窗口、编辑器和按钮图片。 | KlocTools.csproj 排除窗体、控件、快捷键、窗口跟踪及对应图片资源。通过 `OPENUNINSTALL_HEADLESS` 保留 BooleanTools 的本地化布尔文本、WindowsTools 的系统方法和 PremadeDialogs 的异常类型及跟踪输出。两库只剩 2 和 1 项主资源，仍分别有 22 个本地化卫星程序集。Core 取消直接启用 WinForms。 |
| 只读版 OculusHelper 已无服务控制的 AssemblyRef，项目仍要求 `System.ServiceProcess.ServiceController [8.*,9)`，解析到 8.0.1，并引入 EventLog。仍用 `Newtonsoft.Json 13.0.4` 的 `JsonConvert.DeserializeXNode`。模拟原共享目录时两个包的 DLL 都缺失。 | 删除这两个包引用。OculusManager 使用 .NET 8 的 System.Text.Json 直接读取四个顶层字段。OculusHelper 的 AssemblyRef 和 MemberRef 可见 System.Text.Json、EnumerateObject 和 GetRawText。该入口不再要求上述两个包或 EventLog。 |
| KlocTools、UninstallTools 的 System.Management 都使用 `[8.*,9)`。 | 两处使用精确约束 `[8.0.0]`，与原解析结果一致。根解决方案内的活动项目已无浮动 NuGet 引用。历史 BCU 项目未统一升级。本次未加入传递依赖锁文件。 |

Oculus 保留 4 MiB 清单限制、名称校验、路径范围和链接检查，保留字符串和数字版本、布尔及字符串核心标记、注释和尾随逗号。未知元数据不参与识别。无效 JSON、非对象根、重复的目标字段及目标字段含对象或数组时，按原有单项异常处理跳过该清单。存在歧义的非标准清单可能少报。没有添加卸载、服务或文件操作入口。

## 运行时解析

相同 DLL 文件名可能有不同实现。旧版把 Host 输出与三个 Helper 自身的文件放到一起时，Host 和 CLI 按 `runtimeTargets` 选取 Windows 实现，Steam 和 Oculus 的 `win-x64` 清单却在根目录查找同名文件。对比同一次构建的 SHA-256 如下。

| System.Management 8.0.0 相对路径 | SHA-256 |
| --- | --- |
| `System.Management.dll` | `C5F69A258FC609D42E6D50903E9B4449027F4D332FAA8DAEC04BDC3CB9286D4B` |
| `runtimes/win/lib/net8.0/System.Management.dll` | `B2D6E7E991DC9EF154B29F4966F04FD8ED4EBB2C1D1242EA1D5F3E90F8AE5143` |

三个 Helper 在 `Platform=x64` 时清除继承的 RuntimeIdentifier，使用与 Host、CLI 一致的框架依赖布局。实测 `PlatformTarget=x64`，SDK 选取 `DefaultAppHostRuntimeIdentifier=win-x64`。五个原生启动程序的 PE Machine 均为 Amd64，五份清单的目标均为 `.NETCoreApp,Version=v8.0`。打包时保留完整相对路径。这里验证的命令使用 `-p:Platform=x64`，额外传入全局 `-r win-x64` 会改变资产布局。

| Release 入口 | 共享框架 8.0 | 入口清单列出的 DLL 路径数 | 主要证据 |
| --- | --- | ---: | --- |
| OpenUninstall | NETCore、WindowsDesktop | 72 | Host 直接使用 WebView2.Core、Wpf 及 Core。WebView2 1.0.2903.40 还带 WinForms 适配器和三种架构的 Loader。仍需系统 WebView2 Runtime。 |
| oucli | NETCore、WindowsDesktop | 66 | 与 Host 共用 Core。Core 直接使用 UninstallTools、KlocTools 和 System.Drawing.Common。 |
| SteamHelper | NETCore、WindowsDesktop | 28 | SteamInstallation 调用 KlocTools 注册表扩展 GetStringSafe。 |
| OculusHelper | NETCore、WindowsDesktop | 28 | OculusManager 调用 KlocTools 的 PathTools.ResolveVolumeIdToPath，经 WMI 查询卷。 |
| StoreAppHelper | NETCore | 3 | AppManager 使用 Windows.Management.Deployment，清单含本体、Microsoft.Windows.SDK.NET 和 WinRT.Runtime。 |

按五份入口清单的 runtime、native、resources 和 runtimeTargets 逐项核对各自输出，包含卫星资源。合并后共 76 个 DLL 相对路径，65 个由多个入口共用，同一路径的 SHA-256 全部一致。另有以下依赖需区分。

- KlocTools 通过 `Microsoft.WindowsDesktop.App` 获得 System.Drawing.Common。Core 的 IconCacheService 和 UninstallTools 的应用图标仍使用该程序集。BCU 的五个程序集及 Core 均无 WinForms 直接引用。Host 的 WebView2 适配器仍依赖 WinForms。
- UninstallTools 的 Startup/Task 使用 TaskScheduler 2.12.2。Host 和 CLI 的清单保留 System.Diagnostics.EventLog 8.0.1。实测本机 .NET 解析到 WindowsDesktop 8.0.34 的 EventLog。Windows SDK 投影版本为 10.0.18362.56。
- UninstallTools 保留 Microsoft.VisualBasic 10.3.0 包声明，FileSystemJunk 的 FileIO 成员来自 Microsoft.VisualBasic.Core。Microsoft.Win32.Registry 5.0.0、System.CodeDom 8.0.0、System.Security.AccessControl 6.0.1 和 System.Security.Principal.Windows 5.0.0 等清单条目没有另外要求独立运行时 DLL。
- 测试进程仍经 Microsoft.NET.Test.Sdk 引入 Newtonsoft.Json 13.0.1。检查各入口自己的清单，避免用测试目录推断产品依赖。

## 验证边界

在 `out` 下用同一份源文件快照建立对照副本，仅叠加本专项修改。使用本机 NuGet 缓存作为还原源，禁用还原时联网审计。下面命令在独立副本内分别以 Debug 和 Release 执行。

```powershell
$config = 'Release'
dotnet build OpenUninstall.sln -c $config -p:Platform=x64 -m:1 -p:BuildInParallel=false -p:UseSharedCompilation=false -p:NuGetAudit=false --source "$env:USERPROFILE\.nuget\packages" --nologo
dotnet test src/OpenUninstall.ProviderAudit.Tests/OpenUninstall.ProviderAudit.Tests.csproj -c $config -p:Platform=x64 -m:1 -p:BuildInParallel=false --no-build --no-restore --filter "FullyQualifiedName~OpenUninstall.Tests.RuntimeDependencyTests|FullyQualifiedName~OpenUninstall.Tests.BcuProviderAuditTests.OculusHasNoRemovalImplementation"
```

- 对照组的 13 项程序集、依赖清单、启动程序和 Windows 资产检查中 6 项失败。分别涉及两个库的旧 UI 引用、Oculus 的程序集和清单以及 Steam 和 Oculus 的 Windows 资产选择。
- 修复后两种配置均为 11 个工程构建成功，零警告、零错误。每种配置均通过 21 项定向检查，含上述 13 项、7 项纯内存合成清单测试和原有的 Oculus 移除入口检查。
- 首次复制并行工作区时，Fingerprint 已引用尚未同步的 ManifestEntry.PayloadHash，导致 Core 编译失败。待两处改动齐备，另取一份干净副本重跑 Release x64，11 个工程零警告、零错误，21 项通过，五个入口的路径数、共享 DLL 哈希比对和运行时解析结果一致。
- 用 PEReader 读取程序集引用、成员引用、嵌入资源和启动程序架构。另在临时目录按共享布局复制 DLL 与入口清单，用 `dotnet exec --runtimeconfig <入口>.runtimeconfig.json --depsfile <入口>.deps.json DependencyProbe.dll` 运行独立的只读探针。该探针读取 `AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")` 并验证目标路径存在。调整后 Host、CLI、Steam 和 Oculus 都选取上述 Windows 版 System.Management。未运行产品入口或实际 WMI 查询。
- 本轮没有执行全套测试、E2E、真实安装清单查询、卸载、服务控制、签名、打包或发布。结果覆盖本地构建和模拟共享目录的依赖选择。最终发行目录和压缩包仍需在整合时按各自内容核验。
