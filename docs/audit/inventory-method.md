# OpenUninstall 2.0.1 逐文件清单说明

在项目根目录运行以下命令即可重写[逐文件清单](file-inventory.csv)和[汇总证据](evidence/file-inventory.json)。脚本使用 Python 3 标准库，另调用本机 Git 和支持 `-getItem` 的 .NET SDK。本次使用 Windows x64、Python 3.12 和 .NET SDK 8.0.428。

```powershell
python -B tools/audit-inventory.py
python -B tools/audit-inventory.py --check
```

## 文件范围和复现

1. 基线固定为 `7561e2e2cd6e4c2056752a844a55580610d91ecc`。用 `git ls-tree -r --name-only -z` 取 1,848 个基线路径，与当前 `git ls-files -co --exclude-standard -z` 并集，逐项核对磁盘。行按仓库相对路径排序。基线缺失文件保留删除行，新进索引又缺失的路径单列。改名分解为删、增。未跟踪且被忽略的输出、依赖缓存不进入清单。
2. 基线状态以实存和 `git diff --no-ext-diff --no-textconv --no-renames --name-only -z 7561e2e --` 判断，含暂存及未暂存变更。Git 的换行规范化与工作树字节可能不同。CSV 为带 BOM 的 UTF-8，SHA256 取实存原始字节，跨检出比较须留意换行。两个清单输出从首次生成起占位，不对自身或彼此散列。缺失文件也留空。方法说明和脚本正常散列。
3. 不记录绝对路径、用户目录、程序清单、文件时间或 MSBuild 原始输出。每次重算文件集合和专题行号，新增文档随下次运行纳入。并行修改期间没有原子快照，请在其他改动落定后重跑。相同输入下字节相同的输出不改写。

## 编译范围

从 [OpenUninstall.sln](../../OpenUninstall.sln) 的 `Release|x64.Build.0` 取活动工程，对每个工程串行执行下面的查询。没有传入目标，不做还原、构建、测试、E2E 或产品启动。

```powershell
dotnet msbuild <工程相对路径> -nologo -m:1 -nr:false -p:Configuration=Release -p:Platform=x64 -getItem:Compile,EmbeddedResource,Content,Resource,Page,ApplicationDefinition,AdditionalFiles,None,ProjectReference -getProperty:Configuration,Platform,AssemblyName,OutputType,ApplicationIcon,ApplicationManifest,MSBuildAllProjects
```

- 以 `FullPath` 对回仓库路径，丢弃外部 SDK、包和 `bin/obj/generated` 目录中的输入。保留随仓库交付且实际列入 Compile 的设计器源码。核对现有项目属性中的图标、清单和共享导入。None 单列，兼有 ApplicationIcon 的两个 Helper 图标计入资源输入。属性值只证明配置，不证明最终嵌入。目标执行期间才生成的文件、复制任务和最终 ZIP 内容需另验。
- 对 EmbeddedResource 中的 .resx 用标准库解析 XML。JSON 的 `resx` 逐文件记录直接 data 元素数、重复名称数及 ResXFileRef 数，不反序列化资源值，也不判断多语言内容是否正确。
- [打包脚本](../../tools/build.mjs) 的 entryPoints 与求值后的程序集名、输出类型相交，得到 Host、CLI、StoreAppHelper、SteamHelper、OculusHelper。递归 ProjectReference 得到 Core、KlocTools 和 UninstallTools。其余三个工程为 OpenUninstall.Tests、OpenUninstall.Host.Tests 和 OpenUninstall.ProviderAudit.Tests。测试也在解决方案内，分开统计。
- JSON 的 `msbuild.item_instances` 按工程累加，`unique_files` 按路径去重，`compile.shared` 列出跨工程链接。五个 BCU 工程各自编译 GlobalAssemblyInfo 和四个 HelperTools 源文件。三个 Host 策略文件也被 Host.Tests 编译，BcuProviderAuditTests 同时进入两个测试工程。各组不能直接相加。
- “BCU 未纳入”指上述活动项目输入和明确随包材料以外的 BCU 存量文件，包括旧 GUI、ObjectListView、其他辅助器、上游测试和被工程排除的源码。保留源码仍涉及出处和再分发。早期[共享库报告](libraries.md)描述的 ObjectListView 编译情况只适用于当时基线，当前范围以求值和[运行时依赖复核](runtime-dependencies.md)为准。
- Web 从 [index.html](../../web/index.html) 跟踪当前写法的相对静态 import，区分仅类型引用。公共图标、配置、锁文件、测试、样本另列。此扫描无法推导打包器消除的代码、动态导入或产物哈希。发布材料按打包脚本和仓库路径归类。CI、验包、渲染、NSIS 夹具和测试脚本只定位接入位置，不执行。

## 软件发现和残留扫描

以下是对[宿主配置](../../src/OpenUninstall.Core/BcuEngineService.cs)、[工厂调度](../../third_party/bcu/source/UninstallTools/Factory/ApplicationUninstallerFactory.cs)和[残留调度](../../third_party/bcu/source/UninstallTools/Junk/JunkManager.cs)的静态核对。脚本在活动 Compile 文件中识别具体类型、对应接口、开关和已知分支，并检查关键源码标记与类型数量。语法或分派方式变化时需重新检查规则。类型存在、开关启用、实际查询成功和允许卸载是四个独立问题。

