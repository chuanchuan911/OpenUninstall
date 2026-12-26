# 注册表备份与恢复审查

## 基线复现

在共享工作区的 `7561e2e` 上，先新增 `RegistryAuditTests`，未修改服务。首次并行编译因第三方资源 DLL 被占用而中断，未启动测试。改用单进程构建，在 .NET SDK 8.0.428、x64 下运行以下命令，28 项均失败（xUnit，2026-12-26）。仅使用每例独立的 GUID 临时 HKCU 子树与临时目录，HKCR 只做预演。

```powershell
dotnet test src/OpenUninstall.Tests/OpenUninstall.Tests.csproj --no-restore -c Release -p:Platform=x64 --filter "FullyQualifiedName~OpenUninstall.Tests.RegistryAuditTests" --logger "console;verbosity=normal" --nologo -m:1 -p:BuildInParallel=false
```

| 用例 | 旧版观察 |
| --- | --- |
| LateConflictRejectsWholeTreeAndPreservesNewValue × 2 | 子键已有同名不同大小写的新值。预演返回成功，执行将 `new` 改回 `old`。 |
| SingleValueDoesNotReplaceTypeOrContent | 空名称默认值已有新内容，写入旧值仍返回成功。 |
| UnreadableOrUnwritableChildDoesNotLeavePartialRestore × 3 | 分别拒绝子键的枚举、查询、设置值权限，执行后根键仍留下 `first`。 |
| InvalidSnapshotRejectedBeforeAnyWrite × 19 | 缺失关键字段、空视图、错误版本、孤立或重复键、重复值、数字类型名、负载混用、路径折叠或截尾、超长名称等都使原本不存在的根键落地。 |
| HkcrWithoutProvenanceCannotBeRestored | 无法确定实际来源的 HKCR 快照预演成功。 |
| BackupPreservesExistingFile | 旧文件中的 `prior` 被新 JSON 替换。 |
| BackupRejectsUnrestorableViewAndPaths | 首个断言即失败，Default 视图备份返回成功。 |

## 逐项审查与处置

复核边界包括 `RegBackupService.cs` 全文件，并只读对照 `SafetyGate`、`RestoreResultDto`、引擎、回收站、CLI 和原有 `CoreEngineTests` 的调用约定。下表区分基线已复现的问题和修复后增加的防回归场景。

| 审查路径 | 根因或风险 | 处置 | 限定测试中的证据 |
| --- | --- | --- | --- |
| `TrySplitRoot`、`ValidPath`、`OpenKey`、`CreateKey`、`IsAmbiguousHkcrMergedKey` | 路径折叠、去掉末尾空格会改变目标。HKCR 合并了用户和机器来源，即使当前只有一个来源也无法由快照确定删除后的原始归属。 | 保留根键缩写、合法斜杠及特殊字符。对会改写目标的路径拒绝操作。HKCR 只允许只读查询，拒绝捕获、备份、写入、恢复和删除。显式物理键仍受安全闸门限制。 | `HkcrWithoutProvenanceCannotBeRestored`、`BackupRejectsUnrestorableViewAndPaths`、`LosslessBackupDeletePreviewRestoreAndRepeat` |
| `TryKeyExists`、`TryCaptureSingleValue`、`CaptureSingleValue`、`BackupRecursive` | 旧存在性接口将打开异常压成 false，托管读取也可能转换损坏的值。枚举途中发生变化会漏项。 | 按 Win32 状态区分明确缺失与错误。存在性检查返回 false 表示无法判定，返回 true 时才读 exists。捕获只在已打开键上报告缺值。递归备份检查枚举计数、子键打开、时间戳和最大深度 64，任一异常都不发布备份。 | `DeniedReadIsNotAbsenceOrSuccessfulBackup`、`SinglePreviewApplyAndConflictAgree`、`UnreadableOrUnwritableChildDoesNotLeavePartialRestore` |
| `ReadRaw`、`Capture`、`Prepare`、`IsValidValueSnapshot` | 非标准数字长度、缺失终止符、未知类型和多份负载可能在转换中丢信息。 | 原始类型和长度一起读取。严格 UTF-16、无符号位模式、未展开环境变量、数组顺序和空元素、REG_NONE 与二进制均按字节复核。拒绝 NUL 截断、越界、非规范 Base64、伪类型及快照中多余的非空负载。 | `InvalidNativeValueCannotBeBackedUpOrReplaced`、`DamagedSinglePayloadCannotCreateAKey`、两视图往返测试 |
| `BackupKey`、`ReadBackupFile`、`ReadDocument`、`Validate` | 旧版覆盖同名文件，缺字段能退回 DTO 初始值，重复 JSON 字段可隐藏前面的内容，未检查完整键树。 | 独占创建同目录 GUID 临时文件，刷盘后用恢复端重新读取，逐键逐值比对路径、名称、类型和字节，再无覆盖改名。拒绝重复字段、未知字段、错误格式、非显式视图、缺根或父键、忽略大小写后重复的键或值、越界路径及闸门拒绝的目标。失败时只清理本次临时文件。 | `BackupPreservesExistingFile`、`RepeatedJsonPropertyRejected`、19 项损坏快照测试 |
| `RestoreBackup`、`RestoreSingleValue`、`WriteSingleValue`、`RestoreKey` | 预演未查目标。执行逐个 SetValue，覆盖新值，后续失败还会留下前面写入的结果。 | 先验证整份计划，再共用只读预检。检查实际值、所需写权限、最近已存在父键的创建权限及针对当前用户或组的可继承拒绝规则。相同类型和字节视为已满足，无需写权限。只补缺失项，保留无关内容。写句柄再比较，提交前重新打开核对。冲突或异常返回失败且 Restored 为 0，成功计数包括相同项。 | `LateConflictRejectsWholeTreeAndPreservesNewValue`、`ChangeAfterPreviewInvalidatesExecution`、`IdenticalValueNeedsNoWritePermission`、`InheritedDenyRejectsPreviewAndApplyWithoutPartialWrites`、单值冲突与两视图往返测试 |
| `DeleteBackedUpKey`、`DeleteTree`、`DeleteKeyTree` | 备份和删除之间可能发生增删改。旧的树删除可以在半途失败。 | 保持备份文件打开，绑定根键和调用方视图，在同一 Windows 注册表事务内遍历并匹配整树、键数、值数、名称、类型和内容，包括空键。全部匹配后按子键优先顺序再次复核再删除。旧接口只在通过闸门且明确根键不存在时将缺失视作成功。带备份的删除遇缺项一律拒绝。 | `BackupMismatchAlwaysLeavesCurrentTreeIntact` 的 10 种变化、`CheckedDeletionRequiresExactBackupAndLegacyDeleteIsIdempotent`、`DeniedDeleteRollsBackPreviouslyStagedDescendant` |
| `DeleteCapturedValue`、视图传递 | 捕获后同名值可能被另一个程序改写，错误的视图可能命中同名项。 | 绑定本次内存捕获的物理键、视图、名称和原始字节。核对传入 DTO 未变化，再在事务中比对现值、删除单值并确认缺失。反序列化的清单可用于恢复，不能直接用于授权删除。整树删除的三参数入口按引擎约定使用 Registry64，显式四参数入口支持 Registry32。 | `CapturedValueDeletionRequiresSameKeyNameTypeAndData`、`SameGuidInSeparateViewsDoesNotCrossDeleteOrRestore` |

