# 第三方归属和随包材料复核

2026-12-26，基线 `7561e2e2cd6e4c2056752a844a55580610d91ecc`。本次只读取工作区、现有 x64 候选包和本地依赖缓存。未联网获取许可，未运行构建、测试、产品入口或发布流程。以下记录描述核对时的材料和缺口，不构成法律意见或再分发许可保证。

## BCU 修改范围

以 `git diff --name-status 7561e2e -- third_party/bcu/` 和 `git ls-files --others --exclude-standard -- third_party/bcu/` 为准，对照[平台与卸载](bcu-providers.md)、[残留扫描器](bcu-scanners.md)、[共享库](libraries.md)和[运行时依赖](runtime-dependencies.md)。[根 NOTICE](../../NOTICE) 保留 OpenUninstall 和 Marcin Szeniak (Klocman) 及贡献者的归属，分组逐一列明路径。上游版本 6.3 来自项目属性，`2e53fc13` 沿用基线归属表的记录，未独立与上游仓库比对。

| 相对 `third_party/bcu/source/` 的范围 | 已修改 | 新增 | 内容 |
| --- | ---: | ---: | --- |
| Directory.Build.props | 1 | 0 | SDK 构建目标和可选规则集 |
| KlocTools | 6 | 0 | 精简界面依赖、文件路径边界和 PE 头读取 |
| UninstallTools | 61 | 1 | 排除旧界面、发现与缓存、启动项、卸载分派、残留归属和置信判定 |
| OculusHelper | 3 | 0 | 仅读清单、移除服务控制和外部 JSON 依赖 |
| SteamHelper | 6 | 0 | 校验库和应用身份、交互卸载和超时 |
| StoreAppHelper | 3 | 0 | 当前用户包查询、保护复核和错误处理 |

**缺少修改头的文件为 0。** 80 个修改文件都能在前 12 行读到 `Modified by OpenUninstall (2026)`，其中 74 份 C#、5 份项目文件和 1 份 props。新增的 `UninstallTools/Junk/JunkPath.cs` 标为 `Added by OpenUninstall (2026)`。这 81 份文件都有 Apache 版本或 SPDX 标记。没有发现差异删除原有版权行。旧文件 `KlocTools/Forms/Tools/PremadeDialogs.cs` 在已有修改头下一行补充了无界面构建说明。

另有 6 份保留的历史改动，其中 `app.manifest` 在执行级别处标记，其余为 `HelperTools/LogWriter.cs`、`UninstallTools/Factory/FactoryThreadedHelpers.cs`、`UninstallTools/Factory/InfoAdders/MsiInfoAdder.cs`、`UninstallTools/Factory/InfoAdders/UninstallerTypeAdder.cs` 和 `UninstallTools/Junk/Containers/StartupJunkNode.cs`。检索 `Modified by OpenUninstall` 和 `Added by OpenUninstall` 得到的 87 个路径与根 NOTICE 清单一致。这只覆盖本地有据可查的改动。

## 从候选包反查来源

读取 `out/OpenUninstall-candidate/` 中 OpenUninstall、oucli、SteamHelper、OculusHelper、StoreAppHelper 的五份入口清单。只统计目标框架下实际有 runtime、runtimeTargets、native 或 resources 文件的项，并核对目录。该快照共有 76 个 DLL 路径，其中 24 个来自下表的 NuGet 包。每个文件的 SHA-256 都与对应版本本地缓存中的文件匹配。

| NuGet 包和版本 | DLL 数 | 证据与材料 |
| --- | ---: | --- |
| Microsoft.Web.WebView2 1.0.2903.40 | 6 | Core、Wpf、WinForms 和三种架构的 Loader。保留包内 LICENSE.txt、NOTICE.txt，后者含 ANTLR 和 StringTemplate 声明。浏览器 Runtime 单独安装。 |
| TaskScheduler 2.12.2 | 12 | `lib/net8.0-windows7.0/` 下的 Microsoft.Win32.TaskScheduler 和 11 个语言资源。原始 nuspec 标 David Hall、Copyright © 2002-2025、MIT 及许可 URL。 |
| Microsoft.Windows.SDK.NET.Ref 10.0.18362.56 | 2 | 原始 nuspec 和 `data/RuntimeList.xml` 分别记录条款链接和两个运行文件。Microsoft.Windows.SDK.NET 与 WinRT.Runtime 的程序集版本为 10.0.18362.38 和 2.2.0.0。 |
| System.Management 8.0.0 | 2 | 根目录与 `runtimes/win/lib/net8.0/`，保留 LICENSE.TXT 和 THIRD-PARTY-NOTICES.TXT。 |
| System.Diagnostics.EventLog 8.0.1 | 2 | 同样包含两个路径。两包的 MIT 正文相同，第三方声明内容有差异，分别保存。 |

