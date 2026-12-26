# SafetyGate 防误删审查

## 范围与基线

2026-12-26，Windows x64，.NET SDK 8.0.428。以 `7561e2e` 的 `src/OpenUninstall.Core/SafetyGate.cs` 为基线，逐段核查 Win32 互操作、路径规范化、实际路径解析、重解析标签、目录扫描、保护目录表、注册表别名和授权分支。整改仅涉及该实现、本报告及 `src/OpenUninstall.Tests/SafetyGateAuditTests.cs`。

以下调用方按相关路径只读核对。

| 文件 | 影响 |
| --- | --- |
| `src/OpenUninstall.Core/Models.cs` | `CorePaths` 支持运行时指定回收站、备份和日志位置。 |
| `src/OpenUninstall.Core/BcuEngineService.cs` | 扫描时生成 `SafetyAllowed` 和原因，清理与 `SimpleDelete` 再次判断。应用是否仍在使用路径，由引擎根据已安装程序判定。 |
| `src/OpenUninstall.Core/RollbackTrashService.cs` | 移入回收站前检查源路径，还原时核对目标路径、实际路径及冲突。 |
| `src/OpenUninstall.Core/RegBackupService.cs` | 注册表键树和单值校验使用同一组路径保护规则。 |
| `src/OpenUninstall.Host/MainWindow.xaml.cs`、`web/src/components/JunkView.tsx`、`web/src/components/UninstallModal.tsx` | 宿主启用真实模式，界面用安全标记约束勾选。后端必须保留永久拒绝规则。 |
| `src/OpenUninstall.Cli/Program.cs` | 默认预演，清理候选取 `DefaultChecked && SafetyAllowed`。启用真实模式仍须通过永久规则。 |
| `src/OpenUninstall.Tests/CoreEngineTests.cs`、`SECURITY.md`、`README.md` | 对照原有允许项、拒绝项和扫描预算承诺，未改旧测试。 |

## 旧版实测

先添加聚焦测试再修改实现，测试只操作每例独有的 `ou-gate-<GUID>` 临时目录。临时重定向仅限测试进程，测试集合禁止并行并在退出时恢复环境。注册表只校验字符串。其他账户、系统目录只做路径判定，未创建或修改真实软件、用户配置或系统注册表。

首次运行有测试夹具清理错误。改为先解除本例联接点、显式撤销本例的 ACL 拒绝规则，清理遗留空目录后再次运行。此时 SafetyGate 未改，**58 项中失败 45、通过 13、跳过 0**。计数是参数化测试项数量，多项可能来自同一根因。

| 复现 | 旧版表现 | 整改 |
| --- | --- | --- |
| `IncompleteScanCannotClearNestedDriver`、`CountDirectoriesAsWellAsFilesButAcceptCompletedScan` | 普通文件旁的子目录含 `bus.SYS`，文件上限 1 或时间上限 0 仍返回 `false`。只有两个空目录时上限 1 也返回 `false`。 | 文件及目录统一计数，超时、超过条目预算或无有效预算即拒绝。恰好达到上限、完整枚举且无风险仍允许。 |
| `MissingOrWrongTypeCannotCertifyATreeButMissingRestoreTargetIsValid`、`DeniedSubdirectoryListingBlocksItsParent` | 根目录缺失被当成无驱动。ACL 拒绝列出子目录时旧版本已能保护。 | 保留权限拒绝，补充属性读取、I/O 失败和目录类型变化。 |
| `OfflineFileBlocksItsOwnAndAncestorCleanup`、`NestedJunctionCannotBeSilentlySkipped` | 嵌套离线文件和联接点所在目录仍可整树移动。 | 不读取文件内容，检查每个目录项的离线、召回和重解析属性，遇到风险即停止，不进入链接目标。 |
| `RedirectedSandboxRootDoesNotAuthorizeItsPhysicalTarget`、`CheckPathDoesNotCreateTheDefaultSandbox` | 沙箱根被重定向后，其真实目标获得免授权资格。判断普通路径还会创建沙箱目录。 | 路径检查本身不建目录。先核对父级与叶节点，逻辑和物理路径均须位于原沙箱前缀。 |
| `ProtectOtherUsersDataAndSharedContainers`、`ProtectConfiguredBackupAncestorsButNotTheirSiblings` | 多数用户目录仅保护根。允许清理文档子树、配置文件、部分系统共享目录及包含自定义回收站的上级。 | 分开处理个人资料子树与共享容器。检查已知文件夹和自定义目录的实际位置及祖先，按路径段匹配。 |
| `RejectNonFileTargets` | 通配符、DOS 保留设备名可进入真实模式。 | 在文件查询前拒绝非法字符、保留设备名与不明确的路径段。 |
| `BlockRegistryTreeAndDefaultValue`、`ProtectNamedSystemValuesAndRejectEmbeddedNull` | 漏保护组件和驱动配置、用户 MSI、Shell 文件夹、客户端类别、部分文件关联及 `VirtualStore` 别名。值名开头的 NUL 可被误认为具名值。 | 统一键、默认值和具名值检查，针对系统子树、共享容器及别名补齐规则，拒绝嵌入 NUL 的值名。 |

