# Windows 宿主和图标缓存复审

2026-12-26，基线 `7561e2e`，Windows x64，.NET SDK 8.0.428。复审覆盖宿主全部自有文件、图标缓存和本次新增的独立测试。只读核对前端消息格式、核心层方法签名、回收站清单更新和注册表预演行为。未运行浏览器、真实 UAC、安装软件扫描、卸载、清理或真实恢复。

## 缺陷复现与证据

- 对照基线构造同名的测试互斥锁。持有者尚未释放时，第二个句柄的 `createdNew=False`。释放所有权但保留句柄时，第三个句柄仍为 `createdNew=False`，同时 `WaitOne(0)=True`。旧逻辑只看创建标志，管理员子进程可能直接返回，随后父进程也关闭。独立测试还覆盖双线程等待、超时、无人接收的交接和遗弃锁。
- 按基线代码在限定输出目录内创建一个随机命名的单字节测试文件。执行 `File.Create` 后，捕获尚未开始，文件长度已经变成 0。新逻辑先在内存接收 PNG，再以 `CreateNew` 写入，原文件、硬链接和同名错误文件均不会被覆盖。
- 读取两个独立解析器可见，旧版 `--query --offscreen` 在 App 中会跳过单实例，在窗口中却会将第二个选项作为搜索词。新解析器将此输入判为缺参。第一次宿主测试运行中 57 项通过 56 项，尾点路径 `C:\dir.\test.png` 被 `GetFullPath` 提前折叠，原始输入检查失效。修复后保留失败用例并增加相对路径回归。
- 其余早期问题通过逐项代码检查定位。写入、提权、消息与恢复通过相同生产策略配合线程、文件夹和模拟委托验证。测试未向旧版或新版图形应用发送 RPC。

## 逐文件记录

文件名以 `src/OpenUninstall.Host/` 为基准。