另有 8 个项目主程序集和两组各 22 个 BCU 本地化资源。用 PEReader 读取五个 BCU 程序集的 AssemblyRef 和嵌入式 Portable PDB 文档表，排除 obj 生成文件。KlocTools、UninstallTools、SteamHelper、OculusHelper、StoreAppHelper 分别记录 64、126、10、8、8 个源文件，每组都含 `GlobalAssemblyInfo.cs` 和 `HelperTools.projitems` 引入的 4 个文件。合并去重得 196 个路径，记录的源文件哈希均与核对时工作区一致，覆盖此次 75 个变动或新增的 C# 文件。此检查说明编译输入，未判断每个方法都会运行。

旧版[共享库记录](libraries.md)中的 ObjectListView 已从当前解决方案、UninstallTools 项目引用和旧窗体编译项排除。五个 BCU 程序集均无该 AssemblyRef，五份入口清单和候选包也均未发现它。OculusHelper 已用 System.Text.Json，候选包未包含 Newtonsoft.Json 或 System.ServiceProcess.ServiceController。Microsoft.VisualBasic 10.3.0、Microsoft.Win32.Registry 5.0.0、System.CodeDom 8.0.0、System.Security.AccessControl 6.0.1 和 System.Security.Principal.Windows 5.0.0 只出现在解析图中，没有单独交付这些包的 DLL。

## 许可文件来源

[第三方清单](../../THIRD_PARTY.md)逐项列明[随包材料](../../third_party/notices/)的文件名。共 19 个平铺的 `.txt` 文件，核对时使用下列来源。

- 1 份 BCU 上游 NOTICE 原文来自 `third_party/bcu/NOTICE`。已有打包步骤将 `third_party/bcu/Licence.txt` 另存为包根的 `BCU-LICENSE.txt`。
- 9 份 NuGet 材料来自上表 5 个版本的本地包目录。对照相应 `.nupkg` 的压缩条目和工作区副本逐个计算 SHA-256，内容一致。两个 nuspec 和 RuntimeList 是原始 XML 元数据，仅更改文件名。
- 8 份 Web 材料来自 pnpm 安装的包根目录。读取 [pnpm-lock.yaml](../../web/pnpm-lock.yaml) 的解析版本和 integrity，核对本机 pnpm v11 只读索引、内容寻址文件、实际包的 package.json 和副本。React 和 React DOM 19.3.1、scheduler 0.28.0、@tanstack/react-virtual 3.14.34、@tanstack/virtual-core 3.20.0、lucide-react 0.511.0、tailwindcss 4.3.5 使用 LICENSE，Vite 6.4.6 使用完整 LICENSE.md。保留同文的独立包文件。候选 CSS 带 Tailwind 版本标记，JS 开头包含与本地 Vite 插件对应的 modulepreload 补丁。Vite 原文内还列有构建工具自身的依赖，不能由此推断它们全部进入应用。
- 1 份 `MIT-terms.txt` 逐字摘自[项目 LICENSE](../../LICENSE)中从 “Permission is hereby granted” 至 “SOFTWARE.” 的授权、条件和免责条款。与本地 React 的相应段落一致。根 NOTICE 和第三方清单分别给出 TaskScheduler、Feather 的署名。摘录未加入其他项目的版权行，也未标为两者的上游许可原件。

保留了上游 WebView2 和 Vite 许可原文中的行尾空格。若对新增文件执行空白检查，这两份副本会产生提示。核对原文时可直接比较源包和副本，不要用自动格式化器重写许可文件。

## 最终本地包复核

首轮表格采用当时的候选快照。最终相对基线的 BCU 变更涉及 87 个路径，包括 79 份 C#、5 份工程、2 份 RESX 和 1 份 props。逐项核对 Apache-2.0 变更标注、OpenUninstall 标识和根 NOTICE 中的路径。补全了启动项、XML 序列化、清单诊断和资源改动等记录。打包链和 CI 已接入下文第 5 点的核验，19 份材料逐字节比对，见[验包证据](evidence/package.json)。前四点的授权来源边界仍保留。

## 仍需区分的边界

