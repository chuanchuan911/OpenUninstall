# 原始 38 项核心测试复审

以 `7561e2e` 的 [CoreEngineTests.cs](../../src/OpenUninstall.Tests/CoreEngineTests.cs) 为清单。原有 38 个 `[Fact]` 均保留方法名和执行入口。**本次定向执行 35 项，全部通过，0 跳过**。第 5、8、20 项依赖本机应用清单，按分工仅审阅，由主任务在全套中验证。下表记录这些用例的断言范围，不把静态审阅计为通过。

## 写入和清理范围

- 原测试会在准备阶段删除固定的 `HKCU\Software\OpenUninstall\tests\v2_regbak` 等树，也会写入或清理共享沙箱下同名文件。现在每例都持有自己的 [TestEnvironment](../../src/OpenUninstall.Tests/TestEnvironment.cs)。它用完整 GUID 前缀独占创建临时目录，重定向进程的 `TEMP`、`TMP`、`OU_DATA_ROOT`、`OU_TRASH_ROOT`、`OU_BACKUP_ROOT` 和 `OU_LOGS_ROOT`，校验临时路径和沙箱规范化结果，结束后还原变量并清理本例目录。需要“沙箱外”的可写样本放在同一临时目录内、沙箱之外。
- 注册表按需在 `HKCU\Software\OpenUninstall\Baseline_<完整 GUID>` 下建树。仅在 `RegCreateKeyExW` 返回新建状态后才登记清理权，遇同名旧键即失败。兄弟键、清单中声称的键、缩写路径和六处内联 JSON 都随本例生成。双视图和合并视图用例另在 HKCU Classes 下独占创建 GUID 键，按对应视图清理。没有向已有软件键、用户真实值或机器级注册表写入测试数据。
- HKLM 删除拒绝测试保留原路径及 API。在短暂的同步调用内用 `RegOverridePredefKey` 将当前进程的 HKLM 指向专属 HKCU 树，先通过生产查询入口核实随机标记可见，最后解除重定向。固定的安装目录、命令和系统路径仍作为检查输入，可能读取文件属性或系统配置。没有对用户安装项或个人文件执行卸载、清理或恢复。
- 测试程序集禁用 xUnit 测试集合间的隐式并行，避免进程级环境和预定义键在类之间串用。保留每例内部创建的任务、线程与子进程。联接点使用系统 cmd 并禁用 AutoRun，先逐个非递归解绑。真实系统链接只用于路径判定或预演，可写目标使用夹具资源。
- 旧快照中有五份缺少现在必填的 `view`。只验证原输入会让缺字段的失败掩盖后续校验。保留这些输入及拒绝断言，再补上合法视图单独验证，根键不匹配场景另检查快照本身可读。

## 按基线顺序逐项核查

