# 主链路与验收工具逐文件复核

本表记录集成时的核对点。BCU 其他文件按[工厂与辅助器](bcu-providers.md)、[扫描器](bcu-scanners.md)和[共享库](libraries.md)分列。另见[宿主](host.md)、[命令行](cli-process.md)、[前端](web.md)和[资源](resources.md)。每条路径均相对仓库根目录。最终计数与实验边界以 [TEST-REPORT](../../TEST-REPORT.md) 为准。

## 从界面到可恢复的写入

| 文件 | 复核与整改 | 主要证据 |
| --- | --- | --- |
| `src/OpenUninstall.Core/BcuEngineService.cs` | 来源错误与条目保存在同一快照。首次及后续任务重新核对单一实例。全局锁、会话锁和实例锁串行写入。执行未决则停止批次。清理前重新读取所有启用来源，保留初次扫描范围，无完整归属证据时暂停 | EngineRecheckTests、JunkSelectionAuditTests、E2E 5/7/8/10 |
| `src/OpenUninstall.Core/Models.cs` | 展示命令与确认令牌来自后端。执行文件、参数、指纹和扫描范围只在进程内使用。结果区分超时、取消、待核实与失败 | EnginePlanAuditTests、JunkSelectionAuditTests、Web 交互 |
| `src/OpenUninstall.Core/UninstallPlan.cs` | 生成预览与执行的共同计划。产品、模式、权限、范围、登记信息及文件内容绑定。拒绝静默替换目标和把局部删除扩大为整个目录 | EnginePlanAuditTests、UninstallIdentityTests、EngineRecheckTests |
| `third_party/bcu/source/UninstallTools/Uninstaller/MsiCommandIdentity.cs` | 验证单个系统 MSI 产品操作数，对照可信记录并限定卸载语义，不能只凭一个 GUID 推断产品 | UninstallIdentityTests |
| `src/OpenUninstall.Core/ExecutableObservation.cs` | 在有效本地文件句柄上读取卷、文件 ID 和时间。缓存只用于预览。启动前重读内容并在系统接管映像前限制写入与替换 | EngineRecheckTests、EnginePlanAuditTests、进程测试 |
| `src/OpenUninstall.Core/JobProcessRunner.cs` | 优先挂起启动并绑定 Job，无法确认进程树结束时不报告成功。释放文件句柄后再恢复启动器，允许卸载器自删 | CliAndProcessAuditTests、真实 NSIS |
| `src/OpenUninstall.Core/LiveOwnership.cs` | 在用程序名称、包身份、注册表树、安装目录双向重叠、COM 叶键与启动项原始目标复核 | EngineRecheckTests、JunkSelectionAuditTests、StartupIdentityTests |
| `src/OpenUninstall.Core/JunkSelectionPolicy.cs` | 同物的证据按风险较高一方合并。未选中或受保护的子项阻断父容器。文件、键和值均记录扫描快照 | JunkSelectionAuditTests、StartupIdentityTests |
| `src/OpenUninstall.Core/StartupIdentity.cs` | 具名启动值复查类型及原命令，快捷方式锁定后验证目标和原内容。不能借用新对象授权 | StartupIdentityTests |
| `src/OpenUninstall.Core/SafetyGate.cs` | 划分路径、卷、驱动与注册表保护范围。对离线项、链接、枚举超限及无法读取的对象保守处理 | SafetyGateAuditTests、CoreEngineTests |
| `src/OpenUninstall.Core/RecoveryJournal.cs` | 先持久化准备记录再移动或提交注册表操作。记录完成状态，已知未生效的项目撤销记录，注册表副本只清理本次独占创建的文件 | RecoveryAuditTests、RecoveryRecheckTests、独立进程中断 |
| `src/OpenUninstall.Core/RegBackupService.cs` | Windows 注册表原始类型、名称、视图、完整树、冲突和事务边界。备份读取失败不允许据此删除 | RegistryAuditTests、RecoveryIntegrityTests |
| `src/OpenUninstall.Core/RollbackTrashService.cs` | 验证清单及负载真实位置，预演不写，冲突保留双方，逐项提交状态。恢复前把已验证的内容指纹传给移动层 | RecoveryIntegrityTests、RecoveryRecheckTests、E2E 4/9 |
| `src/OpenUninstall.Core/Fingerprint.cs` | 使用区分长度的名称、对象类型、相对路径、内容和命名流摘要。保留原格式，复用同一字节顺序核对跨盘句柄 | TransferAuditTests、RecoveryRecheckTests |
| `src/OpenUninstall.Core/VerifiedTransfer.cs` | 同卷失败不递归删除。仅不同卷才暂存复制。锁住两端后比对原始记录和副本，确认发布对象后才移除源 | TransferAuditTests、TransferMetadataTests |
| `src/OpenUninstall.Core/TransferMetadata.cs` | 复查真实文件 ID、目录成员、属性与时间。跨卷无法保留命名流、自定义 DACL、硬链接或特殊属性时拒绝 | TransferMetadataTests、RecoveryRecheckTests |
| `src/OpenUninstall.Core/IconCacheService.cs` | 限定本地资源及祖先，阻止离线项，按条目缓存懒加载，释放原生图标句柄。目录和候选程序只在请求时尝试 | HostPathTests、InventoryPerformanceTests |
| `src/OpenUninstall.Core/AuditLogService.cs` | 结构化日志字段按名称和类型白名单保留。来源未完成时写入的是失败数量。只读清单返回提示，写入前复查单独记审计 | CliAndProcessAuditTests、E2E |
| `third_party/bcu/source/KlocTools/Tools/SerializationTools.cs` | 默认序列化复用动态程序集，过滤连续非法 XML 字符并保留有效代理对 | LibraryAuditTests、长循环与独立缓存复测 |
| `third_party/bcu/source/UninstallTools/Factory/InfoAdders/InfoAdderManager.cs` | 快速模式不提前执行三个图标解码器。命令与展示字段分开合并 | HostPathTests、BcuProviderAuditTests |
| `third_party/bcu/source/StoreAppHelper/Program.cs`、`third_party/bcu/source/StoreAppHelper/AppManager.cs`、`third_party/bcu/source/UninstallTools/Factory/StoreAppFactory.cs` | 查询完成后附带条数，拒绝未结束、条数不符或重复包。元数据解析失败时保留受保护身份。删除后再次向当前用户包管理器查询 | InventoryDiagnosticsTests、BcuProviderAuditTests、真实只读清单 |