| 发现路径 | 类型 | 宿主配置 |
| --- | --- | --- |
| 显式调用 | RegistryFactory | ScanRegistry 开启，另有 MSI 产品枚举 |
| 显式调用 | DirectoryFactory | ScanDrives 取调用参数，默认关闭，Web 设置可打开 |
| 反射 | ChocolateyFactory、ScoopFactory、SteamFactory、StoreAppFactory、OculusFactory | 对应来源开启，Oculus 仅展示 |
| 反射 | PredefinedFactory、ScriptFactory | 共用 ScanPreDefined，关闭 |
| 反射 | WindowsFeatureFactory、WindowsUpdateFactory | ScanWinFeatures、ScanWinUpdates 均关闭 |

ApplicationUninstallerFactory 与 ConcurrentApplicationFactory 负责调度。九个内置独立工厂从程序集发现，先构造再查 IsEnabled，关闭的来源仍可能构造。进程中其他已加载程序集的扩展实现不在仓库静态计数内。清单不完整的处理边界见[发现诊断](inventory-diagnostics.md)。

[StartupManager](../../third_party/bcu/source/UninstallTools/Startup/StartupManager.cs) 注册 StartupEntryFactory、TaskEntryFactory、BrowserEntryFactory 和 ServiceEntryFactory。FastStartupMode 启用并行枚举。StartupJunk 只接受仍存在、启用且命令路径归属目标的普通启动项。[InfoAdderManager](../../third_party/bcu/source/UninstallTools/Factory/InfoAdders/InfoAdderManager.cs) 的 21 个 IMissingInfoAdder 候选在 JSON 中单列。对象类型、字段、优先级和跳过 RunLast 的条件都会影响调用。

| Finder 目录 | 具体类型 |
| --- | --- |
| Drive（6） | CommonDriveJunkScanner、InstallLocationScanner、PrefetchScanner、SpecificUninstallerKindScanner、UninstallerLocationScanner、WerScanner |
| Misc（2） | ShortcutJunk、StartupJunk |
| Registry（13） | AppCompatFlagScanner、AudioPolicyConfigScanner、ComScanner、DebugTracingScanner、EventLogScanner、FirewallRuleScanner、HeapLeakDetectionScanner、InstallerFoldersScanner、RegisteredApplicationsFinder、SoftwareRegKeyScanner、TracingScanner、UninstallerKeySearcher、UserAssistScanner |

共 21 个 Finder。TracingScanner 直接实现 IJunkCreator，抽象 JunkCreatorBase 不计。再加 SteamFactory 和 ProgramFilesOrphans，共 23 个程序集内候选。普通 FindJunk 排除 ProgramFilesOrphans，独立入口为 FindProgramFilesJunk。全部目标安装路径均被 JunkPath.IsProtected 判定保护时跳过 ComScanner，此时若也没有 Steam 目标则跳过 ShortcutJunk。SteamFactory 只对通过 IsSteamGame 的目标查残留。各实现还会检查目标和资源状态。已有[扫描器报告](bcu-scanners.md)记录了其快照的运行时构造和定向用例，本次没有重做。

## 如何读审阅证据

CSV 的“本次核对方式”记录程序真正执行的检查。“风险面”给出复核方向，没有严重程度或通过结论。“既有审阅记录”和“专题定位”是历史材料索引。

- **逐文件表**来自 libraries、bcu-providers、bcu-scanners、host、cli-process、web、core-integration、resources、notices 九份专题的文件列或 Finder 表。行号以本次盘点时的 Markdown 为准。记录范围和审阅深度以原文为准，尤其留意基线副本、设计器、资源与局部调用点。
- 第二条命令只读复算。不属于文档、审计证据或未纳入 BCU 存量的文件，以及清单脚本本身，均须有逐文件表行。缺行时输出路径并失败。审阅记录齐全但 CSV 或 JSON 与当前结果有任何字节差异时也失败。校验的是当前工作树，不保证不同检出采用相同的换行设置。结果和各自的文件数见 `review_input_records`、`inputs_without_file_table`。
- **仅名称命中**表示 `docs/audit` 其他 Markdown 材料中出现了文件名、测试类名或已识别的组件及工厂名。匹配范围包括根文件、自有源码、脚本、Web、资产、随包声明和 UninstallTools 源码。只保留每篇首次命中，已有逐文件表的专题优先显示表行。名称可能出现在命令、调用或失败记录中，也可能指代同名文件。**未匹配**表示没有匹配到上述证据，不能据此断言从未有人阅读。
- JSON 的 `follow_up` 将产品源码缺逐文件表、缺名称记录、测试及工具缺名称记录、资源缺表、未连入入口的 Web 源码和未纳入的 BCU 二进制分组。前两组存在包含关系。复核后只有四份未编入的历史二进制保留在最后一组，[资源表](resources.md)记录了散列及排除依据。
- [集成复核](core-integration.md)补齐 MSI 身份、核心写入、测试、夹具和构建入口。快速模式在 21 个补全器中跳过三个预加载图标的实现。223 份产品源码均有逐文件表记录。对 69 份 RESX 核对结构和占位符，对图标核对帧与随包字节。[测试报告](../../TEST-REPORT.md)另列动态证据。
- 全量盘点不代表逐行人工审阅全部存档，也不证明所有翻译语义正确、所有实现均在用户电脑上运行过。不要为检查归档而运行其中的旧二进制。