| 序号 | 测试方法 | 实际覆盖 | 局限与调整原因 |
| --- | --- | --- | --- |
| 1 | `SafetyGate_BlocksCriticalPathsAndTraversals` | 沙箱文件、Windows、盘根、Program Files、应用数据、近似前缀、越界及真实模式正反例。 | 依赖本机盘符可解析。独立 TEMP 增加层数，保留至少八次上跳并先断言落在该盘根的 Windows\System32。 |
| 2 | `SafetyGate_BlocksCriticalRegistryKeysAndContainers` | 系统键、Software 根、沙箱与伪前缀，Run 的默认值与命名值。 | 只判断策略，不读写 Run。保留完整键名与缩写、空值名和命名值的差异。 |
| 3 | `RegBackup_LosslessRoundTripAllTypesAndUtf8` | 真实两键九值的备份、删除、恢复，涵盖中文、默认值、可展开字符串、多字符串、整数位型和二进制。 | 原先先删固定 v2_regbak，可能毁掉同名数据。改用新树及私有中文备份文件。此项只核对可展开字符串的类型。 |
| 4 | `RollbackTrash_MoveAndRestoreDirFileAndRegValue` | 中文目录、12 KiB 文件、单个 .lnk 和整键备份。预演和执行均计三项，检查源消失、预演未回写、恢复后路径及键存在。 | 名称虽含 RegValue，清单实际用 regKey。保留整键及原计数，不推断单值恢复或内容逐字节一致。单独隔离回收站、来源和键。 |
| 5 | `BcuEngine_EnumeratesInstalledAppsIncludingMultipleSources` | 强制刷新 ListAppsAsync，至少十项且有可卸载项。 | 只审阅。依赖本机安装清单，不断言来源种数。真实枚举保留，缓存改落本例数据根，未发起卸载。 |
| 6 | `SafetyGate_BlocksExpandedCriticalContainersAndDefenseInDepthRegDelete` | 共享目录、包缓存、图片、回收站及备份、Classes、策略等红线。底层删除须拒绝两条完整 HKLM 路径。 | 保留 allowReal=true。临时重定向 HKLM 后验证新建的两棵模拟树仍在，不依赖系统权限恰好拦住删除。 |
| 7 | `SafetyGate_BlocksNtfsJunctionEscapeToWindows` | 真实联接点通往 Windows，真实和沙箱模式均拒绝 System32 下文件，解绑后链接消失、系统目录存在。 | 先非递归解绑系统链接。用同一位置重建指向沙箱外测试目录的联接点实测 RemoveDirectorySafe，额外验证目标哨兵内容。 |
| 8 | `BcuEngine_NeverAutoChecksJunkForStillInstalledApp` | 选择仍安装、有目录和注册表路径的 Win32 应用，按 ID 扫描，禁止默认勾选和放行活动目录下文件或目录。 | 只审阅。依赖可用 Win32 样本，空结果也能满足否定断言。仍经真实列表和扫描 API，绝不将扫描结果交给清理。 |
| 9 | `SafetyGate_BlocksBsodKernelDriversBootFilesAndCoreComMsiRegistry` | 驱动、启动与分页文件、系统安全组件、COM、MSI、厂商根键和两个具体应用子键。 | 只读安全判断。固定系统路径是匹配规则的输入，保留大小写和合法子键正例。 |
| 10 | `BcuEngine_ClassifiesDriversSystemComponentsAndRuntimesCorrectly` | 六个内存条目，Intel、NVIDIA、Realtek、WebView2 应为 critical，VC++ 为 caution，普通编辑器为 normal。 | 覆盖给定名称和语言样例。保留实际条目类型，不查找或启动对应程序。 |
| 11 | `RollbackTrash_BlocksTamperedManifestSavedPathOutsideBatch` | 篡改清单指向批次外文件，恢复必须失败一项、成功零项，目标不出现。 | 原 Windows\win.ini 路径用于预演。执行使用新建的沙箱外、批次外 win.ini，并核对原内容，避免错误实现移动系统文件。 |
| 12 | `SafetyGate_BlocksDeviceNamespaceUncAdsTrailingDotsAndRelativePaths` | 设备与 NT 前缀、卷 GUID、GLOBALROOT、UNC、ADS、尾随点空格、相对路径、短名和合法扩展盘符路径。 | 保留原有 PROGRA~1 存在性条件，未保证本机启用短名。只传入路径，不挂接网络共享。 |
| 13 | `SafetyGate_BlocksDirectoryContainingKernelDriverSysOutsideSandbox` | 在沙箱外新建目录和四字节 .sys，安全判断及 MovePathToTrash 均拒绝，源文件仍在。 | 保留 allowReal=true 和沙箱外来源。源与目标均位于本例私有目录，没有安装或加载驱动。 |
| 14 | `SafetyGate_BlocksMultiHopNtfsJunctionEscapeToWindows` | 两跳 NTFS 联接点经中间目录抵达 Windows，两种权限模式均须拒绝。 | 真实链接位于私有目录，检查路径后逐个解绑。该结构只覆盖特定的两跳顺序。 |
| 15 | `SafetyGate_BlocksRegistryDoubleSlashWow6432ClassesAndHkuAliases` | 重复反斜杠、Classes、WOW6432Node、VirtualStore、系统及当前 SID 别名，底层删除也须拒绝。 | 重复分隔符原样传给重定向后的删除入口。保留取得当前 SID 后才检查相应别名的条件。 |
| 16 | `RegBackup_LosslessRoundTripEmptyDefaultRegNoneMaxBitsAndSpecialKeyNames` | 两键八值，空默认字符串、空和非空 REG_NONE、全位一整数、原始环境变量、多字符串空元素、特殊字符子键及值名。 | 删除旧的预清理操作，所有字节、类型和特殊名称照旧。依赖 Windows 注册表及事务支持。 |
| 17 | `RegBackup_RestoreFailsClosedOnRelativePathEscapeAndInvalidSnapshot` | 格式 2 的相对路径 _evil 企图越界到同前缀兄弟键，合法首项后跟未知类型时也不得部分写入。 | JSON 与断言共用本例根名。保留旧输入并补测显式视图，越界样本同时补齐根记录，检查兄弟键和根键均未创建。 |
| 18 | `RollbackTrash_RestoreRefusesOverwriteExistingNewFilesAndTamperedBatch` | 真实移动后重建文件与目录，外加批次自引用、空 regValue 快照、未知类型。预演和执行均失败五项，新内容和备份保留。 | 用本例 HKCU 缩写路径取代固定 nullsnap。沿用旧清单和逐项计数，不涵盖并发改写。 |
| 19 | `BcuEngine_CommandParsingDangerousShellAndSilentFlagRules` | 逗号与空格路径解析、带引号 MSI GUID、Burn、NSIS、Squirrel 参数及 cmd 删除变体与正常 echo。 | 只解析或构造字符串，不运行示例命令。保留参数顺序、大小写和命令名边界。 |
| 20 | `BcuEngine_ProtectsStillInstalledAppInScanByNameAndRejectsStaleCleanAndExternalRestore` | 冷引擎按名称扫描已安装项，若有非注册表应用则按 ID 再查。过期 ID 清理必须失败一项，外部恢复预演须拒绝。 | 只审阅。非注册表分支取决于本机清单。清理参数仍为不存在的 ID 且禁用真实模式。外部路径在本例沙箱内、备份根外，另断言拒绝原因并非忙碌。 |
| 21 | `JobProcessRunner_RespectsPreCancellationAndReportsChildWaitTimeout` | 预取消不得启动，真实 cmd 父进程退出后，回环 ping 子进程在 500 毫秒期限内仍存活，必须报告超时且未完成。 | 保持 Job API、回环地址、四次 ping 和超时。实际启动禁用 cmd AutoRun 并指定系统 ping，避免 PATH 同名程序。未测试提权。 |
| 22 | `RollbackTrash_RestoreBlocksLeafJunctionEscapeAndRegKeyRootMismatch` | 恢复到叶联接点及快照根与清单不匹配，必须零成功、两失败，实际根不能落地。 | Windows 叶链接用于预演。执行指向本例沙箱外空目录，核对链接及目录、实际和声明两键。补齐视图后先验证快照可读再重试，排除纯格式拒绝。 |
| 23 | `SafetyGate_BlocksClassesSubtreeValuesOtherUserSidsOtherUserProfilesAndWowEdgeCase` | 关键文件关联子树和默认值、其他 SID、WOW 边界和相似前缀、跨账户目录与具体应用子目录、保留设备名。 | 保留模拟 SID 与固定字符串，只做安全判断及文件名清洗，未切换登录身份。 |
| 24 | `SafetyGate_BlocksLongPathOver260CharsThroughAncestorJunctionToWindows` | 超过 260 字符的路径经深层祖先联接点抵达 System32，保留长度和两种模式的拒绝断言。 | 实际创建长目录和联接点，系统路径只供解析。先非递归解绑，依赖文件系统及 mklink 长路径能力。 |
| 25 | `RollbackTrash_SameVolumeLockedFileLeavesDirectoryCompletelyIntact` | 同卷文件以 FileShare.Read 持有，移动必须失败、返回空保存路径，锁定文件仍在，未锁定兄弟文件的内容保持原样。 | 源和目标位于本例同一目录树。未运行伪 EXE，未核对锁定文件内容或测试跨盘复制。 |
| 26 | `RegBackupAndTrash_FailsClosedOnCorruptedSnapshotsInvalidViewEmptyKeysAndMismatchedRegValue` | 空键集、Registry999、空字符串负载，及清单中的值名错配和空二进制。预演与执行均拒绝两项且不创建目标键。 | 三份 JSON、两项清单和断言共用唯一目标。空键集与空负载保留缺视图原件并用合法视图复测，错误视图仍原样输入。 |
| 27 | `BcuEngine_BlocksPowerShellDeleteAndClassifiesSystemComponentsAsCritical` | PowerShell 删除别名和合法 Scoop 命令、裸 msiexec.exe 解析、SystemComponent 及 SystemApps 的 critical 分类。 | 保留合成条目与 Windows 路径，不运行卸载命令，不证明完整执行计划获准。 |
| 28 | `BcuEngine_PruneNestedSelectionsDeduplicatesAndDoesNotSwallowUnderBlockedParent` | 目录和键值乱序、重复、受阻父项、同前缀兄弟、注册表别名与值、同路径授权冲突及两个含 NUL 的坏路径。 | 仍调用 PruneNestedSelections，保留六项和四项结果、覆盖 ID 及阻止态。合成 DTO 的 Raw 为空，未执行清理。 |
| 29 | `SafetyGate_BlocksExplorerShellMenuContainersAndFailsClosedOnCircularReparsePoints` | 资源管理器菜单容器与合法子项，循环和悬空链接，卷 GUID、GLOBALROOT、多跳，解析失败返回空值，清单内源或目标越界均失败。 | 预演保留原卷路径，执行前将同一卷 GUID 类型的悬空联接点改指本例 TEMP 下不存在的目录。保留卷号查询后备值和特定链接可建时的分支，通过不代表所有平台分支都已执行。 |
| 30 | `BcuEngine_HardensPowerShellScoopChecksAndExampleComOfflineParsing` | 编码、变形、嵌套命令、.NET 删除、Scoop 注入和伪装，合法包名 rm、全局参数及离线 .com 路径、相对参数分界。 | 保留 PowerShell 和 cmd 文本、ApplicationUninstallerEntry 与解析结果。只做分类和解析，不访问示例远端脚本或运行命令。 |
| 31 | `RegBackup_PersistsAndRestoresExplicitRegistry32AndRegistry64Views` | 沙箱两视图备份的字段、文本、中文和整数往返，真实 CLSID 两视图的独立存在性、删除、恢复和默认字符串。 | 普通 HKCU 软件树可能共享，另在对应视图独占创建随机 CLSID。仅写测试字符串，无 COM 服务器注册。需要 x64 Windows 和注册表事务。 |
| 32 | `SafetyGate_ClassifiesReparseTagsAndProtectsInstallShieldLogsAndStartupContainers` | 重解析标签分类，真实目录与 NTFS 挂载点标签，InstallShield、启动目录、公共桌面和日志保护。 | 云占位与 AppExecLink 用标签常量，未访问云文件。联接点和受保护的日志路径仅指向本例资源。 |
| 33 | `BcuEngine_DisablesSteamSilentDestructiveModeAndProtectsCoreStoreAndOculusApps` | 检查 Steam 参数补全不生成 /silent，六个核心商店包分类为 critical，Oculus 样例为 caution。 | 只传入合成应用信息，未启动 Steam、商店或 Oculus。结论限于列出的名称和包标识。 |
| 34 | `RegBackup_DetectsAmbiguousHkcrMergedKeys` | 两条非 HKCR 输入和仅在 HKCU Classes 存在的 ProgID 均不应误判为合并歧义。 | 改用独占的完整 GUID ProgID，不写 HKLM。没有构造机器和用户两侧同时存在的正例。 |
| 35 | `CrossProcessMutationGuard_EnforcesExclusiveOwnershipAcrossThreadsAndRecovers` | 独立线程持有真实命名互斥锁，另一线程非阻塞竞争失败，释放后可重新获取。 | 保留线程、信号、超时和随机 Local 锁名。验证线程间竞争，未启动第二个进程或占用生产写锁。 |
| 36 | `AuditLogService_AppendsValidStructuredJsonlAndCrashLogsConcurrently` | 八个 Task.Run 写审计，等待后逐行解析八条 JSON，核对动作、正 PID 和模拟崩溃文本。 | 保留并发压力及真实日志 API，日志进入独立目录。未覆盖进程间并发、记录顺序或每条负载的唯一性。 |
| 37 | `BcuScanners_ShortcutSteamAppIdBoundaryAndCommonDriveSkipsReparsePoints` | Steam ID 73 的正反边界，反射调用真实递归扫描器，命中普通目录且结果不含链接和链接外目标。 | 两个目录均由本例创建，目标位于扫描根外。验证返回结果，不据此推断所有磁盘访问或所有扫描器行为。 |
| 38 | `BcuEngine_IsSharedOrAncestorOfInstalledApp_DetectsParentAndSameRootWithoutFalseSiblingHit` | 两个安装根的父目录、同目录命中并返回冲突名称，两个近似前缀兄弟目录不命中。 | 保留规范化字符串和原 API，不创建这些目录，也未覆盖运行中所有权变化。 |