1. TaskScheduler 包仅有 MIT 表达式和 URL。Lucide 的 ISC 原文明确注明 Cole Bemis 2013-2022 的 Feather 部分适用 MIT，未另附 Feather 的独立 MIT 文件。Windows SDK 包仅给出[许可 URL](https://aka.ms/WinSDKLicenseURL)及 `requireLicenseAcceptance=true`。未从其他版本移用许可。本地另一个 Microsoft.Windows.CsWinRT 2.3.1 包的 DLL 与候选包哈希不同。SDK 和 WinRT 的适用条款与分发范围仍需单独核实。
2. 五个入口使用 x64 .NET apphost，依赖外部共享框架。现有 8.0.34 apphost 目录未见单独条款。未用另一版本的 apphost NuGet 包或多版本共享安装根目录中的材料替代它。若改为自包含或捆绑 WebView2 Runtime，应按实际产物重新盘点。
3. 本次补记编译中的 pinvoke.net、NABU、adontz、Siderite、Simon Mourier、其他 Stack Overflow 答案、参数解析器、CodeProject、dotnet/pinvoke 及 BCU 译者。引用链接只能证明本地记录的出处。片段的单独许可及两个 Helper 图标的授权未由本地材料完全说明。
4. 仓库仍保留 Phillip Piper 的 ObjectListView（GPL-3.0-or-later）、Teoman Soygul 等人的 NBug（MIT）、PortableSettingsProvider（CPOL 1.02）、ScriptHelper 中的 Beer-Ware 声明、SimpleTreeMap 的引用以及 voidtools 的 es.exe 等。源码交付与便携包应分开核对，尤其仓库中未找到 ObjectListView 的独立 GPL 正文或另行许可证明。没有将这些历史组件统一归为 Apache-2.0。
5. 本次读取的候选包生成于许可目录整合前，仅用于核实程序和资源。打包与 CI 需同步允许并检查 `notices/` 下的 19 份文件，逐项与源目录比对，并复核包根文档及 ZIP 解压结果。Git 的换行转换可能影响跨检出的文件哈希。若后续改变锁文件、SDK、编译项或 BCU 源文件，应以最终快照复核。

## 最终随包逐文件对照

下面的路径相对仓库根目录。19 份 `third_party/notices/` 文本逐文件对照最终 ZIP 的 `notices/` 同名项，字节相同。上游原文件另核来源。此表确认内容对应关系，不能替代权利人的授权证明。

| 文件 | 对照对象和结果 |
| --- | --- |
| `third_party/bcu/Licence.txt` | 包根 BCU-LICENSE.txt，字节一致 |
| `third_party/bcu/NOTICE`、`third_party/notices/BCU-NOTICE.txt` | 保留 BCU 的上游说明，来源、副本和压缩包文本一致 |
| `third_party/notices/MIT-terms.txt` | 上述项目 MIT 通用条款摘录，署名另列 |
| `third_party/notices/Microsoft.Web.WebView2-LICENSE.txt`、`third_party/notices/Microsoft.Web.WebView2-NOTICE.txt` | WebView2 1.0.2903.40 的两份材料，浏览器运行时另装 |
| `third_party/notices/Microsoft.Windows.SDK.NET.Ref.RuntimeList.txt`、`third_party/notices/Microsoft.Windows.SDK.NET.Ref.nuspec.txt` | 10.0.18362.56 原始运行清单和包元数据，条款由包内链接指向 |
| `third_party/notices/System.Diagnostics.EventLog-LICENSE.txt`、`third_party/notices/System.Diagnostics.EventLog-THIRD-PARTY-NOTICES.txt` | EventLog 8.0.1 原包文本，保留其独立声明 |
| `third_party/notices/System.Management-LICENSE.txt`、`third_party/notices/System.Management-THIRD-PARTY-NOTICES.txt` | Management 8.0.0 原包文本，未用 EventLog 的第三方声明替代 |
| `third_party/notices/TaskScheduler.nuspec.txt` | 2.12.2 包元数据、署名和 MIT 许可引用 |
| `third_party/notices/lucide-react-LICENSE.txt` | 0.511.0 ISC 与原 Feather 归属说明 |
| `third_party/notices/react-LICENSE.txt`、`third_party/notices/react-dom-LICENSE.txt` | 19.3.1 两个独立包各自的原文 |
| `third_party/notices/scheduler-LICENSE.txt` | 0.28.0 原文 |
| `third_party/notices/tailwindcss-LICENSE.txt` | 4.3.5 原文，CSS 版本标志对照 |
| `third_party/notices/tanstack-react-virtual-LICENSE.txt`、`third_party/notices/tanstack-virtual-core-LICENSE.txt` | 3.14.34 和 3.20.0 两个包各自的原文 |
| `third_party/notices/vite-LICENSE.txt` | Vite 6.4.6 完整 LICENSE.md，含构建期声明 |