命名流核对依据 [FindFirstStreamW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-findfirststreamw) 与 [FindNextStreamW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-findnextstreamw) 的枚举语义。程序文件观察通过 [FILE_ID_INFO](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_id_info) 与 [FILE_BASIC_INFO](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_basic_info) 读取身份和改变时间。缓存修复参考 [XmlSerializer 的动态程序集说明](https://learn.microsoft.com/en-us/dotnet/api/system.xml.serialization.xmlserializer?view=net-8.0#dynamically-generated-assemblies)。指纹用于检查变化和意外损坏，无法验证恶意重写后的来源。

## 测试逐项定位

| 文件 | 隔离与验收重点 |
| --- | --- |
| `src/OpenUninstall.Tests/CoreEngineTests.cs` | 保留原始 38 项。核对沙箱路径层数、注册表重定向和真实读取边界 |
| `src/OpenUninstall.Tests/TestEnvironment.cs` | 独占创建 GUID 路径、注册表视图以及进程环境还原。禁止并行改动进程级重定向 |
| `src/OpenUninstall.Tests/BcuProviderAuditTests.cs` | 清单合并、同名应用、来源与命令一致、辅助器参数，另由辅助工程启用条件编译部分 |
| `src/OpenUninstall.Tests/BcuScannerAuditTests.cs` | 运行时发现、名称样本、直接路径、共享位置、联接点和异常隔离 |
| `src/OpenUninstall.Tests/CliAndProcessAuditTests.cs` | 沙箱进程、显式参数、锁、退出码和审计字段 |
| `src/OpenUninstall.Tests/EnginePlanAuditTests.cs` | 同一份预览与实际参数、扫描范围、静默策略及两个互斥锁 |
| `src/OpenUninstall.Tests/EngineRecheckTests.cs` | 模拟注册、身份变化、后验与重启提示。未实际卸载厂商软件 |
| `src/OpenUninstall.Tests/InventoryDiagnosticsTests.cs` | 模拟来源超时、失败与部分输出。商店查询缺失末行、错误计数、重复包和确认空清单 |
| `src/OpenUninstall.Tests/InventoryPerformanceTests.cs` | 只读真实扫描、缓存一致性、内存和句柄。采样只记录聚合数 |
| `src/OpenUninstall.Tests/JunkSelectionAuditTests.cs` | 父子选择、重装、COM 服务端变化、原始来源、范围和旧结果失效 |
| `src/OpenUninstall.Tests/LibraryAuditTests.cs` | 路径边界、PE 和元数据、缓存序列化程序集次数与 XML 字符 |
| `src/OpenUninstall.Tests/RecoveryAuditTests.cs` | 批次中断、占用目标、联接点及共享目录保护 |
| `src/OpenUninstall.Tests/RecoveryIntegrityTests.cs` | 清单写入失败、字节变化、备份损坏、冲突恢复与重试 |
| `src/OpenUninstall.Tests/RecoveryRecheckTests.cs` | 命名流、子目录锁、遗留副本、状态补记、权限和特殊文件名 |
| `src/OpenUninstall.Tests/RegistryAuditTests.cs` | 格式及树完整性、原始类型、视图、冲突和受限权限。只操作临时测试键 |
| `src/OpenUninstall.Tests/SafetyGateAuditTests.cs` | 重解析点、驱动、保护路径、遍历上限和注册表例外 |
| `src/OpenUninstall.Tests/StartupIdentityTests.cs` | 模拟启动项枚举、来源变更、重复证据与文件和注册表观察值 |
| `src/OpenUninstall.Tests/TransferAuditTests.cs` | 真实跨盘和单卷复制路径。核对移动前变化、原件与副本同时变化、锁、冲突、索引属性和暂存目录显式或受保护的访问规则 |
| `src/OpenUninstall.Tests/TransferMetadataTests.cs` | 元数据拒绝边界、属性、路径替换和内容原样往返 |
| `src/OpenUninstall.Tests/UninstallIdentityTests.cs` | 包管理器及 MSI 唯一目标、禁止任意目录接管、退出码与重启 |
| `src/OpenUninstall.Host.Tests/HostLifetimeTests.cs` | 单实例、提权交接和未完成任务的窗口关闭策略 |
| `src/OpenUninstall.Host.Tests/HostPathTests.cs` | 路径、图标句柄、懒加载、离线文件、预演绑定与启动参数 |
| `src/OpenUninstall.Host.Tests/HostPolicyTests.cs` | 入口来源、消息权限、只读模式、错误与恢复操作约束 |
| `src/OpenUninstall.ProviderAudit.Tests/RuntimeDependencyTests.cs` | 实际帮助程序的依赖、运行时与 Oculus 清单兼容性 |
| `web/src/components/useReviewPage.tsx` | 每页展示 25 个候选，提交和总数仍按全量决策 |
| `web/src/types.ts` | 核对计划、风险、操作结果、还原和宿主 RPC 数据字段 |
| `web/tests/dom.tsx` | 模拟浏览器尺寸与消息桥。样本边界见前端专题 |
| `web/tests/large-list.bench.ts` | 大列表搜索、复选、翻页和交互耗时，保留断言 |
| `web/tests/large-list.sample.json` | 历史固定数据，与本次复跑结果分开保留 |

## 编译、打包与发布

| 文件 | 检查点 |
| --- | --- |
| `OpenUninstall.sln` | Debug / Release 的 x64 平台、11 个引用项目及 3 个测试工程 |
| `src/OpenUninstall.Core/OpenUninstall.Core.csproj` | 目标框架、固定版本、BCU 引用和测试程序集可见性 |
| `src/BcuHelpers.targets` | 构建时复制三个帮助程序每个四个入口文件，采用当前架构及配置 |
| `src/OpenUninstall.Tests/OpenUninstall.Tests.csproj` | 核心、CLI、实际辅助文件与串行测试 |
| `src/OpenUninstall.Host.Tests/OpenUninstall.Host.Tests.csproj` | 链接宿主实际策略文件，单测不会发起提权 |
| `src/OpenUninstall.ProviderAudit.Tests/OpenUninstall.ProviderAudit.Tests.csproj` | 启用 PROVIDER_HELPERS，复用公共用例并引用三套辅助器 |
| `tools/build.mjs` | 前端冻结依赖、单次解决方案构建、明确依赖集合、临时目录与旧版本保留 |
| `tools/audit-inventory.py` | 基线并集、项目静态求值、动态入口、Web 可达性、按字节散列和专题索引 |
| `tools/check-resources.py` | 核对 RESX、图标、SVG 与未打包归档，原版两个错误可复现 |
| `tools/verify-portable.py` | 核对文件集合、归属声明、PE 图标、运行时依赖与 ZIP 内容 |
| `tools/tests/test_verify_portable.py` | 故意删减、改写、增加文件及异常 ZIP 的拒绝路径 |
| `tools/test-e2e.mjs` | 调用指定包内的 CLI。按本轮独立 ID 操作安装、残留、互斥、备份、还原和清场 |
| `tools/fixture-nsis/fixture.nsi` | 测试安装器只使用专属路径和当前用户注册。覆盖退出但未移除与只删登记的情况 |
| `tools/fixture-recovery/InterruptedProcess.cs` | 只载入指定包的 Core 和 CLI，子进程在三种动作后退出，校验冲突、重试和归属后清场 |
| `tools/test-crash.ps1` | 限制 Windows x64，内存编译子进程夹具并返回证据 |
| `tools/test-render.ps1` | 只读原生宿主、虚构应用、主题和缩放矩阵、图片差异、日志和临时键清理 |
| `tools/measure-startup.ps1` | 新进程只读预览，配对比较新建和复用 WebView2 数据目录。计时拆开窗口首次空闲与收到三类初始响应后退出，记录宿主散列 |
| `.github/actions/verify-windows/action.yml` | 共享 Windows 工具链、三工程、前端和验包门禁 |
| `.github/scripts/Test-PortablePackage.ps1` | 工作目录隔离、字节比对、ZIP 解压后 NSIS 和中断恢复、结果散列 |
| `.github/scripts/check-ci.py` | 离线语法、顺序、参数、无筛选和最小权限约束 |
| `.github/workflows/ci.yml` | 只读检出，调用共同验证动作 |
| `.github/workflows/release.yml` | 标签格式、发布权限隔离和已测 ZIP 的 SHA-256。未触发 |
| `.gitignore` | 排除生成输出、本机备份与日志，清单与脱敏证据另行保存 |
| `README.md`、`SECURITY.md`、`CONTRIBUTING.md` | 对照真实参数、界面和保护行为，区分备份和完整软件恢复 |
| `NOTICE`、`LICENSE`、`THIRD_PARTY.md` | BCU 改动与许可归属、运行时及前端材料，详见 notices.md |

已对照同名源文件逐项验证随包的 19 份第三方材料，具体文件与检查位置见 [notices.md](notices.md) 和包验证记录。没有执行仓库中不参与产品的历史二进制。

## BCU 入口工程与旧版界面文件

下表对照 Release x64 求值、项目 XML、实际输出和验包文件表。旧图形界面的 PNG 只由项目默认的 None 项拾取，已查文件签名、尺寸与 PNG 块 CRC，未进入测试 ZIP。UninstallTools 已排除对应控件和旧资源集合。

| 路径 | 复核点 | 交付结果 |
| --- | --- | --- |
| `third_party/bcu/source/OculusHelper/OculusHelper.csproj` | 无 WinForms 的控制台入口，引用 KlocTools，不再需要旧服务控制和 JSON 库 | 只读清单入口 |
| `third_party/bcu/source/SteamHelper/SteamHelper.csproj` | 控制台入口与 KlocTools，使用 steam.ico，对照 x64 运行清单 | 交互入口，拒绝静默参数 |
| `third_party/bcu/source/StoreAppHelper/StoreAppHelper.csproj` | StoreAppHelper.Program、icon.ico、Windows SDK 运行时清单 | 查询和受限卸载 |
| `third_party/bcu/source/UninstallTools/UninstallTools.csproj` | 关闭 WinForms，移除 Controls、Dialogs、旧 Resources，保留本地化和固定 WMI 版本 | 工具库，运行时另验 |
| `third_party/bcu/source/SteamHelper/Properties/launchSettings.json` | 仅开发启动配置，参数 list /info | 不随包 |
| `third_party/bcu/source/UninstallTools/SimplifiedClassDiagram.cd` | XML 根为 ClassDiagram，历史发现流程说明，不能作为现行调度依据 | 不随包 |
| `third_party/bcu/source/UninstallTools/Resources/add.png`、`third_party/bcu/source/UninstallTools/Resources/minus.png` | 76×76 旧图标 | 不随包 |
| `third_party/bcu/source/UninstallTools/Resources/app.png`、`third_party/bcu/source/UninstallTools/Resources/arrow.right.png`、`third_party/bcu/source/UninstallTools/Resources/delete.png` | 50×50 旧图标 | 不随包 |
| `third_party/bcu/source/UninstallTools/Resources/folder.open.png`、`third_party/bcu/source/UninstallTools/Resources/link.png` | 50×50 旧图标 | 不随包 |
| `third_party/bcu/source/UninstallTools/Resources/page.copy.png`、`third_party/bcu/source/UninstallTools/Resources/page.duplicate.png` | 50×50 旧图标 | 不随包 |
