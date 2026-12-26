# CLI、进程等待与本地日志复审

2026-12-26，Windows x64，.NET SDK 8.0.428。基线为 `7561e2e`，结果来自共享工作区的 Release x64 定向构建。只使用合成应用列表、临时 GUID 文件夹和短时本机进程。没有调用真实软件的卸载器，没有扫描或清理用户资料，没有写入真实注册表，没有运行整套 E2E。

## 逐文件核对

| 文件 | 审查内容与处理 |
| --- | --- |
| `src/OpenUninstall.Cli/Program.cs` | 原入口同时解析命令、选择目标、调用服务、写审计。现只设置 UTF-8、绑定标准输出与错误流、返回命令退出码。 |
| `src/OpenUninstall.Cli/OpenUninstall.Cli.csproj` | 检查目标框架、x64、版本、Core 引用及 BCU helper 复制。只新增对测试程序集的内部可见性。 |
| `src/OpenUninstall.Cli/CliOptions.cs` | 新增按子命令验证的解析器。拒绝无效值、未声明参数、重复单值选项、冲突模式、相对路径与通配符。`--select` 可重复。 |
| `src/OpenUninstall.Cli/CliApplication.cs` | 新增命令分发、预演、目标唯一性、授权、逐路径选择、计划令牌传递、取消等待、错误和退出码处理。保留列表、残留、历史以及原有成功结果字段。 |
| `src/OpenUninstall.Core/JobProcessRunner.cs` | 复核命令行、挂起启动、Job 分配、Toolhelp 快照、父进程与后代、PID 复用、UAC 分支、超时、取消、句柄释放。普通与提权路径共享等待判断。 |
| `src/OpenUninstall.Core/AuditLogService.cs` | 复核 JSONL、崩溃日志、并发写入和近期记录读取。限制字段及类型，核实路径与文件句柄，锁超时放弃追加，读取时只保留末尾所需行数。 |
| `src/OpenUninstall.Tests/CliAndProcessAuditTests.cs` | 新增隔离测试集合。每例配置独立的 `OU_DATA_ROOT`、`OU_LOGS_ROOT`、`OU_BACKUP_ROOT`、`OU_TRASH_ROOT`，结束时恢复环境并清理。 |

另只读核对了 Core 的 `Models.cs`、`UninstallPlan.cs`、`BcuEngineService.cs`、`SafetyGate.cs`、`RollbackTrashService.cs` 和 `RegBackupService.cs`，并对照宿主 `MainWindow.xaml.cs`、`App.xaml.cs`，原测试 `CoreEngineTests.cs`、测试项目引用、`tools/test-e2e.mjs` 和 README 示例。测试项目对 CLI 的引用、恢复结果的 `Busy` 字段及引擎计划接口由主代理维护。

## 复现与回归依据

| 问题 | 基线观察与原因 | 整改后验证 |
| --- | --- | --- |
| 同名误选 | 从基线源文件提取原 `FirstOrDefault` 表达式在内存中运行。两条大小写不同的同名记录具有不同 GUID，交换顺序即改变命中的 ID。未实际执行卸载。 | `SameNameNeverPicksFirst_ExactIdAndOptionalNameMustAgree` 验证顺序无影响，歧义、重复 ID 和名称不符时不调用执行器。唯一 ID 只传对应目标和对应令牌。 |
| 参数误用 | 基线二进制 `version --unknown` 返回 0，顶层 `--help` 返回 2。原循环没有默认拒绝分支，还可吞掉下一个开关作为值。 | `InvalidArgumentsNeverStartAnEngine` 的 16 组输入均为 2。帮助为 0，缺少真实操作授权为 3，均在扫描前处理。 |
| 预演与高危控制 | 源码核对发现预演前便要求真实权限，输出不含最终命令，`--force-critical` 没有验证交互模式。 | 合成计划的原始命令与最终命令刻意不同。两种模式均输出所选计划，拒绝缺令牌、计划被拒、未知风险和未显式交互的高危请求，强制选项不能覆盖受保护组件。 |
| 显式清理范围 | 基线只支持全体默认项，无法准确指定手动勾选项。 | `ExplicitCleanUsesOnlyTheNamedPaths_WithoutAddingDefaults` 和 `AnySelectionConflictRejectsTheWholeBatch` 覆盖文件、目录、注册表键、默认项、大小写、部分匹配、重名、ID 冲突、重复、受保护、值、启动项与进程。任一冲突均不调用清理器。 |
| 恢复路径与并发 | 基线 CLI 直接调用底层恢复服务。根目录外的空 `manifest.json` 被接受，预演退出 0。 | 改用 `RestoreRecoveryAsync`。外部清单和注册表备份均拒绝。锁占用返回 4，释放后预演返回 0，存在同名新文件时返回 1。每次通过入口校验的恢复只产生一条审计。 |
| 零超时及子进程 | 基线零超时仍运行写标记的临时命令。父进程退出后仍有子进程时，300 ms 超时结果带有退出码 0。Job 分配失败时旧路径不等子进程。 | 零超时和预取消均不启动。启动后取消等待，进程照常写出结束标记。Job 与无 Job 两条路径的活动子进程均导致 `Completed=false, TimedOut=true, ExitCode=-1`。正常结束的进程树保留父进程真实退出码 7。 |
| 计划路径被二次展开 | 基线输入含临时变量占位符的绝对路径，变量值为 `cmd`，原本不存在的字面路径实际启动了只执行 `exit 7` 的进程。 | `ApprovedAbsoluteExecutableIsNotExpandedAgain` 确认字面路径找不到时拒绝启动。引擎负责解析环境变量，Runner 不再二次展开，不按当前目录或 PATH 搜索。兼容的裸命令 `cmd` 和 `msiexec` 固定解析到系统目录。 |
| 日志隐私和硬链接 | 基线审计写入测试口令、应用名和备份路径，崩溃日志含测试令牌和完整路径。把审计文件硬链接到单行临时文件后，该文件变为两行。 | 新测试验证未知字段、嵌套对象、原始错误、路径与口令不落盘，保留布尔状态、数字计数、受限类型及十六进制应用 ID。审计与崩溃日志遇硬链接不写，近期记录也不读取该文件。原并发日志测试继续通过。 |