## 复测与隔离

- 首次修复复测的 39 项中，缺终止符字符串的测试数据被 Win32 自动补齐。测试向指定长度之外添加非零哨兵，并检查实际存储的原生类型与长度，确认测试数据确有损坏。原有拒绝断言全部保留。随后 39 项全部通过，再加入删除核对和权限等场景。
- 共享构建期间曾遇到平台资产和并行改动中接口尚未对齐引起的编译中断。另将 `7561e2e` 所需源码导出到独立 GUID 临时目录，只替换本服务并添加本测试类。首次通过 `dotnet test` 使用本地 NuGet 缓存还原依赖。最终沿用上方 x64 限定命令，**55 项通过，0 失败，0 跳过**。复核服务与测试文件一致后清理临时目录。
- 当前共享工作区以相同命令将平台参数改为 `-p:Platform=AnyCPU`，测试进程仍是 x64。**55 项通过，0 失败，0 跳过**。所有测试都由同一类过滤器选取。没有执行原有测试类、全量测试、卸载、发布或提交。
- 每例使用独立 GUID 临时目录和 HKCU 子树。ACL 测试保留具有权限的句柄并在 finally 中恢复。独立视图测试在两视图的 `HKCU\Software\Classes\CLSID\{随机 GUID}` 下只写测试字符串，不设置任何服务器或可执行命令，最后逐视图清除。未改动真实应用或机器级注册表。

## 接口联调与未验证范围

- 已只读确认 `RecoveryJournal` 在备份或捕获、写入准备记录之后调用两项核对删除接口。`RollbackTrashService` 的单值预演和执行接入 `RestoreSingleValue`。单值删除需使用捕获返回的原实例。若扩展批次到非默认视图，清单还需保存视图并显式传给恢复方法。
- 旧版 `KeyExists` 仍是兼容布尔接口，不能表达不可读。复核时 `BcuEngineService` 的目录移动前权限检查和存活应用判定仍有该调用。建议前者在无法判定时先中止，后者保守地将无法判定的应用视为仍存在。
- 复核时批次整树恢复先用 `ReadBackupFile` 比对清单根键，再由 `RestoreBackup` 重新打开文件。应在调用方将清单身份检查和恢复绑定到同一打开文件，或全程持有禁止写入及替换的读取句柄。未复现并发替换。批次跨多个项目、文件与注册表的整体原子性不在本服务的单次事务内。
- 注册表事务依赖 Windows KTM，创建或提交失败即报告失败，不回退到逐项非事务写入。预演不写注册表，无法承诺随后执行时权限、资源和目标仍不变。未验证 KTM 被禁用、断电、磁盘故障、并发进程精确交错、特殊注册表链接或其他 Windows 版本。快照覆盖键名、值和视图，不保存 ACL、所有者、时间戳等系统元数据。未进行真实卸载或跨组件端到端验证。