| 文件 | 基线根因与处置 | 回归证据 |
| --- | --- | --- |
| `App.xaml` | 保留主窗口关闭即退出的 WPF 配置。将退出判定放在窗口关闭和系统会话结束之前，避免在写入中直接关闭。 | 对照 WPF 生命周期和下述状态测试，XAML 编译通过 |
| `App.xaml.cs` | 原来用创建标志推断所有权，锁失败只写日志并继续启动。现在等待并持有实际锁，失败中止，释放在 UI 线程进行。仅唤醒同会话、同进程名和主窗口标题的实例。会话结束时检查忙状态。Dispatcher 致命异常停止接收新工作。 | `NewInstanceAcquiresPreviouslyCreatedButReleasedMutex`、`AbandonedMutexReturnsOwnership`、`RestartSignalsReadinessThenWaitsForOldInstanceOrTimesOut` |
| `MainWindow.xaml` | 禁止外部文件拖入网页，保留窗口尺寸、图标和原生边框。 | Release、Debug XAML 编译 |
| `MainWindow.xaml.cs` | 旧版允许回环开发页访问正式消息桥、任意同源路径和子框架，加载失败也可能截图。正式版仅从程序包的 `wwwroot/index.html` 启动，固定完整入口和参数，禁用外部拖放、新窗口、子框架、网页权限、下载、外部协议和宿主对象。分离开发、管理员、预览及普通配置目录。页面必须导航成功且完成首次 `system.status` 请求，60 秒超时。观察预热异常，浏览器或主渲染进程退出时等待写入完成后以失败码退出。图标改为异步、最多四路提取，移除通配跨域响应和公共缓存。 | `ReleaseIgnoresEnvironmentAndPinsOneDocumentIncludingQuery`、`InvalidDeveloperOriginIsNeverTrusted`、`ScreenshotRequiresTrustedSuccessfulNavigation`、`IconHandlerRequiresExactEndpointAndOneId`；事件接线经过编译检查 |
| `OpenUninstall.Host.csproj` | 原先通配复制辅助器的任意同名前缀文件。限定三组辅助器的 exe、dll、deps.json、runtimeconfig.json。保留现有前端复制和本机调试构建方式。 | 全新限定输出中逐名比对 12 个辅助器文件，并确认 `wwwroot/index.html` 存在 |
| `../OpenUninstall.Core/IconCacheService.cs` | 原先仅识别部分 UNC 写法，提取会触及重解析点，缓存按应用 ID 复用过期结果。新增共享的 `LocalResourcePath`，先验证盘符和路径段，再逐层检查重解析点。图标改按条目弱引用缓存，限制图片长度、尺寸和可执行文件候选数，逐次释放原生句柄。BCU 持有的内存图标不由宿主释放。 | `RejectsNetworkDevicesAmbiguousSegmentsAndStreamsBeforeWriting`、`RejectsExistingJunctionAndMissingLeafBelowIt`、`IconCacheDoesNotReuseFailedEntryWhenSameIdIsReinstalled`、`IconCacheHandlesDamagedImageAndReleasesNativeIconFile` |
| `HostLifetime.cs`（新增） | 旧窗口允许强退，提权和退出可先于引擎占锁或在应答前发生。写入请求在首次异步等待前占位，直到应答处理结束。写入期间拒绝关闭、注销及重启。交接期间禁止新写入。管理员子进程打开互斥锁并用一次性命名事件报告就绪，再等旧实例释放。父进程等待就绪 15 秒，子进程等待所有权 30 秒，取消或启动失败时原窗口可继续使用。 | `WriteCoversBothSidesOfEngineAwaitAndBlocksExitEvenAfterFatalError`、`CancellationReopensGateAndSuccessfulRestartClosesItPermanently`、`OrdinaryClosePreventsNewWork`、`OrphanHandoffCannotStartInteractiveSession` |
| `MainWindow.Rpc.cs`（新增） | 原响应再次排队后立即关闭可能丢失应答，旧关闭入口在实际拒绝退出前已返回成功。现在校验消息来源和当前页面，拒绝并发重复请求号，在 UI 线程投递结果后再调度关闭，处理投递异常。卸载保留 `allowCritical:` 并提交 `planTokens:`。目录创建限于应用自身配置路径，资源管理器按系统绝对路径调用，文件使用 PIDL 选中。 | 对照 `web/src/lib/bridge.ts` 与 `BcuEngineService.UninstallBatchAsync` 签名，Release、Debug 编译；以下策略用例覆盖请求参数和写入前置条件 |
| `HostPolicy.cs`（新增） | 限定 Debug、非管理员、非自动化的回环开发页。开发和截图模式禁止卸载、清理、恢复、打开目录、复制和提权。拒绝空或重复 ID，令牌对象必须逐个精确匹配全部应用，禁止缺失、空值、重复或额外键。恢复仅接受最新列表中的对应类型与路径。预演绑定类型、路径和 SHA-256，刷新或尝试执行会消耗确认。写入前重新预演，冲突、繁忙、类型异常均禁止写入。 | `AutomationAndDebugCannotUseSideEffects`、`PlanTokensUseOrdinalKeysAndPreserveSelectedOrder`、`PartialAmbiguousOrMalformedPlansRejectEntireBatch`、`InvalidIdsAreNeverSilentlyDropped`、`MutationFlagsAreStrictBooleans`、`RecoveryRequiresMatchingRootKindAndFilename`、`RecoveryDoesNotApplyUnlessRequestedAndPreviewSucceeded`、`RestoreRequiresFreshSingleUsePreviewBoundToKindPathAndContents` |
| `StartupOptions.cs`（新增） | 统一解析，拒绝重复、缺值和交接冲突。保留 `--offscreen --theme ... --view ... --query ... --select ... --screenshot ... --delay ...`，延迟默认 2600 毫秒，范围 500 至 15000 毫秒。无截图路径的离屏启动在就绪并等待后退出。截图仅新建本地 PNG，故障记入崩溃日志，自动化失败返回非零状态并避免模态框。 | `ParserRejectsMissingDuplicateAndConflictingArguments`、`OffscreenMaintainsLegacyArgumentsAndOnlyWritesNewPng`、路径类参数化用例 |

独立工程位于 `src/OpenUninstall.Host.Tests/`。`OpenUninstall.Host.Tests.csproj` 直接链接三个无 WebView2 的宿主策略源文件并引用 Core。`HostLifetimeTests.cs` 使用线程与随机命名的内核对象。`HostPolicyTests.cs` 验证来源、参数和模拟预演。`HostPathTests.cs` 只在测试输出下创建随机命名目录、联接点、图标及模拟文件。没有改动原有测试，独立工程须单独运行。

