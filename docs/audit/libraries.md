# 共享库、依赖与发行链复核

基线为 `7561e2e2cd6e4c2056752a844a55580610d91ecc`，复核日期为 2026-12-26。以下构建、依赖、风险和行号以该快照为准。补丁验证只在基线副本上加入本文列出的两个库文件和一个测试文件。并行工作区的其他修改未计入基线，合并后应按最终包重新核验。

## 结论与处理顺序

| 优先级 | 证据及影响 | 建议及验收 |
| --- | --- | --- |
| 发布前 | 干净包缺少 OculusHelper 引用的两个运行时 DLL。构建流程和压缩流程仍可成功。 | 按每个入口的运行时清单备齐依赖，检查冲突版本和 RID 对应实现。对解压后的包离线做程序集解析测试。 |
| 发布前 | 53 个参与编译的 ObjectListView 源文件明确写有 GPL-3.0-or-later，发行说明归入 BCU Apache-2.0。WebView2 等归属材料也未完整复制。 | 先核对授权或从产品构建中排除未用的旧窗体及项目引用，再按最终产物补齐材料。 |
| 发布前 | 模拟的 Helper 日志和过期 JS 可通过增量构建进入包。历史用户路径、诊断内容或过期前端可能一起外发。 | 用新暂存目录和准入清单，禁止日志、缓存、旧哈希资源，保留回归标记测试。 |
| 已修 | 文件系统归属可误把相对、无效、相似字符路径和共享根视为同一应用。PE 判断会读到无关字节。 | 两个 KlocTools 文件已加 OpenUninstall 修改头，36 个限定用例通过。需由整合者把下述变更写入根 NOTICE。 |
| 基线另案 | 启动项枚举经 RegistryTools 产生写入，外部工具搜索含当前目录。 | 由对应扫描器维护者改为只读打开、固定可信工具来源并验证错误处理。此处未改其代码。 |

### 并行工作区的补充验证

在另一份仅含当时项目输入的临时副本中重跑 `node tools/build.mjs --candidate`。以 `git hash-object` 记录打包脚本为 `128f030ff902a817a45f9f7b066848a4442b68a4`，前端锁文件为 `cec9094e3e2fe49a1baa2543ab49aa3ac152f887`。这是两个文件的内容标识，不代表提交。后续并行修改需单独重验。