## 增补回归与调用约定

首批 58 项修复后全过。继续增加覆盖，分组记录各轮运行结果，避免把增补用例误算成原始基线的失败。

| 阶段 | 运行结果 | 观察及处理 |
| --- | --- | --- |
| 加入 10 项后 | 65 通过，3 失败 | 独立目录扫描仍可进入上级联接点，`TryResolveFinalPath` 可把悬空联接点误判为普通缺失目录，`OpenWithProgids` 具名值被误拦。目录入口改为校验上级路径，链接目标要求实际存在，保留该分支具体应用的具名值。修复后 68 项通过。 |
| 另加 2 项后 | 68 通过，2 失败 | 使用 `\\?\` 前缀的备份根未匹配。双层环境变量第二次展开到空目录，第一次展开路径含模拟驱动。统一扩展盘符路径，拒绝再次展开会改变目标的输入。修复后 70 项通过。 |
| 另加 8 项后 | 72 通过，6 失败 | 遗漏根目录下的 `WindowsApps`、`WpSystem` 及部分带空格的 `Shell Extensions` 和图标覆盖处理程序分支。补齐共享安装存储、`Config.Msi` 和 HKCU/HKLM 相关注册表规则。 |

- `DirectoryContainsKernelDriver` 保留原签名。返回 `true` 表示存在驱动或无法证明整树安全。返回 `false` 表示指定目录扫描完成且未遇到危险项。它不负责确认所有权、真实模式授权或保护目录策略。默认预算是文件与目录合计 100,000 项、1,500 毫秒。
- `CheckPath` 对已存在的候选目录先做授权及保护目录检查，再做一次完整有界扫描。对普通缺失的还原目标保留路径校验行为。授权成功不证明对象已存在，清理方仍须在实际移动前复核源的存在、类型和归属。回收站中的备份源目录可以独立调用上述扫描接口。沙箱只免除真实模式开关，驱动、云端项与重解析点仍需拦截。
- 数据目录立足于已知文件夹、用户配置、同步位置及自定义备份路径。保护目录本身和祖先，个人资料及专用备份目录还保护子树。已知文件夹重定向到盘符根时不把整盘视作个人资料子树。保留普通应用目录、用户开始菜单内的应用项和桌面顶层的单个 `.lnk` 文件。名称类似的兄弟目录不会仅因前缀相同受阻。
- 具体应用的卸载子键、自定义菜单及 `Run`、`RunOnce`、`RegisteredApplications` 与普通扩展名下 `OpenWithProgids` 的具名应用值仍可继续交给上层判断。共享容器本身及默认值受保护。
- 额外实测在临时目录持有独占句柄，确认枚举抛出 `IOException` 且 Win32 错误码为 32，闸门拒绝整目录操作。另实测 NTFS 联接点、隐藏系统文件、离线属性、长路径、目录 ACL 及进程内模拟的重定向路径。未对真实个人目录设置 ACL 或进行写入。

## 复测命令

并行开发期间共享依赖资产曾出现 `NETSDK1047`，另有其他模块修改中的编译错误。这些运行未进入测试。改用独立的 GUID 构建目录，待依赖编译通过后，对同一测试类重跑。最终一轮使用已还原的资产附加 `--no-restore`。首次运行可用以下命令。

```powershell
$artifacts = Join-Path ([IO.Path]::GetTempPath()) ("ou-gate-build-" + [guid]::NewGuid().ToString("N"))
dotnet test src/OpenUninstall.Tests/OpenUninstall.Tests.csproj --artifacts-path $artifacts -c Release -p:Platform=x64 -m:1 -p:BuildInParallel=false --filter "FullyQualifiedName~SafetyGateAuditTests" --logger "console;verbosity=minimal"
```

最终结果为 **78 项通过，0 项失败，0 项跳过**。VSTest 17.11.2 报告测试时长 811 毫秒，不含构建。

## 验证边界

- 实测离线标志和联接点覆盖了属性拒绝分支。未接入真实 OneDrive 或其他同步服务，未挂载真实卷、替换盘符、映射网络盘或迁移系统已知文件夹。
- 数量预算使用小型目录树，超时拒绝使用零或负预算确定性触发。未构造十万条目的目录或模拟内核长期阻塞。计时器在文件系统调用之间检查时间，无法中止单次阻塞的系统调用。
- 检查与移动之间仍可能发生并发替换。路径策略无法单独证明任意目录的内容归某个应用所有，也无法枚举所有未登记的私人存储位置。未验证恶意并发替换或异常文件系统驱动。
- GUI、CLI 与恢复调用链只读核对。本任务未运行全套测试、执行卸载、发布或提交。