## 限定验证结果

首次尝试复用共享还原文件时，BCU 资产缺少 win-x64 目标，出现 NETSDK1047。随后将中间文件和输出均隔离到 `out/host-audit`。协同编辑中曾遇到核心层 `LiveOwnership` 尚未落盘的 CS0246，后续已重新构建全部项目引用。

- 限定 Release x64 宿主构建通过，0 警告、0 错误。Debug x64 构建通过，0 错误。KlocTools、ObjectListView 和 UninstallTools 各报告 1 条 MSB3884，缺少 BCU 的 `ExtendedDesignGuidelineRules.ruleset`，未屏蔽。
- 独立宿主测试 62 项通过，0 失败、0 跳过。输出日志为 `out/host-audit/host-tests.log`、`host-build.log`、`host-debug-build.log`。本机使用已缓存的 NuGet 包，以下命令只验证宿主及其引用，不覆盖全套测试或发布构建。

```powershell
$out = Join-Path (Get-Location) 'out/host-audit'
$common = @('-p:Platform=x64', '-m:1', '-p:NuGetAudit=false',
    "-p:RestoreSources=$env:USERPROFILE/.nuget/packages",
    '-p:AppendTargetFrameworkToOutputPath=false', '-p:AppendRuntimeIdentifierToOutputPath=false')
dotnet test src/OpenUninstall.Host.Tests/OpenUninstall.Host.Tests.csproj -c Release @common --artifacts-path "$out/tests" "-p:OutputPath=$out/tests/bin/"
dotnet build src/OpenUninstall.Host/OpenUninstall.Host.csproj -c Release @common --artifacts-path "$out/release" "-p:OutputPath=$out/release/bin/"
dotnet build src/OpenUninstall.Host/OpenUninstall.Host.csproj -c Debug @common --artifacts-path "$out/debug" "-p:OutputPath=$out/debug/bin/"
```

## 集成后补验

宿主最初的固定最小高度会超过 552 像素高的工作区。真实采集还发现系统把请求的 1220×780 裁到 1220×620，把 1440×900 和 1920×1080 均裁到 1272×620。原脚本只检查最低尺寸、颜色和去重，28 张样本中 24 张尺寸不符仍未报错。

现在正常窗口将初始及最小尺寸限制在系统工作区，过窄窗口适配内容。只读离屏窗口按目标像素和 WPF 缩放设置下限，截图脚本逐张核对实际像素。新增 4 个工作区与 4 个 DPI 输入测试，宿主共 80 项。新包的 32 张截图均符合预期，含模拟 552 CSS 像素高度。每次等到状态、程序列表及恢复列表的消息返回，分辨率和时间见[截图记录](evidence/renders.json)。缩放使用 WebView2，未切换实体显示器 DPI。

## 首轮专项复核的边界

- 未启动 WPF 或 WebView2。真实导航和权限拦截、GPU 或渲染进程故障、脚本就绪、图标流、消息送达、离屏像素及自动化进程退出码仍需隔离环境验证。同步投递仅表示调用了 WebView2 发送接口，无法保证页面在退出前已消费响应。
- 未发起真实 UAC、跨账号提权、会话注销、真实多进程前置、剪贴板或资源管理器操作。交接事件表示子进程已打开锁，不能保证它稍后成功加载整个界面。异账号内核对象权限和强制终止场景未实测。
- 文件检查不覆盖检查后并发替换祖先目录的全部竞争。预演绑定选中的清单或注册表备份，未单独绑定批次下的每份外部载荷。正式执行前必须释放清单读取锁以便引擎逐项更新恢复状态，之后仍依赖核心层重新校验。未执行真实数据恢复或卸载。
- 仅验证了限定输出中的辅助器文件集合和入口存在性。未执行辅助器、签名、完整便携包、整套回归或发布。运行时明确拒绝未提供预演确认、旧版无令牌卸载请求、非本地或重解析点资源，以及覆盖现有截图文件。