- 候选构建成功，产生 103 个文件。与基线采用同样的模拟日志和过期脚本，两者都没有进入候选包。该版本改为新目录打包并按当前 web/dist 复制，要求签名时失败会终止。ObjectListView.dll 仍在包内。
- 两个 OculusHelper 依赖仍同时出现在 Helper 构建输出和 deps 清单，但没有进入候选包。脚本第 79–95 行汇总所有入口的依赖文件名，随后只枚举 hostOut，第 97 行的必要文件检查也未覆盖这两项。建议将 Helper 独有的 runtime 文件从 helpersOut 按清单补齐，校验每个入口的预计实现，遇到同名异版时明确隔离。此快照中 OculusManager 仍调用 JsonConvert，未再见 ServiceController 源码调用。若确认已移除服务控制，建议删除对应包引用，重新还原并确认 deps 不再要求它。
- 对新增的前端测试依赖复跑官方审计，206 个依赖中仅开发链 `jsdom 26.1.0 → parse5 7.3.0` 报 1 条高危拒绝服务公告，退出 1。单独 `pnpm audit --prod` 检查 6 个运行依赖，退出 0，无公告。按 [GHSA-wp8c-jm64-5g84](https://github.com/advisories/GHSA-wp8c-jm64-5g84) 修复版为 8.1.1。已安装的 jsdom 约束为 `^7.2.1`，建议升级至可兼容已修复解析器的测试环境，重跑交互测试并复查全量审计。未修改 Web 依赖。
- 并行副本中 Chocolatey 和 Scoop 工厂已改由各自的路径选择逻辑取代 GetFullPathOfExecutable。启动项枚举的数个建键点也已改成只读。下文保留基线调用证据，未运行真实扫描来验证这些并行变更。

### 发行物与可达性依据

- 从 `git archive 7561e2e` 取所需源码、资产和许可文件到独立临时目录。NuGet 仅用本机包缓存作还原源，pnpm 离线安装，设置 `OU_NO_SIGN=1`。运行未改动的 `node tools/build.mjs`，Release x64 构建成功。首次仅清空 NuGet 源会使浮动引用无法解析，改为显式指向缓存目录后成功。Node 24.11.1、pnpm 11.22.0、SDK 8.0.428、Windows Desktop 8.0.34。工作流指定 Node 22，未在该版本复跑。
- 对照项目引用、每个入口的 `*.deps.json` 与 `*.runtimeconfig.json`、包缓存的 nuspec、锁文件和包内实际相对路径。用 `PEReader` 只读解析 AssemblyRef 和 MemberRef，未加载或运行 Helper。用 CI 同样的 `Compress-Archive` 参数在临时目录打包，107 个普通文件，另有 5 个目录条目，文件集合与构建输出一致，无重名。未上传。仅检查文件名不能证明依赖可以实际绑定。
- Host 和 CLI 经 OpenUninstall.Core 引入 UninstallTools 和 KlocTools。Core 在 KlocTools 中直接设置 `PremadeDialogs.SuppressDialogs`，读取 `FileSize.GetKbSize`，调用 `ProcessTools.SeparateArgsFromCommand` 并取 `ProcessStartCommand` 文件名和参数。UninstallTools 经项目引用带入 ObjectListView。SteamHelper、OculusHelper 另引 KlocTools。StoreAppHelper 未见对该 DLL 的引用。五个入口均依赖 .NET 8 和 Windows Desktop 8，Host 还需机器上的 WebView2 Runtime。ZIP 未包含独立桌面运行时。
- `Directory.Build.props` 让六个 BCU 项目共用 `GlobalAssemblyInfo.cs` 和 HelperTools 的四个编译项。后者在各程序集内有独立静态状态。未见 BCU 主 UI、NBug_custom、NetSettingBinder、PortableSettingsProvider、SimpleTreeMap、BCU-launcher、其余工具或 `es.exe` 进入此干净包。未把仓库中所有项目都视为发货组件。UninstallTools 和三个 Helper 只用于核对上游调用、包引用及产物，具体实现留给各自复核。
- 逐文件表来自基线文件清单，每行结合实现、成员引用、项目排除项及资源关系。先看入口，再看该方法的副作用。声明、项目引用或 MemberRef 只说明存在调用可能，不能证明本次已执行。反射、COM、回调、条件分支和权限差异使静态可达性有局限。

### 两个已验证的库修复

1. `KlocTools/Tools/PathTools.cs` 的 `SubPathIsInsideBasePath`。基线先对两端去掉斜杠、做 Unicode 归一化，再对相对路径应用当前目录，绝对化失败仍使用原串，并用语言学比较。这样 UNC 与相对路径、软连字符或组合字符不同的名称、含 NUL 的子路径可能命中。调用点包括 `ShortcutJunk.cs:62–63,178`、`ComScanner.cs:42`、`EventLogScanner.cs:41,47`、`InstallerFoldersScanner.cs:29,34`、`SoftwareRegKeyScanner.cs:192–207,268`。这些结果影响候选和排除条件，未证明一定引起删除。现在仅文件系统模式要求完整路径、保留 UNC、拒绝设备语法、通配符、流名及非法字符，做完整路径和边界比较，使用 OrdinalIgnoreCase，不让驱动器或共享根证明应用归属。注册表模式保留原逻辑。保守取舍会漏报相对路径及扩展长度命名空间。此比较不解析链接、短名、硬链接或区分大小写的目录，不能代替实际操作前的重解析点检查和 SafetyGate。其他 `NormalizePath`、`PathsEqual` 调用仍有旧语义。
2. `KlocTools/Tools/FilesystemTools.cs` 的 `CheckExecutableMachineType`。基线从 0x3c 起扫描 1024 字节并接受首次 PE 字节串。DOS 桩内相同字节会遮住真正的 COFF 架构，过远的头还会漏报。`Is64BitGetter.cs:20` 会把结果写进应用元数据。现在检查 MZ，按 e_lfanew 定位，在文件范围内读取 PE 签名和完整 COFF 文件头。无效头与未知架构返回 Unknown。只判断声明架构，不验证程序是否可执行或签名可信。
3. 两个源文件均保留原作者及 Apache License Version 2.0，增加 Modified by OpenUninstall (2026) 说明。建议根 NOTICE 汇总为 “KlocTools/Tools/PathTools.cs and FilesystemTools.cs — hardened filesystem ownership comparisons and read PE machine types from the declared COFF header.” 本次未改根文件、打包脚本、工作流、Web 或其他项目源码。

在独立快照先只加入测试，再叠加两个修复。两轮均运行以下限定命令。

```powershell
dotnet test src/OpenUninstall.Tests/OpenUninstall.Tests.csproj -c Release -p:Platform=x64 -m:1 -p:BuildInParallel=false --filter "FullyQualifiedName~OpenUninstall.Tests.LibraryAuditTests" --logger "console;verbosity=normal" --nologo --no-restore
```

| 测试组 | 基线失败 / 总数 | 修复后通过 |
| --- | --- | --- |
| 无关或歧义路径，含父级回退、分段边界、驱动器及 UNC | 11 / 18 | 18 |
| 有效绝对路径、成对引号、精确匹配及注册表模式 | 0 / 6 | 6 |
| 偏移 2048、DOS 桩内另有标记，覆盖 6 个架构代码和未知值 | 6 / 7 | 7 |
| MZ 缺失、偏移落入 DOS 头、负值、越界或签名位置错误 | 5 / 5 | 5 |
| 合计 | 22 / 36 | 36 |

测试只比较字符串或用随机文件名写入合成头并清理，未执行文件。首次还原测试项目后使用 `--no-restore`。另取共享工作区当时的源码及测试文件，在隔离副本上执行相同过滤器（含还原），36 项同样通过。没有运行全套测试、真实枚举、卸载、注册表或服务变更、签名、网络发布和真实 WebView2 交互。没有据此断言整套产品可发布。

## 包装和授权待办

### 运行时依赖与构建链

| 文件 | 基线行为、实际影响及建议 |
| --- | --- |
| `third_party/bcu/source/Directory.Build.props` | win-x64 的六个 BCU 输出共享一个目录，未附加 TFM 或 RID。Helper 与 Host 共用同名依赖时先核对目标 RID 和内容，优先各自独立发布到暂存目录。 |
| `src/OpenUninstall.Core/OpenUninstall.Core.csproj` | 引用 KlocTools、UninstallTools。后者还引入 ObjectListView。不要仅从 ZIP 删除 DLL 而保留使用它的编译项和依赖清单。 |
| `src/OpenUninstall.Host/OpenUninstall.Host.csproj` | CopyBcuHelpers 只匹配三个 Helper 名字加点号的通配符。CopyWebAssets 仅在已有 index.html 时增量复制。未验证资源、旧版本和缺失 DLL。 |
| `src/OpenUninstall.Cli/OpenUninstall.Cli.csproj` | CopyBcuHelpersCli 相同。CLI 本身仅引用 Core，现有依赖集合可由 Host 覆盖，日后 CLI 专用依赖会被四文件复制方案漏掉。 |
| `tools/build.mjs:35–65` | 依次编译三个 Helper、冻结 Web 依赖并构建、编译 Host 和 CLI，再只清空 dist 下目标、递归复制 Host 输出、按存在与否复制四个 CLI 文件及许可证。应校验五个入口及每个 deps 清单，遇缺失立即中止。优先生成新暂存目录，验证通过后替换旧目录。 |
| `tools/build.mjs:67–85` | 两个主 exe 可选本地签名，签名失败仅打印跳过，Helper 和其他文件未在此签名。若声明签名发行，应把缺工具、证书或验证失败变成失败条件，验证最终包。 |
| `web/package.json`、`web/pnpm-lock.yaml`、`web/pnpm-workspace.yaml`、`web/vite.config.ts` | tsc 和 Vite 生成相对路径静态资源，清理 web/dist，关闭 sourcemap。锁版本 9，允许 esbuild 和 @tailwindcss/oxide 的构建步骤。清理 web/dist 不会清理 Host 的 wwwroot。建议固定 pnpm 补丁版本并比对最终静态资源清单。 |
| `.github/workflows/ci.yml` | Windows、.NET 8.0.x、pnpm 11、Node 22，构建后执行 pnpm test 和指定 .NET 测试项目，压缩并保留产物 14 天。缺少解压后的入口、依赖、旧资源和归属材料验证。不自动包含新建测试项目。 |
| `.github/workflows/release.yml` | v* 标签触发，与 CI 一样设 OU_NO_SIGN。压缩后计算 SHA256、上传 ZIP 和校验表。校验表不认证发布者。建议先验证标签是合法单段版本号，再由环境变量传给 PowerShell，避免直接将标签插入脚本和路径。拆分只读构建与最小发布权限，固定动作版本，发布前验证归档清单。未触发工作流。 |

**缺件证据。** 干净包 `OculusHelper.deps.json` 的 win-x64 目标列出 `lib/net6.0/Newtonsoft.Json.dll` 13.0.4 和 `runtimes/win/lib/net8.0/System.ServiceProcess.ServiceController.dll` 8.0.1。二者在 `third_party/bcu/bin/Release/x64` 存在，Host 输出和 ZIP 根及子目录均缺失。OculusHelper 的 AssemblyRef 和 MemberRef 同时确认 `JsonConvert.DeserializeXNode` 与 `ServiceController` 构造、状态及启停调用。依赖解析失败可能中断清单读取和服务操作，未尝试实际启停。其余四个入口的 runtime、native 和 runtimeTargets 按相对路径或文件名交叉检查未见同类缺件。该检查未验证运行时选择。尤其 Helper 的 System.Management 与 EventLog 实现哈希匹配包内 `runtimes/win/lib/net8.0`，与 Host 根级同名文件不同，不能把整个 BCU 输出无条件覆盖到 Host 根。建议逐入口发布、保留 RID 目录，或在隔离环境按 deps 验证加载位置、版本及文件哈希。

**增量复现。** 在临时快照中只放入合成文本 `third_party/bcu/bin/Release/x64/OculusHelper.log` 和 Host 输出下 `wwwroot/assets/index-obsolete-audit.js`，再次运行未改打包脚本。两者均进入 dist，上一轮带哈希的 JS 和 CSS 也仍存在。全新构建没有这些文件。此实验说明存在夹带路径，不能据此推断历史发行包已泄露数据。不要用运行过程序的输出目录直接发布。限制 Helper 文件白名单，逐个核对 web/dist 与最终 wwwroot，排除日志及用户缓存。PDB、WebView2 文档 XML 也在包中，按调试策略决定是否单独归档。

### 依赖清单与归属

| 范围 | 解析的版本和归属证据 | 发行处理 |
| --- | --- | --- |
| BCU 共享源 | BCU 项目版本 6.3。KlocTools 120 份 C# 中 95 份显式标 Apache License，另有设计器和引用片段。作者 Marcin Szeniak。 | 根 MIT 仅覆盖本项目相应部分。打包复制 Licence.txt 到 BCU-LICENSE.txt，但根 NOTICE 指向的第三方路径未随包提供。保留上游适用归属，建议一并复制 BCU 的 NOTICE。核对 [Apache-2.0 第 4 节](https://www.apache.org/licenses/LICENSE-2.0)。 |
| ObjectListView | `ObjectListView.cs:555–570` 写明 Phillip Piper、GPL 第 3 版或后续版本。62 份 C# 中 55 份带相同版本声明，排除旧两份拖放实现后 53 份编入。AssemblyInfo 标 Bright Ideas Software、程序集 2.10.0.0、文件 2.9.1.0。deps 写的 6.3.0 源自 BCU 构建版本。 | `THIRD_PARTY.md` 把它整体写作 Apache-2.0，ZIP 中无 GPL 正文。仓库未找到单独再许可证明。直接消费点为 UninstallTools 的 StartupManagerWindow 旧窗体，当前 Host 与 CLI 未发现入口。建议排除整组旧窗体和对应项目引用，复验 AssemblyRef、deps 和归档，或在发布前核实授权范围、许可文本和对应源码交付方式。参见 [GPLv3 第 4–6 节](https://gcc.gnu.org/onlinedocs/gcc/Copying.html)。未对整个产品的授权方式作法律结论。 |
| 其他来源线索 | HelperTools/ResultWin32.cs 标有 pinvoke.net、NABU 和 adontz，Sift4.cs 标 Siderite，WebExtensions.cs、DrawingTools.cs 指向 Stack Overflow，MsiWrapper.cs 标明 dotnet/pinvoke 来源。社交按钮图片也要核对来源。 | 保留出处并追溯原始许可及改动记录，文件头缺失不能推导为无条件许可。 |
| 桌面嵌入 | Microsoft.Web.WebView2 1.0.2903.40，包内 LICENSE.txt 载有 Microsoft 版权、三项条件和免责声明。Microsoft.Windows.SDK.NET.Ref 10.0.18362.56 的 nuspec 指向 [Windows SDK 条款](https://aka.ms/WinSDKLicenseURL)。 | 包括 WebView2 三个程序集及三种架构 Loader，还有 Windows SDK 投影和 WinRT.Runtime。根表仅列 WebView2 名称，建议直接携带包内许可全文，另核对 SDK 的可分发文件与条款。 |
| .NET 发行依赖 | TaskScheduler 2.12.2 为 David Hall 的 MIT 软件。Microsoft 的 System.Management 8.0.0、System.Diagnostics.EventLog 8.0.1 和遗漏的 System.ServiceProcess.ServiceController 8.0.1 在 nuspec 均标 MIT。Newtonsoft.Json 13.0.4 为 James Newton-King，MIT。 | 补发缺件时同时保留相应许可。System.Management 和 ServiceController 声明 `[8.*,9)`，本次版本取自实际还原。建议用 NuGet 锁文件及锁定还原保证可重复性。 |
| 仅解析到的框架相关条目 | Microsoft.VisualBasic 10.3.0 指向 corefx LICENSE。Microsoft.Win32.Registry 5.0.0、System.CodeDom 8.0.0、System.Security.AccessControl 6.0.1、System.Security.Principal.Windows 5.0.0 的包元数据标 MIT。 | deps 没有要求独立复制这些版本的 runtime 文件，不能按包名推断漏包。 |
| .NET 测试 | Microsoft.NET.Test.Sdk 17.11.1、TestHost、ObjectModel、CodeCoverage 同版本，MIT。xunit 2.9.2、runner.visualstudio 2.8.2、analyzers 1.16.0 等标 Apache-2.0。测试图另有 Newtonsoft.Json 13.0.1、xunit.abstractions 2.0.3 和 System.Reflection.Metadata 1.6.0。 | 不属于便携包。尤其不能拿测试目录的 Newtonsoft.Json 13.0.1 替代 Helper 依赖。 |
| Web 运行依赖 | React 和 react-dom 19.3.1、scheduler 0.28.0、@tanstack/react-virtual 3.14.34、@tanstack/virtual-core 3.20.0 为 MIT。lucide-react 0.511.0 的 ISC 文件还列出 Cole Bemis 的 Feather MIT 部分。 | 构建产物含许可注释，但不能单靠压缩注释覆盖全部材料。建议随包合并这六个包的版权和许可全文，保留 Lucide 的 Feather 归属。 |
| Web 构建依赖 | Tailwind CSS 和 @tailwindcss/vite 4.3.5、Vite 6.4.6、@vitejs/plugin-react 4.7.0、@types/react 19.3.3、@types/react-dom 19.3.0 为 MIT。TypeScript 5.9.3 为 Apache-2.0。 | CSS 进入发行物，工具本体没有作为 node_modules 发货。按最终内嵌内容保留版权和许可证。 |

**只读审计。** 使用快照中现有包名、版本和官方服务。对 Host、CLI、Core、Tests、UninstallTools、KlocTools、ObjectListView 和三个 Helper 分别运行 `dotnet list <项目> package --vulnerable --include-transitive --source https://api.nuget.org/v3/index.json --format json`，均未列出公告。Web 在快照中运行 `pnpm audit --registry=https://registry.npmjs.org --json`，退出 0，报告 156 个依赖，其中运行 6、开发 150、可选 76（有重叠），各级 0 条。锁文件有 156 条 SHA-512 完整性记录。结果仅限当时的公告库、可识别包和解析版本，不覆盖内嵌源码、操作系统运行时、构建平台及未披露问题。未上传源码、日志、安装清单或其他用户数据。

### 仍需处理的调用点

- 在基线 `ApplicationUninstallerFactory.cs:182` 的启动项枚举路径上，`BrowserEntryFactory.cs:37` 和 `NewStartupDisable.cs:76` 为读取而调用 CreateSubKeyRecursively，`StartupEntryFactory.cs:121` 的异常分支也会创建键。旧版兼容路径 OldStartupDisable 同样有建键逻辑。建议读取时用只读打开，区分缺失、拒绝访问和禁用状态，明确设置时才创建。工作区已有其他并行补丁触及这些调用点，待最终集成复验。不能全局把 CreateSubKeyRecursively 改成只读。
- `PathTools.GetFullPathOfExecutable` 依次查询当前目录、PATH、HKCU/HKLM App Paths。基线 ChocolateyFactory 与 ScoopFactory 可据此启动工具，Core 默认打开这两类扫描。建议固定系统 PowerShell 和已验证的包管理器路径，校验绝对位置、用户上下文及参数，不在枚举中执行来源不明的同名文件。本次没有启动这些工具。
- `RegistryTools.RunRegeditCommand`、`OpenRegKeyInRegedit` 会终止已有 regedit，导出复用临时文件，递归复制会合并目标并默认展开环境变量。旧 `FilesystemTools.MoveDirectory` 跨卷会覆盖复制后删除源，未限制重解析点。当前 Core 使用自身备份、回收和受控执行链，未见调用这些旧变更入口。不要把它们直接接到产品操作，恢复或迁移应使用独立临时目录、无覆盖策略和逐项验证。
- 239 份资源已解析 XML。未见重复 data 键、缺失的图片引用或额外的未知本地化键。八幅 ResXFileRef 图片均检查了 PNG 签名。按默认资源对照数字占位符，`Localisation.el.resx:169` 的小时模板写作 `{0)`，而 `TimeExtensions.cs:60` 交给 string.Format，可能抛 FormatException。未见该旧显示入口被当前产品调用，建议后续修为 `{0}`。未人工校译所有文字或验证每个界面的呈现。

## 源文件及资源逐项记录

覆盖 `third_party/bcu/source` 下 447 个基线文件。KlocTools 362（120 份 C#、237 份 resx、3 张图片、项目及头模板），ObjectListView 75（62 份 C#、2 份 resx、6 张图片及 5 份工程资料），HelperTools 6，公共构建输入 4。按项目显式排除 1 份 KlocTools C# 和 2 份 ObjectListView C#。文件头列只记录本文件能直接核验的标记，“未列”不代表没有上游权利。资源的 data 和 metadata 均为 XML 根节点下的实际条目数。

- **主** 表示 Core 直接引用。**扫** 表示发现、缓存或残留流程可达。**助手** 表示经辅助程序调用。**条件** 表示受设置、异常或旧接口路径限制。
- **旧** 表示旧 WinForms 组件或共享成员，未追到默认产品入口。**构建** 指编译、工程或打包生效。**排除** 指本次构建明确移除或没有作为程序输入和发行文件使用。
- 风险按描述的行为标注，**高** 包括破坏性操作、跨边界执行及错误归属，**中** 包括读敏感信息、资源消耗、模型写入或影响判断，**低** 多为展示和常量。旧入口上的风险仅在将来启用时适用。ObjectListView 的整体授权风险另见上文。

### 公共文件及 HelperTools（10）

| 仓库路径 | 用途 | 写入、其他副作用或限制 | 可达性及风险 | 文件头 |
| --- | --- | --- | --- | --- |
| `third_party/bcu/source/Directory.Build.props` | BCU 共享编译设置 | 导入 HelperTools、全局特性和清单，按配置与平台共用 bin，同名依赖需逐项核对 | 构建·高 | — |
| `third_party/bcu/source/GlobalAssemblyInfo.cs` | 程序集通用特性 | 指定英语中性资源并抑制若干分析器，含 CA1031 和 CA1416 | 构建·中 | 未列 |
| `third_party/bcu/source/HelperTools/HelperTools.cs` | 共享控制台协议与 HRESULT 提取 | 设置输出编码，反射读取公开属性并组装可解析文本，需转义换行 | 助手·中 | 未列 |
| `third_party/bcu/source/HelperTools/HelperTools.projitems` | 共享编译清单 | 向每个导入项目加入四份 .cs，没有独立 HelperTools.dll | 构建·中 | — |
| `third_party/bcu/source/HelperTools/HelperTools.shproj` | Visual Studio 共享项目入口 | 仅 IDE 元数据，实际构建通过 .projitems 导入 | 排除·低 | — |
| `third_party/bcu/source/HelperTools/LogWriter.cs` | 按程序集记录异常及诊断 | 锁内追加相邻 .log，StartLogging 可删除超 100 KiB 日志并重定向输出，后者未见产品调用 | 助手·中 | Apache-2.0 |
| `third_party/bcu/source/HelperTools/ResultWin32.cs` | Win32 错误枚举 | 常量，不执行 P/Invoke，文件头另列 NABU、adontz 和 pinvoke.net 来源 | 助手·低 | 未列 |
| `third_party/bcu/source/HelperTools/ResultWin32Extensions.cs` | 错误码转异常和消息 | 调用 FormatMessage 获取系统文字，用于 MSI，失败不应当成成功 | 条件·低 | 未列 |
| `third_party/bcu/source/Licence.licenseheader` | 共享源文件头模板 | 作为 None 引入，不产生许可文本副本 | 排除·低 | — |
| `third_party/bcu/source/app.manifest` | BCU 可执行文件清单 | asInvoker、uiAccess=false，继承启动方权限，不能隔离父进程已获得的权限 | 构建·中 | — |

### KlocTools 源码和工程（125）

| 仓库路径 | 用途 | 写入、其他副作用或限制 | 可达性及风险 | 文件头 |
| --- | --- | --- | --- | --- |
| `third_party/bcu/source/KlocTools/Collections/ObservedList.cs` | 封装 IList 并发出变更事件 | 增删内存项，回调可重入 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/CommandLink.cs` | Win32 命令链接按钮 | SendMessage 改按钮说明，名称不表示执行命令 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/ContentAlignmentBox.Designer.cs` | 九宫格内容对齐的设计器 | 实例化和布局控件，绑定事件，Dispose 释放组件 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Controls/ContentAlignmentBox.cs` | 九宫格内容对齐 | 更新选项、通知订阅者 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.Designer.cs` | 选择、拖入并校验目录的设计器 | 实例化和布局控件，绑定事件，Dispose 释放组件 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.cs` | 选择、拖入并校验目录 | 查 Directory.Exists，选择器可能创建目录，控件回填路径 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/EditableCheckedListView.Designer.cs` | 带勾选的可编辑列表的设计器 | 实例化和布局控件，绑定事件，Dispose 释放组件 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Controls/EditableCheckedListView.cs` | 带勾选的可编辑列表 | 增删改列表并回调，不删磁盘项 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/EditableListView.Designer.cs` | 文本条目编辑器的设计器 | 实例化和布局控件，绑定事件，Dispose 释放组件 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Controls/EditableListView.cs` | 文本条目编辑器 | 更新 ListView 行及变更事件 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/FacebookButton.cs` | 网址分享按钮 | 点击经 PremadeDialogs 启动外部分享链接，参数出站 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/FacebookStatusButton.cs` | 状态分享按钮 | 点击拼接目标网址并交给系统浏览器 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/FixedFlowLayoutPanel.cs` | 优化流布局控件 | 改绘制和布局状态 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/LineSeparator.Designer.cs` | 分隔线绘制的设计器 | 实例化和布局控件，绑定事件，Dispose 释放组件 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Controls/LineSeparator.cs` | 分隔线绘制 | 写画布，管理绘制对象 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/PassThroughLabel.cs` | 标签鼠标命中穿透 | 改变窗口消息结果 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.Designer.cs` | 选择文件及拖入路径的设计器 | 实例化和布局控件，绑定事件，Dispose 释放组件 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.cs` | 选择文件及拖入路径 | 检查 File.Exists，更新文本与事件 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.Designer.cs` | 搜索框、占位文字和键盘事件的设计器 | 实例化和布局控件，绑定事件，Dispose 释放组件 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.cs` | 搜索框、占位文字和键盘事件 | 改文本和筛选状态，仅见 FilterEditor 引用 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/ToolStripNumberControl.cs` | 工具栏数字输入 | 改控件数值 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/TwitterButton.cs` | 分享文本和网址 | 点击通过 Shell 打开外部页面，可发送文本 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/TwitterStatusButton.cs` | 状态发布按钮 | 拼接分享参数并启动浏览器 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.Designer.cs` | 拖动选取窗口的设计器 | 实例化和布局控件，绑定事件，Dispose 释放组件 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.cs` | 拖动选取窗口 | 改变捕获、光标和选中对象，依赖窗口探测 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/DisplayMode.cs` | 显示方式枚举 | 常量，无写入 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Events/CountingUpdateEventArgs.cs` | 计数和百分比事件 | 计算进度，限于内存 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Events/PropertyChangedEventArgs.cs` | 属性变化载荷 | 存储事件参数，无持久化 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/BooleanTools.cs` | 布尔、三态、是非文本转换 | 读本地化字符串，ToYesNo 供旧列表显示 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/CheckBoxExtension.cs` | 勾选状态适配 | 设置控件状态并可能触发事件 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/CollectionExtensions.cs` | 去重、计数、移动、批量遍历 | 改调用方集合或执行委托，影响合并顺序 | 扫·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/DictionaryExtensions.cs` | 字典 XML 转换 | 写调用方 TextWriter，反序列化先 Clear 再添加，失败会丢内存项 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/EnumerableExtensions.cs` | Using、Do、Attempt 枚举 | 释放句柄、运行委托，异常写 stderr 后跳过条目 | 扫·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/EventExtensions.cs` | 可取消事件分发 | 调用订阅者，更新取消标志 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/FormsExtensions.cs` | 控件线程切换、重绘和窗口样式 | Invoke、消息及 DWM 改界面，委托可有副作用 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/IconExtensions.cs` | 按消息图标播放系统声音 | 触发音频输出 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/IoExtensions.cs` | 扩展属性、卷根、去扩展名 | 扫描读文件名，IsFileLocked 另有独占读写打开，无内容写入 | 扫·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/MiscExtensions.cs` | 判断默认结构、空 GUID 和版本 | 纯比较，影响 MSI 标识判断 | 扫·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/ParentProcessUtilities.cs` | 查询父进程 | NtQueryInformationProcess 读句柄，ProcessExtensions 的 WMI 失败回退 | 条件·中 | 未列 |
| `third_party/bcu/source/KlocTools/Extensions/ProcessExtensions.cs` | 查子进程与命令行、启动和等待 | WMI 只读，另含递归 Kill 与无界等待，未见 Core 使用该终止入口 | 条件·高 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/ReadOnlyDictionaryWrapper.cs` | 只读字典视图 | 读底层集合，拒绝接口写操作，底层仍可被原持有者改动 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/RegistryKeyExtensions.cs` | 读子键、值名及字串 | GetStringSafe 展开环境变量并截断 NUL，GetSubKeys 可请求写句柄，未自行设值 | 扫·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/RichTextBoxExtensions.cs` | 追加带样式文字 | 改富文本控件与选择状态 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/StreamExtensions.cs` | 逐块复制流 | 持续写目标流，未限总量，流所有权归调用者 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/StringExtensions.cs` | 拆行、过滤、大小写与 Unicode 处理 | 只改内存，SafeNormalize 合并字符，不能证明文件同一性 | 扫·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/TimeExtensions.cs` | 生成相对时间文字 | 读时间和语言资源，无外写 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/WebExtensions.cs` | 从响应头推断编码并下载文本 | WebClient 发起网络读取，无默认扫描调用 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Extensions/XmlExtensions.cs` | XML 元素及字符串序列化 | 可增补 XElement，读写内存 XML，未设置输入大小限制 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/CmbBasicSettings.cs` | 自定义对话框按钮和图标配置 | 存储展示选项 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/CmbCheckboxSettings.cs` | 对话框复选配置 | 保存勾选及提示状态 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/CmbHyperlinkSettings.cs` | 对话框链接配置 | 存储文本与操作，不自行打开链接 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/CustomMessageBox.cs` | 旧式模态消息框 | 显示窗口、运行按钮和链接回调，正常宿主抑制 GenericError | 旧·中 | 未列 |
| `third_party/bcu/source/KlocTools/Forms/CustomMessageBox.designer.cs` | 旧式模态消息框的设计器 | 实例化和布局控件，绑定事件，Dispose 释放组件 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Forms/LoadingDialog.Designer.cs` | 后台工作进度对话框的设计器 | 实例化和布局控件，绑定事件，Dispose 释放组件 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Forms/LoadingDialog.cs` | 后台工作进度对话框 | 启动委托、改变窗体生命周期 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/LoadingDialogInterface.cs` | 跨线程报告百分比 | 定时器调度进度更新与关闭 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Forms/OverlaySplashScreen.Designer.cs` | 父窗口遮罩和渐隐的设计器 | 实例化和布局控件，绑定事件，Dispose 释放组件 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Forms/OverlaySplashScreen.cs` | 父窗口遮罩和渐隐 | 更改窗体透明度与位置 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.Designer.cs` | 进程等待对话框的设计器 | 实例化和布局控件，绑定事件，Dispose 释放组件 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.cs` | 进程等待对话框 | 显示等待控件，转发结束与取消事件 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.Designer.cs` | 跟踪 PID、展示进程树的设计器 | 实例化和布局控件，绑定事件，Dispose 释放组件 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.cs` | 跟踪 PID、展示进程树 | 按钮可 Kill 单个或多个进程，存在未保存数据损失风险 | 旧·高 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/SplashScreen.cs` | 启动遮罩组件 | 切换 owner 可用状态，结束时释放窗体 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/StringEditBox.Designer.cs` | 模态文本编辑的设计器 | 实例化和布局控件，绑定事件，Dispose 释放组件 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Forms/StringEditBox.cs` | 模态文本编辑 | 读程序图标，返回编辑文本 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.Designer.cs` | 按钮语言资源访问器 | 读 ResourceManager，可设置资源文化 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Forms/Tools/ComboBoxWrapper.cs` | 下拉值与显示名称包装 | 内存映射 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/Tools/GlobalMouseMove.cs` | 应用级鼠标消息过滤器 | 注册或移除消息过滤器，分发回调 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/Tools/MouseMovedEvent.cs` | 鼠标移动委托 | 只声明签名 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/Tools/PremadeDialogs.cs` | 错误框与通用启动入口 | Core 设 SuppressDialogs 后 GenericError 写 Trace，其他分支仍可 Shell 启动或改剪贴板 | 主·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/Tools/ReferencedComponent.cs` | 跟踪容器生命周期 | 订阅窗口事件并触发初始化 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/Tools/SingleColorTable.cs` | 单色菜单配色 | 只影响渲染 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/Tools/StandardSystemColorTable.cs` | 系统色菜单配色 | 读取系统颜色 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/Tools/WindowStyleController.cs` | 控制窗口样式选项 | 改窗体显示属性 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.Designer.cs` | 窗口选取对话框的设计器 | 实例化和布局控件，绑定事件，Dispose 释放组件 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.cs` | 窗口选取对话框 | 读取目标窗口并返回选择 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/IO/AdvancedFileInfo.cs` | 文件版本和属性包装 | 读取文件元数据，不执行文件 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/IO/Arguments.cs` | 命令行选项与标志解析 | 增删内存参数，不启动进程，未见 Core 按此类型解析 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/IO/DismTools.cs` | 构造可选功能移除命令及 DISM 查询 | 查询路径可启动进程读取输出，移除接口生成字符串，ScanWinFeatures 关闭 | 条件·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/IO/FileSize.cs` | 容量换算、聚合及 XML 存取 | 写调用方 XmlWriter，Core 取 KiB，注意字节截断与求和范围 | 主·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/IO/MsiTools.cs` | 枚举 MSI 产品、读取组件路径和证书 | 读取 MSI、文件和缓存，FastStartupMode 跳过部分预热，可能耗时 | 条件·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/IO/NetFrameworkTools.cs` | 枚举 .NET Framework 版本 | 只读 NDP 注册表 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/IO/SysRestore.cs` | 管理系统还原点 | 调用 SRSetRestorePointW 创建、结束或取消还原点，未见产品使用 | 旧·高 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/IO/WindowsFeatureInfo.cs` | Windows 可选功能 DTO | 只存功能名、描述、启用状态 | 条件·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/IO/WmiQueries.cs` | 读取 Windows 可选功能 | WMI 查询可阻塞，ScanWinFeatures 关闭 | 条件·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/KlocTools.csproj` | SDK 类库及资源生成 | 写编译输出，排除 ColumnSorter，浮动引用 System.Management | 构建·中 | — |
| `third_party/bcu/source/KlocTools/Licence.licenseheader` | 本目录源文件头模板 | 编辑器输入，无运行时动作，不能替代逐文件来源核验 | 排除·低 | — |
| `third_party/bcu/source/KlocTools/Limited.cs` | 有范围限制的数值与运算 | 约束并更新内存数值 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Localising/LocalisationExtensions.cs` | 反射读取本地化成员名 | 读取属性和资源，可能执行 getter | 条件·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Localising/LocalisedEnumWrapper.cs` | 枚举显示适配 | 查询资源，供旧 FilterEditor | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Localising/LocalisedNameAttribute.cs` | 成员显示名特性 | 依资源类型和键取值，不改外部状态 | 扫·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Native/CSIDL.cs` | Shell 特殊目录编号 | 常量，JunkManager 和驱动器扫描器用于目录定位 | 扫·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Native/ControlPanelCanonicalNames.cs` | 控制面板项目常量 | 仅供启动函数构造参数 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Native/MsiWrapper.cs` | Windows Installer 原生声明和枚举 | 查询调用可达，另含安装、重装、配置及日志写入 API，未见当前入口调用这些变更函数 | 条件·高 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.Designer.cs` | 错误、单位和通用文本访问器 | 取语言资源，按需改 Culture | 扫·低 | 未列 |
| `third_party/bcu/source/KlocTools/Properties/Resources.Designer.cs` | 三幅控件位图访问器 | 加载内嵌图，改资源缓存 | 旧·低 | 未列 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.Designer.cs` | 共享 Unknown 文本访问器 | 读资源，供 MachineType 等使用 | 扫·低 | 未列 |
| `third_party/bcu/source/KlocTools/Resources/centerline.png` | 中心线位图 | Resources.resx 文件引用，编译时嵌入，运行时只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Resources/facebookButton.png` | Facebook 分享按钮位图 | 嵌入，图片本身不联网，品牌来源需保留 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Resources/twitterButton.png` | Twitter 分享按钮位图 | 嵌入，图片本身不联网，品牌来源需保留 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Sorters/ColumnSorter.cs` | 旧列表列和控件项比较 | 仅排序状态，项目显式 Compile Remove | 排除·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Subsystems/FontGrabber.cs` | 系统字体查找与缓存 | 读字体族，分配字体对象 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Subsystems/GlobalHotkeys.cs` | 窗体热键表及分发 | 绑定 KeyDown 和运行处理器，未见注册系统服务 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Subsystems/HotkeyEntry.cs` | 单个热键和处理对象 | 保存绑定，Dispose 解除对象关联 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Subsystems/RandomFilePicker.cs` | 带筛选的随机文件选择 | 遍历目录、更新缓存，递归量和重解析点待约束 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Subsystems/WindowHoverEventArgs.cs` | 悬停窗口事件载荷 | 传递窗口信息 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Subsystems/WindowHoverSearcher.cs` | 光标下窗口、进程和标题识别 | 发消息并读取其他窗口信息，更新高亮 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Tools/CompiledPropertyInfo.cs` | 缓存编译属性访问器 | 构建委托，写操作取决于目标 setter | 扫·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Tools/CompressionTools.cs` | 字符串和 Brotli 缓冲区压缩解压 | 写内存流，展开大小未限 | 旧·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Tools/DrawingTools.cs` | 提取文件图标、缩放和颜色计算 | 访问文件或 UNC、分配 GDI 资源，克隆后释放原句柄 | 扫·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Tools/FilesystemTools.cs` | PE 架构识别及文件树操作 | Is64BitGetter 仅读头，另有覆盖复制、跨卷复制后递归删源、符号链接与 WMI 压缩，后者无入口 | 扫·中，旧写入高 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Tools/GuidTools.cs` | 产品 GUID 解析提取 | 正则和内存转换，影响产品匹配 | 扫·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Tools/MachineType.cs` | 架构枚举 | 常量，影响来源合并和显示 | 扫·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Tools/PathTools.cs` | 路径归属、卷名和可执行文件定位 | 词法匹配影响多处残留评分，查询 WMI、PATH 和 App Paths，卷缓存写内存 | 扫·高 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Tools/ProcessStartCommand.cs` | 分离文件名、参数和启动描述 | Core 取字符串，ToProcessStartInfo 默认 UseShellExecute，调用方再执行 | 主·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Tools/ProcessTools.cs` | 拆分命令、进程树和前台窗口工具 | Core 走 SeparateArgsFromCommand，另可按 PID 或名称 Kill，不能把拆分当授权 | 主·中，旧终止高 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Tools/ReflectionTools.cs` | 发现实现类和动态访问属性 | InfoAdderManager、工厂及 JunkManager 使用，可调用构造器和 setter | 扫·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Tools/RegistryTools.cs` | 按根解析、开键、创建、复制、删除和导入导出 | 基线启动扫描可建键，旧 Regedit 路径可终止别的进程并改 LastKey、覆盖临时文件 | 扫·高 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Tools/SerializationTools.cs` | XML 读写及字典持久化 | 可覆盖给定文件，缓存经上层临时文件替换，反序列化无本地大小上限 | 扫·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Tools/Sift4.cs` | 近似字符串距离 | 只计算相似度，影响条目合并和残留置信度，不能独立确权 | 扫·中 | 未列 |
| `third_party/bcu/source/KlocTools/Tools/SleepControls.cs` | 电源状态与关机阻止 | 调用线程执行状态、关机阻止及休眠接口，未见宿主使用 | 旧·高 | 未列 |
| `third_party/bcu/source/KlocTools/Tools/StringTools.cs` | 清洗文本、移除版本、匹配和字符检查 | 改内存文本，过滤可能合并不同名称 | 扫·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Tools/SymbolicLinkType.cs` | 创建链接时的类型标志 | 只有常量 | 旧·低 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/Tools/WindowsTools.cs` | 特殊目录、浏览器、SID、快捷方式和系统工具 | Shell COM 读链接、注册表和文件，另能打开资源管理器与控制面板 | 扫·中 | Apache-2.0 |
| `third_party/bcu/source/KlocTools/YesNoAsk.cs` | 是、否、询问三态枚举 | 只有常量 | 旧·低 | Apache-2.0 |

### ObjectListView 源码、资源和工程（75）

| 仓库路径 | 用途 | 写入、其他副作用或限制 | 可达性及风险 | 文件头 |
| --- | --- | --- | --- | --- |
| `third_party/bcu/source/ObjectListView/CellEditing/CellEditKeyEngine.cs` | 编辑导航与按键处理 | 结束、取消或切换编辑，可能提交模型 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/CellEditing/CellEditors.cs` | 各数据类型的单元格编辑器 | 读写控件值，通过上层提交 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/CellEditing/EditorRegistry.cs` | 按类型选择编辑器 | 维护内存映射，调用编辑器工厂，不写系统注册表 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/CustomDictionary.xml` | 静态分析词典 | 工具配置，无运行时写入 | 排除·低 | — |
| `third_party/bcu/source/ObjectListView/DataListView.cs` | 普通数据绑定列表 | 连接数据源、同步行和当前选择 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/DataTreeListView.cs` | 数据绑定树形列表 | 读父子键并重建树和选择状态 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/DragDrop/DragSource.cs` | 提供拖放数据及允许操作 | 完成移动可从源列表移除模型 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/DragDrop/DropSink.cs` | 接收和重排拖放对象 | 移动源和目标列表对象、触发回调，不直接删文件 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/DragDrop/OLVDataObject.cs` | 包装拖放和剪贴板载荷 | 构建文本、HTML、模型引用，可能含选中数据 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/FastDataListView.cs` | 虚拟化的数据绑定列表 | 绑定适配器更新模型与行缓存 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/FastObjectListView.cs` | 内存对象虚拟列表 | 增删、排序、筛选缓存和索引 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Filtering/Cluster.cs` | 聚类值、标签和计数 | 改内存计数 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Filtering/ClusteringStrategy.cs` | 按列值聚类 | 读取列属性，生成筛选条件 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Filtering/ClustersFromGroupsStrategy.cs` | 按分组结果构造簇 | 读分组键和标签 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Filtering/DateTimeClusteringStrategy.cs` | 按日期粒度分桶 | 计算时间键，无持久化 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Filtering/FilterMenuBuilder.cs` | 筛选菜单与复选项 | 更新列的筛选选择和菜单 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Filtering/Filters.cs` | 组合对象、列表与值筛选器 | 枚举集合并运行谓词 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Filtering/FlagClusteringStrategy.cs` | 位标志筛选 | 生成按位条件，更新簇 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Filtering/ICluster.cs` | 簇数据契约 | 只有接口定义 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Filtering/IClusteringStrategy.cs` | 聚类算法契约 | 只有接口定义 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Filtering/TextMatchFilter.cs` | 查找子串、前缀与正则命中 | 读列文本，外部正则会带来计算成本 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/FullClassDiagram.cd` | 类关系图 | 设计资料，无运行时动作 | 排除·低 | — |
| `third_party/bcu/source/ObjectListView/GlobalSuppressions.cs` | 分析器抑制声明 | 改变编译诊断范围，无运行时操作 | 构建·低 | 未列 |
| `third_party/bcu/source/ObjectListView/Implementation/Attributes.cs` | 自动建列与显示元数据 | 存储列、排序及树配置 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/Comparers.cs` | 行、组和模型比较器 | 比较并读取模型字段 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/DataSourceAdapter.cs` | 绑定源、货币管理与事件桥接 | 同步当前项、刷新模型与列表，订阅事件 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/Delegates.cs` | 列、图像、分组及编辑委托 | 签名本身无操作，回调由使用方提供 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/DragSource.cs` | 上一版拖动源实现 | 存在移动逻辑，项目显式移除，实际编译 DragDrop 版本 | 排除·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/DropSink.cs` | 上一版放置目标实现 | 存在集合改写，项目显式移除，实际编译 DragDrop 版本 | 排除·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/Enums.cs` | 控件内部枚举 | 常量 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/Events.cs` | 行格式、编辑、链接、拖放等事件 | 可改事件参数或调用订阅者，旧启动管理窗体用 FormatRow | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/GroupingParameters.cs` | 分组、排序参数 | 修改配置对象 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/Groups.cs` | 分组表示和原生列表同步 | 发消息插入、更新与折叠组 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/Munger.cs` | 按属性路径读写对象 | 反射访问模型，可触发方法、索引器及 setter | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/NativeMethods.cs` | Win32 列表、绘制和窗体互操作 | 发送窗口消息、处理句柄和非托管内存 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/NullableDictionary.cs` | 支持空键的映射 | 更新内存字典 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/OLVListItem.cs` | 将行绑定到模型 | 更新行状态、坐标及外观 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/OLVListSubItem.cs` | 子项的值、图像和链接 | 存储显示状态，不自行启动链接 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/OlvListViewHitTestInfo.cs` | 鼠标位置命中结果 | 封装行、列及命中区域 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/TreeDataSourceAdapter.cs` | 树数据关系适配 | 反射读取键，刷新层级和缓存 | 旧·中 | 未列 |
| `third_party/bcu/source/ObjectListView/Implementation/VirtualGroups.cs` | 虚拟列表分组回调 | 整理分组索引，响应原生控件查询 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Implementation/VirtualListDataSource.cs` | 虚拟行数据源与搜索 | 更新缓存或委托给自定义数据源 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/OLVColumn.cs` | 列映射、格式、排序及编辑策略 | 可写模型属性、触发委托，旧启动窗体设置 AspectName | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/ObjectListView.DesignTime.cs` | 设计期属性和集合编辑支持 | 修改设计器模型，未见宿主设计器使用 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/ObjectListView.FxCop` | 旧 FxCop 检查项目 | 静态分析配置，构建脚本未调用 | 排除·低 | — |
| `third_party/bcu/source/ObjectListView/ObjectListView.cs` | 主列表、编辑、复制、链接和状态保存 | 写剪贴板，可 Shell 打开 URL，状态存取为内存 XmlSerializer，见 4792、5873、5891、10182 行 | 旧·高 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/ObjectListView.csproj` | 定义程序集和编译输入 | 排除两份旧拖放实现，关闭签名和自动 AssemblyInfo，WarningLevel 为 1 | 构建·中 | — |
| `third_party/bcu/source/ObjectListView/ObjectListView.shfb` | 帮助文档生成配置 | 未调用文档生成器 | 排除·低 | — |
| `third_party/bcu/source/ObjectListView/Properties/AssemblyInfo.cs` | Bright Ideas Software 元数据 | 静态版本与 COM 可见性声明，程序集版本不同于 BCU 版本 | 构建·低 | 未列 |
| `third_party/bcu/source/ObjectListView/Properties/Resources.Designer.cs` | 筛选和排序图标访问器 | 读资源并维护文化缓存 | 旧·低 | 未列 |
| `third_party/bcu/source/ObjectListView/Properties/Resources.resx` | 控件图像索引（中性） | 5 data、0 metadata，5 项含类型或 MIME。编译期读位图，运行期只读 | 旧·低 | — |
| `third_party/bcu/source/ObjectListView/Rendering/Adornments.cs` | 单元格及行的附加图形 | 写绘图上下文 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Rendering/Decorations.cs` | 高亮、边框等装饰 | 绘制并读滚动列坐标 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Rendering/Overlays.cs` | 覆盖式文字和图像 | 修改绘制缓冲区 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Rendering/Renderers.cs` | 文本、图片、进度等列渲染 | 2527 行可依模型字符串 Image.FromFile，涉及路径访问和句柄寿命 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Rendering/Styles.cs` | 字体、颜色和热跟踪样式 | 改内存样式和显示属性 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Rendering/TreeRenderer.cs` | 树列连线和展开按钮 | 绘制和计算命中区域 | 旧·低 | 未列 |
| `third_party/bcu/source/ObjectListView/Resources/clear-filter.png` | 清除筛选图标 | Resources.resx 嵌入，运行时只读 | 旧·低 | — |
| `third_party/bcu/source/ObjectListView/Resources/coffee.jpg` | 独立样图 | 未见 ResXFileRef 或复制项，干净包无松散副本 | 排除·低 | — |
| `third_party/bcu/source/ObjectListView/Resources/filter-icons3.png` | 列筛选状态图标 | 嵌入只读图像 | 旧·低 | — |
| `third_party/bcu/source/ObjectListView/Resources/filter.png` | 筛选图标 | 嵌入只读图像 | 旧·低 | — |
| `third_party/bcu/source/ObjectListView/Resources/sort-ascending.png` | 升序图标 | 嵌入只读图像 | 旧·低 | — |
| `third_party/bcu/source/ObjectListView/Resources/sort-descending.png` | 降序图标 | 嵌入只读图像 | 旧·低 | — |
| `third_party/bcu/source/ObjectListView/SubControls/GlassPanelForm.cs` | 透明悬浮层 | 修改窗口位置、置顶与绘制 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/SubControls/HeaderControl.cs` | 列头消息和自绘 | 挂接窗口，处理宽度、重绘及命中 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/SubControls/ToolStripCheckedListBox.cs` | 菜单复选列表 | 更新选中状态，分派回调 | 旧·低 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/SubControls/ToolTipControl.cs` | 原生提示窗口 | 创建与维护句柄、缓冲区及消息 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/TreeListView.cs` | 树形对象及展开折叠 | 更新层级、复选和选择，深层递归消耗资源 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Utilities/ColumnSelectionForm.Designer.cs` | 列选择窗体布局 | 创建、绑定及释放控件 | 旧·低 | 未列 |
| `third_party/bcu/source/ObjectListView/Utilities/ColumnSelectionForm.cs` | 列显示选择窗口 | 更改显示列和排序 | 旧·低 | 未列 |
| `third_party/bcu/source/ObjectListView/Utilities/ColumnSelectionForm.resx` | 列选择布局（中性） | 0 data、0 metadata。设计元数据，无数据项 | 旧·低 | — |
| `third_party/bcu/source/ObjectListView/Utilities/Generator.cs` | 从类型特性生成列 | 反射读属性，更新列定义 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Utilities/OLVExporter.cs` | 导出选中对象或列表 | 生成分隔文本与 HTML，交给调用者，不直接写文件 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/Utilities/TypedObjectListView.cs` | 泛型模型适配 | 绑定模型读写委托，转交编辑和显示 | 旧·中 | GPL-3.0-or-later |
| `third_party/bcu/source/ObjectListView/VirtualObjectListView.cs` | 虚拟行、检索和滚动 | 更新 Win32 行数、选择及数据源缓存 | 旧·中 | GPL-3.0-or-later |

### KlocTools 多语言与设计器资源（237）

| 仓库路径 | 用途 | 写入、其他副作用或限制 | 可达性及风险 | 文件头 |
| --- | --- | --- | --- | --- |
| `third_party/bcu/source/KlocTools/Controls/ContentAlignmentBox.resx` | 内容对齐选择布局（中性） | 0 data、0 metadata。设计元数据，无数据项 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.cs.resx` | 目录选择器（cs） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.de.resx` | 目录选择器（de） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.el.resx` | 目录选择器（el） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.es.resx` | 目录选择器（es） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.fr.resx` | 目录选择器（fr） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.hu.resx` | 目录选择器（hu） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.it.resx` | 目录选择器（it） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.ja.resx` | 目录选择器（ja） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.ko.resx` | 目录选择器（ko） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.nl.resx` | 目录选择器（nl） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.pl.resx` | 目录选择器（pl） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.pt-BR.resx` | 目录选择器（pt-BR） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.pt.resx` | 目录选择器（pt） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.resx` | 目录选择器（中性） | 39 data、2 metadata，22 项含类型或 MIME。内嵌资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.ru.resx` | 目录选择器（ru） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.sl.resx` | 目录选择器（sl） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.sv.resx` | 目录选择器（sv） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.tr.resx` | 目录选择器（tr） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.uk.resx` | 目录选择器（uk） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.vi.resx` | 目录选择器（vi） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.zh-Hans.resx` | 目录选择器（zh-Hans） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/DirectorySelectBox.zh-Hant.resx` | 目录选择器（zh-Hant） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/EditableCheckedListView.resx` | 勾选列表布局（中性） | 0 data、0 metadata。设计元数据，无数据项 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/EditableListView.resx` | 编辑列表布局（中性） | 0 data、0 metadata。设计元数据，无数据项 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/LineSeparator.resx` | 分隔线布局（中性） | 0 data、0 metadata。设计元数据，无数据项 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.cs.resx` | 文件选择器（cs） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.de.resx` | 文件选择器（de） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.el.resx` | 文件选择器（el） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.es.resx` | 文件选择器（es） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.fr.resx` | 文件选择器（fr） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.hu.resx` | 文件选择器（hu） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.it.resx` | 文件选择器（it） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.ja.resx` | 文件选择器（ja） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.ko.resx` | 文件选择器（ko） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.nl.resx` | 文件选择器（nl） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.pl.resx` | 文件选择器（pl） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.pt-BR.resx` | 文件选择器（pt-BR） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.pt.resx` | 文件选择器（pt） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.resx` | 文件选择器（中性） | 39 data、2 metadata，22 项含类型或 MIME。内嵌资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.ru.resx` | 文件选择器（ru） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.sl.resx` | 文件选择器（sl） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.sv.resx` | 文件选择器（sv） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.tr.resx` | 文件选择器（tr） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.uk.resx` | 文件选择器（uk） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.vi.resx` | 文件选择器（vi） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.zh-Hans.resx` | 文件选择器（zh-Hans） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/PathSelectBox.zh-Hant.resx` | 文件选择器（zh-Hant） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.ar.resx` | 搜索框提示（ar） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.cs.resx` | 搜索框提示（cs） | 1 data、2 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.de.resx` | 搜索框提示（de） | 3 data、2 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.el.resx` | 搜索框提示（el） | 3 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.es.resx` | 搜索框提示（es） | 3 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.fr.resx` | 搜索框提示（fr） | 3 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.hu.resx` | 搜索框提示（hu） | 3 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.it.resx` | 搜索框提示（it） | 3 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.ja.resx` | 搜索框提示（ja） | 3 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.ko.resx` | 搜索框提示（ko） | 3 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.nl.resx` | 搜索框提示（nl） | 3 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.pl.resx` | 搜索框提示（pl） | 3 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.pt-BR.resx` | 搜索框提示（pt-BR） | 3 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.pt.resx` | 搜索框提示（pt） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.resx` | 搜索框提示（中性） | 17 data、1 metadata，8 项含类型或 MIME。内嵌资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.ru.resx` | 搜索框提示（ru） | 3 data、2 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.sl.resx` | 搜索框提示（sl） | 1 data、2 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.sv.resx` | 搜索框提示（sv） | 3 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.tr.resx` | 搜索框提示（tr） | 3 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.uk.resx` | 搜索框提示（uk） | 3 data、2 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.vi.resx` | 搜索框提示（vi） | 3 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.zh-Hans.resx` | 搜索框提示（zh-Hans） | 3 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/SearchBox.zh-Hant.resx` | 搜索框提示（zh-Hant） | 3 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.ar.resx` | 窗口选取控件（ar） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.cs.resx` | 窗口选取控件（cs） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.de.resx` | 窗口选取控件（de） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.el.resx` | 窗口选取控件（el） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.es.resx` | 窗口选取控件（es） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.fr.resx` | 窗口选取控件（fr） | 1 data、1 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.hu.resx` | 窗口选取控件（hu） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.it.resx` | 窗口选取控件（it） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.ja.resx` | 窗口选取控件（ja） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.ko.resx` | 窗口选取控件（ko） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.nl.resx` | 窗口选取控件（nl） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.pl.resx` | 窗口选取控件（pl） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.pt-BR.resx` | 窗口选取控件（pt-BR） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.pt.resx` | 窗口选取控件（pt） | 1 data、1 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.resx` | 窗口选取控件（中性） | 49 data、1 metadata，30 项含类型或 MIME。内嵌资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.ru.resx` | 窗口选取控件（ru） | 1 data、1 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.sl.resx` | 窗口选取控件（sl） | 1 data、1 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.sv.resx` | 窗口选取控件（sv） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.tr.resx` | 窗口选取控件（tr） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.uk.resx` | 窗口选取控件（uk） | 1 data、1 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.vi.resx` | 窗口选取控件（vi） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.zh-Hans.resx` | 窗口选取控件（zh-Hans） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Controls/WindowTargeter.zh-Hant.resx` | 窗口选取控件（zh-Hant） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/CustomMessageBox.resx` | 消息框布局（中性） | 0 data、0 metadata。设计元数据，无数据项 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/LoadingDialog.resx` | 加载进度布局（中性） | 0 data、0 metadata。设计元数据，无数据项 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/OverlaySplashScreen.resx` | 启动遮罩元数据（中性） | 0 data、1 metadata。设计元数据，无数据项 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.ar.resx` | 进程等待窗口（ar） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.cs.resx` | 进程等待窗口（cs） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.de.resx` | 进程等待窗口（de） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.el.resx` | 进程等待窗口（el） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.es.resx` | 进程等待窗口（es） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.fr.resx` | 进程等待窗口（fr） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.hu.resx` | 进程等待窗口（hu） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.it.resx` | 进程等待窗口（it） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.ja.resx` | 进程等待窗口（ja） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.ko.resx` | 进程等待窗口（ko） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.nl.resx` | 进程等待窗口（nl） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.pl.resx` | 进程等待窗口（pl） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.pt-BR.resx` | 进程等待窗口（pt-BR） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.pt.resx` | 进程等待窗口（pt） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.resx` | 进程等待窗口（中性） | 18 data、1 metadata，11 项含类型或 MIME。内嵌资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.ru.resx` | 进程等待窗口（ru） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.sl.resx` | 进程等待窗口（sl） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.sv.resx` | 进程等待窗口（sv） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.tr.resx` | 进程等待窗口（tr） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.uk.resx` | 进程等待窗口（uk） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.vi.resx` | 进程等待窗口（vi） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.zh-Hans.resx` | 进程等待窗口（zh-Hans） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiter.zh-Hant.resx` | 进程等待窗口（zh-Hant） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.ar.resx` | 进程等待、忽略和终止按钮（ar） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.cs.resx` | 进程等待、忽略和终止按钮（cs） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.de.resx` | 进程等待、忽略和终止按钮（de） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.el.resx` | 进程等待、忽略和终止按钮（el） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.es.resx` | 进程等待、忽略和终止按钮（es） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.fr.resx` | 进程等待、忽略和终止按钮（fr） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.hu.resx` | 进程等待、忽略和终止按钮（hu） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.it.resx` | 进程等待、忽略和终止按钮（it） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.ja.resx` | 进程等待、忽略和终止按钮（ja） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.ko.resx` | 进程等待、忽略和终止按钮（ko） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.nl.resx` | 进程等待、忽略和终止按钮（nl） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.pl.resx` | 进程等待、忽略和终止按钮（pl） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.pt-BR.resx` | 进程等待、忽略和终止按钮（pt-BR） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.pt.resx` | 进程等待、忽略和终止按钮（pt） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.resx` | 进程等待、忽略和终止按钮（中性） | 118 data、1 metadata，67 项含类型或 MIME。内嵌资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.ru.resx` | 进程等待、忽略和终止按钮（ru） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.sl.resx` | 进程等待、忽略和终止按钮（sl） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.sv.resx` | 进程等待、忽略和终止按钮（sv） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.tr.resx` | 进程等待、忽略和终止按钮（tr） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.uk.resx` | 进程等待、忽略和终止按钮（uk） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.vi.resx` | 进程等待、忽略和终止按钮（vi） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.zh-Hans.resx` | 进程等待、忽略和终止按钮（zh-Hans） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/ProcessWaiterControl.zh-Hant.resx` | 进程等待、忽略和终止按钮（zh-Hant） | 5 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/StringEditBox.resx` | 文本输入布局（中性） | 0 data、0 metadata。设计元数据，无数据项 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.ar.resx` | 消息框按钮标签（ar） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.cs.resx` | 消息框按钮标签（cs） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.de.resx` | 消息框按钮标签（de） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.el.resx` | 消息框按钮标签（el） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.es.resx` | 消息框按钮标签（es） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.fr.resx` | 消息框按钮标签（fr） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.hu.resx` | 消息框按钮标签（hu） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.it.resx` | 消息框按钮标签（it） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.ja.resx` | 消息框按钮标签（ja） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.ko.resx` | 消息框按钮标签（ko） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.nl.resx` | 消息框按钮标签（nl） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.pl.resx` | 消息框按钮标签（pl） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.pt-BR.resx` | 消息框按钮标签（pt-BR） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.pt.resx` | 消息框按钮标签（pt） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.resx` | 消息框按钮标签（中性） | 23 data、0 metadata。内嵌资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.ru.resx` | 消息框按钮标签（ru） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.sl.resx` | 消息框按钮标签（sl） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.sv.resx` | 消息框按钮标签（sv） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.tr.resx` | 消息框按钮标签（tr） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.uk.resx` | 消息框按钮标签（uk） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.vi.resx` | 消息框按钮标签（vi） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.zh-Hans.resx` | 消息框按钮标签（zh-Hans） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/Tools/Buttons.zh-Hant.resx` | 消息框按钮标签（zh-Hant） | 23 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.ar.resx` | 选取窗口对话框（ar） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.cs.resx` | 选取窗口对话框（cs） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.de.resx` | 选取窗口对话框（de） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.el.resx` | 选取窗口对话框（el） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.es.resx` | 选取窗口对话框（es） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.fr.resx` | 选取窗口对话框（fr） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.hu.resx` | 选取窗口对话框（hu） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.it.resx` | 选取窗口对话框（it） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.ja.resx` | 选取窗口对话框（ja） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.ko.resx` | 选取窗口对话框（ko） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.nl.resx` | 选取窗口对话框（nl） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.pl.resx` | 选取窗口对话框（pl） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.pt-BR.resx` | 选取窗口对话框（pt-BR） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.pt.resx` | 选取窗口对话框（pt） | 1 data、1 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.resx` | 选取窗口对话框（中性） | 22 data、1 metadata，15 项含类型或 MIME。内嵌资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.ru.resx` | 选取窗口对话框（ru） | 1 data、1 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.sl.resx` | 选取窗口对话框（sl） | 1 data、1 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.sv.resx` | 选取窗口对话框（sv） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.tr.resx` | 选取窗口对话框（tr） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.uk.resx` | 选取窗口对话框（uk） | 1 data、1 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.vi.resx` | 选取窗口对话框（vi） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.zh-Hans.resx` | 选取窗口对话框（zh-Hans） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Forms/WindowTargeterDialog.zh-Hant.resx` | 选取窗口对话框（zh-Hant） | 1 data、0 metadata。卫星资源，只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.ar.resx` | 错误、单位和通用语言文本（ar） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.cs.resx` | 错误、单位和通用语言文本（cs） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.de.resx` | 错误、单位和通用语言文本（de） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.el.resx` | 错误、单位和通用语言文本（el） | 58 data、0 metadata。小时占位符损坏，格式化可失败 | 扫·低，旧格式化中 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.es.resx` | 错误、单位和通用语言文本（es） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.fr.resx` | 错误、单位和通用语言文本（fr） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.hu.resx` | 错误、单位和通用语言文本（hu） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.it.resx` | 错误、单位和通用语言文本（it） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.ja.resx` | 错误、单位和通用语言文本（ja） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.ko.resx` | 错误、单位和通用语言文本（ko） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.nl.resx` | 错误、单位和通用语言文本（nl） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.pl.resx` | 错误、单位和通用语言文本（pl） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.pt-BR.resx` | 错误、单位和通用语言文本（pt-BR） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.pt.resx` | 错误、单位和通用语言文本（pt） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.resx` | 错误、单位和通用语言文本（中性） | 58 data、0 metadata。内嵌资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.ru.resx` | 错误、单位和通用语言文本（ru） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.sl.resx` | 错误、单位和通用语言文本（sl） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.sv.resx` | 错误、单位和通用语言文本（sv） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.tr.resx` | 错误、单位和通用语言文本（tr） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.uk.resx` | 错误、单位和通用语言文本（uk） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.vi.resx` | 错误、单位和通用语言文本（vi） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.zh-Hans.resx` | 错误、单位和通用语言文本（zh-Hans） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Localisation.zh-Hant.resx` | 错误、单位和通用语言文本（zh-Hant） | 58 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Properties/Resources.resx` | 控件图像索引（中性） | 3 data、0 metadata，3 项含类型或 MIME。编译期读位图，运行期只读 | 旧·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.ar.resx` | Unknown 文本（ar） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.cs.resx` | Unknown 文本（cs） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.de.resx` | Unknown 文本（de） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.el.resx` | Unknown 文本（el） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.es.resx` | Unknown 文本（es） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.fr.resx` | Unknown 文本（fr） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.hu.resx` | Unknown 文本（hu） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.it.resx` | Unknown 文本（it） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.ja.resx` | Unknown 文本（ja） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.ko.resx` | Unknown 文本（ko） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.nl.resx` | Unknown 文本（nl） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.pl.resx` | Unknown 文本（pl） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.pt-BR.resx` | Unknown 文本（pt-BR） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.pt.resx` | Unknown 文本（pt） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.resx` | Unknown 文本（中性） | 1 data、0 metadata。内嵌资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.ru.resx` | Unknown 文本（ru） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.sl.resx` | Unknown 文本（sl） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.sv.resx` | Unknown 文本（sv） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.tr.resx` | Unknown 文本（tr） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.uk.resx` | Unknown 文本（uk） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.vi.resx` | Unknown 文本（vi） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.zh-Hans.resx` | Unknown 文本（zh-Hans） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.zh-Hant.resx` | Unknown 文本（zh-Hant） | 1 data、0 metadata。卫星资源，只读 | 扫·低 | — |

## 干净 ZIP 文件核对（107）

下表是基线干净包的全部普通文件，相对路径从 ZIP 根起算。列出入口文件是为了验证依赖闭包，未在本次审计其业务实现。文件名哈希只用于区分本次构建。资产应按实际生成清单校验，不应硬编码哈希名。

| 相对路径 | 使用位置、状态变化及风险 |
| --- | --- |
| `BCU-LICENSE.txt` | BCU 的 Apache-2.0 正文，只读，未同时复制其 NOTICE。 |
| `KlocTools.dll` | Core、UninstallTools、Steam 和 Oculus 共用。具文件、注册表和进程操作能力，逐方法可达性见源码表。 |
| `LICENSE` | OpenUninstall 的 MIT 许可和第三方例外，只读。 |
| `Microsoft.Web.WebView2.Core.dll` | WebView2 托管核心，支持浏览器进程、脚本通信和用户数据目录。 |
| `Microsoft.Web.WebView2.Core.xml` | 只读 SDK 文档，非启动必需。 |
| `Microsoft.Web.WebView2.WinForms.dll` | SDK 同带的 WinForms 控件，未见宿主直接使用。 |
| `Microsoft.Web.WebView2.WinForms.xml` | 只读 SDK 文档，非启动必需。 |
| `Microsoft.Web.WebView2.Wpf.dll` | WPF 宿主实际使用的 WebView2 控件。 |
| `Microsoft.Web.WebView2.Wpf.xml` | 只读 SDK 文档，非启动必需。 |
| `Microsoft.Win32.TaskScheduler.dll` | TaskScheduler 2.12.2，启动项读取计划任务，库也有变更能力，勿由枚举进入任务写入。 |
| `Microsoft.Windows.SDK.NET.dll` | Microsoft 的 Windows API 投影，Store 集成等按需调用，具体权限由底层 API 决定。 |
| `NOTICE` | 根级修改记录，只读。指向的 BCU 原路径在包内不存在。 |
| `ObjectListView.dll` | 旧启动管理窗体引用。当前入口未见调用，授权与是否执行无关。 |
| `OculusHelper.deps.json` | OculusHelper 的运行时清单，只读。确认两项缺失。 |
| `OculusHelper.dll` | Oculus 托管入口，引用 JSON 及服务控制程序集，干净包缺件。 |
| `OculusHelper.exe` | OculusHelper 的 x64 apphost，启动同名托管入口，基线禁用本地签名步骤。 |
| `OculusHelper.runtimeconfig.json` | OculusHelper 的框架选择，只读。要求 .NET 与 Windows Desktop 8。 |
| `OpenUninstall.Core.dll` | 应用引擎入口，调用共享库和执行受控数据操作。本文仅复核依赖边界。 |
| `OpenUninstall.Core.pdb` | 调试符号，可含构建路径，建议只在需要时随包分发。 |
| `OpenUninstall.deps.json` | OpenUninstall 的运行时清单，只读。核对根级与 runtimes 资产。 |
| `OpenUninstall.dll` | WPF 宿主，加载 WebView2 并转发调用，依赖本地 wwwroot。 |
| `OpenUninstall.exe` | OpenUninstall 的 x64 apphost，启动同名托管入口，基线禁用本地签名步骤。 |
| `OpenUninstall.pdb` | 调试符号，可含构建路径，建议只在需要时随包分发。 |
| `OpenUninstall.runtimeconfig.json` | OpenUninstall 的框架选择，只读。要求 .NET 与 Windows Desktop 8。 |
| `oucli.deps.json` | oucli 的运行时清单，只读。核对根级与 runtimes 资产。 |
| `oucli.dll` | CLI 托管入口，与 Host 共用 Core。应随入口一起验证依赖。 |
| `oucli.exe` | oucli 的 x64 apphost，启动同名托管入口，基线禁用本地签名步骤。 |
| `oucli.runtimeconfig.json` | oucli 的框架选择，只读。要求 .NET 与 Windows Desktop 8。 |
| `README.md` | 使用和构建说明，只读。随版本校对运行时要求。 |
| `SteamHelper.deps.json` | SteamHelper 的运行时清单，只读。核对 win-x64 的具体实现。 |
| `SteamHelper.dll` | Steam 托管入口，引用 KlocTools 的注册表字串读取，按请求调用外部程序。 |
| `SteamHelper.exe` | SteamHelper 的 x64 apphost，启动同名托管入口，基线禁用本地签名步骤。 |
| `SteamHelper.runtimeconfig.json` | SteamHelper 的框架选择，只读。要求 .NET 与 Windows Desktop 8。 |
| `StoreAppHelper.deps.json` | StoreAppHelper 的运行时清单，只读。核对 win-x64 的具体实现。 |
| `StoreAppHelper.dll` | Store 托管入口，依赖 SDK 投影和 WinRT，操作权限继承调用方。 |
| `StoreAppHelper.exe` | StoreAppHelper 的 x64 apphost，启动同名托管入口，基线禁用本地签名步骤。 |
| `StoreAppHelper.runtimeconfig.json` | StoreAppHelper 的框架选择，只读。要求 .NET 与 Windows Desktop 8。 |
| `System.Diagnostics.EventLog.dll` | 通用 EventLog 资产，与 Windows 实现内容不同。 |
| `System.Management.dll` | 通用 System.Management 资产，保留 RID 选择层次。 |
| `THIRD_PARTY.md` | 第三方概览，只读。ObjectListView 归属错误，缺依赖全文。 |
| `UninstallTools.dll` | 扫描器和启动项服务，引用两个共享库，调用范围见上文。 |
| `WinRT.Runtime.dll` | 随 Windows SDK 投影部署的 WinRT 互操作支持，处理 COM 对象与引用生命周期。 |
| `ar/KlocTools.resources.dll` | ar 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `ar/UninstallTools.resources.dll` | ar 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `cs/KlocTools.resources.dll` | cs 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `cs/UninstallTools.resources.dll` | cs 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `de/KlocTools.resources.dll` | de 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `de/Microsoft.Win32.TaskScheduler.resources.dll` | de 语言的 Microsoft.Win32.TaskScheduler 卫星资源，按 UI 文化只读加载。 |
| `de/UninstallTools.resources.dll` | de 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `el/KlocTools.resources.dll` | el 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `el/UninstallTools.resources.dll` | el 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `es/KlocTools.resources.dll` | es 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `es/Microsoft.Win32.TaskScheduler.resources.dll` | es 语言的 Microsoft.Win32.TaskScheduler 卫星资源，按 UI 文化只读加载。 |
| `es/UninstallTools.resources.dll` | es 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `fr/KlocTools.resources.dll` | fr 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `fr/Microsoft.Win32.TaskScheduler.resources.dll` | fr 语言的 Microsoft.Win32.TaskScheduler 卫星资源，按 UI 文化只读加载。 |
| `fr/UninstallTools.resources.dll` | fr 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `hu/KlocTools.resources.dll` | hu 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `hu/UninstallTools.resources.dll` | hu 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `it/KlocTools.resources.dll` | it 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `it/Microsoft.Win32.TaskScheduler.resources.dll` | it 语言的 Microsoft.Win32.TaskScheduler 卫星资源，按 UI 文化只读加载。 |
| `it/UninstallTools.resources.dll` | it 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `ja/KlocTools.resources.dll` | ja 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `ja/Microsoft.Win32.TaskScheduler.resources.dll` | ja 语言的 Microsoft.Win32.TaskScheduler 卫星资源，按 UI 文化只读加载。 |
| `ja/UninstallTools.resources.dll` | ja 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `ko/KlocTools.resources.dll` | ko 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `ko/UninstallTools.resources.dll` | ko 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `nl/KlocTools.resources.dll` | nl 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `nl/UninstallTools.resources.dll` | nl 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `pl/KlocTools.resources.dll` | pl 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `pl/Microsoft.Win32.TaskScheduler.resources.dll` | pl 语言的 Microsoft.Win32.TaskScheduler 卫星资源，按 UI 文化只读加载。 |
| `pl/UninstallTools.resources.dll` | pl 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `pt/KlocTools.resources.dll` | pt 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `pt/UninstallTools.resources.dll` | pt 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `pt-BR/KlocTools.resources.dll` | pt-BR 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `pt-BR/UninstallTools.resources.dll` | pt-BR 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `ru/KlocTools.resources.dll` | ru 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `ru/Microsoft.Win32.TaskScheduler.resources.dll` | ru 语言的 Microsoft.Win32.TaskScheduler 卫星资源，按 UI 文化只读加载。 |
| `ru/UninstallTools.resources.dll` | ru 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `runtimes/win/lib/net8.0/System.Diagnostics.EventLog.dll` | Windows 事件日志实现，可读写日志，未由文件存在推断实际写入。 |
| `runtimes/win/lib/net8.0/System.Management.dll` | Windows WMI 实现，卷和进程查询可达，变更取决于调用的方法。 |
| `runtimes/win-arm64/native/WebView2Loader.dll` | SDK 提供给其他架构的加载器，当前 x64 入口不选择。 |
| `runtimes/win-x64/native/WebView2Loader.dll` | x64 宿主的本机 WebView2 加载器，引导运行时。 |
| `runtimes/win-x86/native/WebView2Loader.dll` | SDK 提供给其他架构的加载器，当前 x64 入口不选择。 |
| `sl/KlocTools.resources.dll` | sl 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `sl/UninstallTools.resources.dll` | sl 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `sv/KlocTools.resources.dll` | sv 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `sv/Microsoft.Win32.TaskScheduler.resources.dll` | sv 语言的 Microsoft.Win32.TaskScheduler 卫星资源，按 UI 文化只读加载。 |
| `sv/UninstallTools.resources.dll` | sv 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `tr/KlocTools.resources.dll` | tr 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `tr/Microsoft.Win32.TaskScheduler.resources.dll` | tr 语言的 Microsoft.Win32.TaskScheduler 卫星资源，按 UI 文化只读加载。 |
| `tr/UninstallTools.resources.dll` | tr 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `uk/KlocTools.resources.dll` | uk 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `uk/UninstallTools.resources.dll` | uk 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `vi/KlocTools.resources.dll` | vi 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `vi/UninstallTools.resources.dll` | vi 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `wwwroot/favicon.ico` | 网页图标，静态读取。 |
| `wwwroot/favicon.svg` | SVG 网页图标，静态资源。 |
| `wwwroot/index.html` | Host 前端入口，相对路径加载同批次 JS 和 CSS。 |
| `wwwroot/assets/index-8GT0RO_U.css` | Vite 产出的 Tailwind 样式，更新显示，防止旧版本混入。 |
| `wwwroot/assets/index-DFi0_5Dj.js` | React 运行包，经宿主桥接触发业务操作。核对发布版本及内嵌组件归属。 |
| `zh-CN/Microsoft.Win32.TaskScheduler.resources.dll` | zh-CN 语言的 Microsoft.Win32.TaskScheduler 卫星资源，按 UI 文化只读加载。 |
| `zh-Hans/KlocTools.resources.dll` | zh-Hans 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `zh-Hans/UninstallTools.resources.dll` | zh-Hans 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
| `zh-Hant/KlocTools.resources.dll` | zh-Hant 语言的 KlocTools 卫星资源，按 UI 文化只读加载。 |
| `zh-Hant/Microsoft.Win32.TaskScheduler.resources.dll` | zh-Hant 语言的 Microsoft.Win32.TaskScheduler 卫星资源，按 UI 文化只读加载。 |
| `zh-Hant/UninstallTools.resources.dll` | zh-Hant 语言的 UninstallTools 卫星资源，按 UI 文化只读加载。 |