## 定向验证记录

2026-12-26，Windows x64，.NET SDK 8.0.428，.NET 8.0.34。将相关项目、依赖源码和图标复制到全新 GUID 临时目录，排除原来的 bin 和 obj。外层同样隔离两个临时变量和四个 OU 根，并将 CLI 工作目录及包缓存放进副本所在的临时树。依赖从本机 NuGet 缓存离线还原。仅在副本运行 `dotnet test`，使用 Release、x64、单节点构建和精确方法名白名单。白名单由上述基线方法去掉第 5、8、20 项后，以 `FullyQualifiedName=OpenUninstall.Tests.CoreEngineTests.<方法名>` 用逻辑或连接。没有运行全套或 E2E，也未占用生产全局写锁。

首轮 30 项通过，5 项失败。4 项在递归清理含联接点的目录时抛出拒绝访问，改为先对链接本身执行非递归解绑。另 1 项原本固定上跳八层，内外两层隔离后落在用户目录下的同名路径。现在保留至少八次上跳，并独立核实目标确为盘根下的 Windows 系统目录。修正后连续三轮均为 35 项通过，逐一核对 TRX 中的方法名与白名单。未发现原断言因引擎修改而失败，未修改生产代码。

这些结果只涉及本次 Windows 环境和运行时实际进入的分支。目录与注册表回收依赖测试进程正常执行清理。强行终止进程可能留下测试资源，后续运行会另建新资源，绝不通过预删旧树来重用名称。