## 接口和退出码

- `oucli uninstall --target <名称>` 按不区分大小写的完整名称匹配。`--id <ID>` 按原样精确匹配，可单用或与名称同用。两者同用时必须指向同一项。列表文本包含 ID，同名拒绝时 JSON 提供 `candidates`。
- 默认使用 `SilentPlan`，`--interactive` 使用 `StandardPlan`。预演返回 `command`、`modeLabel`、`allowed`、`reason`、风险、注册表备份和权限提示。执行传入本次刷新选定的唯一 ID 与 `planTokens[id]`，由引擎再次核对。独立两次 CLI 调用之间不会持久保存令牌。
- 所有真实操作均需 `--apply --allow-real`。可执行的高危卸载还需 `--force-critical --interactive`。取消、超时、状态不确定、缺失或错配结果不会报告成功。
- `oucli clean --target <名称> [--select <完整路径>]... [--apply --allow-real] [--json]`。按本次扫描的 `Path` 原样进行不区分大小写的完全匹配，不做路径折叠、前缀匹配或注册表别名转换。指定路径只接受唯一且 `SafetyAllowed=true` 的 `dir`、`file` 或 `regKey`。未传时保留 `DefaultChecked && SafetyAllowed`。预演和冲突响应包含 `selectedItems`、`selectedIds`、`conflicts`、`items`。
- `restore` 依据清单名区分 `batch` 与 `regBackup`，由引擎持锁、校验根目录与真实路径、执行和审计。CLI 不再重复持锁或追加日志。
- 退出码 0 表示成功或有效预演，1 表示未找到、执行失败、恢复冲突或部分失败，2 表示命令或语法错误，3 表示权限、安全或选择拒绝，4 表示互斥冲突。恢复使用 `Busy`。卸载和清理沿用引擎现有并发错误前缀。

## 测试结果与边界

共享工作区初次使用 `--no-restore` 时第三方缓存缺少 win-x64 目标。改用 GUID 临时构建目录并还原后，一度因并行整改中的恢复模块尚未补齐接口而未能编译。接口完成后，使用以下筛选重跑，不改原测试。

```powershell
$artifacts = Join-Path ([IO.Path]::GetTempPath()) ("OU_CliBuild_" + [guid]::NewGuid().ToString("N"))
$filter = "FullyQualifiedName~OpenUninstall.Tests.CliAndProcessAuditTests|FullyQualifiedName=OpenUninstall.Tests.CoreEngineTests.JobProcessRunner_RespectsPreCancellationAndReportsChildWaitTimeout|FullyQualifiedName=OpenUninstall.Tests.CoreEngineTests.AuditLogService_AppendsValidStructuredJsonlAndCrashLogsConcurrently"
dotnet test src/OpenUninstall.Tests/OpenUninstall.Tests.csproj -c Release -p:Platform=x64 --nologo --artifacts-path $artifacts -p:NuGetAudit=false --filter $filter -v minimal -m:1 -p:BuildInParallel=false
```

- 首次 38/38 通过后有一次并行复跑为 37/38。另一个 `oucli` 运行期间，持锁夹具未能在 1 秒内取得全局互斥锁，失败发生在准备阶段。现仅给夹具留出 30 秒等待外部操作结束，CLI 仍以 0 毫秒尝试持锁，原来的 4、0、1 退出码断言和审计条数断言均保留。
- 最终 **38 项通过，0 失败，0 跳过**。含新增的 36 个测试项和原有 2 项。仅运行上述筛选。该构建未做 NuGet 漏洞审计。
- 独立执行编译产物 `oucli.exe` 的 8 次调用均符合预期。依次为帮助 0、未知参数 2、通配符 2、缺少真实权限 3、目录外清单 3、另一进程持锁 4、释放后预演 0、同名目标冲突 1。逐次解析标准输出为 JSON 并核对 `ok`。源文件、冲突文件内容保持不变，两行恢复审计均无路径。
- 未实测真实 UAC 提示及拒绝、物理键盘 Ctrl+C、实际 Job 分配失败、系统快照 API 故障、跨权限 PID 复用或浏览器反馈页。无 Job 测试直接调用同一 Toolhelp 等待路径。两次快照之间出生又退出且从未被观测的中间进程仍可能导致漏追踪。浏览器等尾随进程仍按名称忽略。
- 卸载和清理的选择及执行参数由合成 DTO 与记录调用的测试替身验证。没有运行真实厂商命令、全机扫描、真实清理、GUI 自动化或全套 E2E。恢复仅对临时清单做预演和冲突验证。
- 日志过滤只作用于新记录，未改动历史文件。崩溃日志仍保留通过过滤的简短自然语言诊断、异常类型、HRESULT 和不带源码路径的堆栈。命令行显式输出包含用户要求查看的命令和路径，重定向的控制台输出应按敏感信息处理。
