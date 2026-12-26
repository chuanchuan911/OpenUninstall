# OpenUninstall 2.0.1 缺陷与风险复核

以 `7561e2e` 为原始基线，包含在修复过程中新发现的反例。按共同原因分组，同一问题的多条参数化测试只占一行。**在本次可验证范围内，已确认的 P0、P1 和 P2 均已修复并复测，没有仍待处理的已确认项。** 这是对下列缺陷的判定，不能推断所有厂商、权限和机器状态都已验证。

[测试报告](TEST-REPORT.md)列出最后一轮通过数及早期失败计数。[测试索引](docs/audit/evidence/tests.json)可按类名、方法名或日志名追到每组结果。各专题保留当时快照，文末的待办或未测说明以本报告的集成核对和[最终边界](FINAL-WALKTHROUGH.md)为准。没有用破坏真实软件的方式复现危险入口，必要时使用临时目标、模拟进程、静态调用链和拒绝断言。

## P0 · 误删、覆盖、丢失或无法恢复

| 编号 | 复现与根因 | 修复和回归 |
| --- | --- | --- |
| D01 | 普通文件后藏有 `bus.SYS`，达到时间或数量预算时旧判定返回无驱动。空目录、嵌套联接点与离线成员也可能被跳过 | [SafetyGate](docs/audit/safety-gate.md)同时计数目录和文件，枚举不完整、属性未知、预算耗尽即拒绝。SafetyGateAuditTests 覆盖恰好完成及超限两侧 |
| D02 | 仅检查逻辑沙箱前缀或保护容器根，重定向和已知个人资料子目录可能获得错误授权。共享应用根及备份祖先也可被整树移走 | 核对真实路径和每级祖先，系统、已知个人文件夹、桌面例外和共享容器分别判断。SafetyGateAuditTests、RecoveryAuditTests、CoreEngineTests |
| D03 | 清理完成时才写清单。移动第一项后中断，已移动文件没有可用记录。写入失败时还可能留下不可追踪的副本 | [RecoveryJournal](src/OpenUninstall.Core/RecoveryJournal.cs)在动作前持久化准备状态，每项完成单独更新，已知未生效的操作撤销记录。RecoveryAuditTests、RecoveryRecheckTests 和[三次进程退出](docs/audit/evidence/interruption.json) |
| D04 | 注册表树中最后一个值与重装后的新值冲突，预演仍成功，实际覆盖新值。子键拒绝写入会留下前面已经写入的部分 | [RegBackupService](docs/audit/registry.md)共用预检，只补缺失值，按原始类型及字节判断冲突，单次树写入使用 KTM。RegistryAuditTests 的延迟冲突、继承拒绝及两视图往返 |
| D05 | 原始注册表数据被转换、子树读取不完整、视图不明确或 HKCR 来源丢失时，无法证明备份可完整还原。备份后存在新值仍可能被删 | 固定物理根和操作视图，持有备份文件，核对层级、计数、原始值和空键。删除前按同一事务重读。RegistryAuditTests 覆盖 19 项损坏快照、10 种树变化、单值替换及 HKCR 拒绝 |
| D06 | 已保存文件或注册表备份能被替换为另一份仍可解析的内容。同名目标恢复时可能覆盖新数据。已完成移动但未补记的项目重试不明确 | [恢复链](docs/audit/recovery-recheck.md)核对路径、条目、完整内容和恢复状态，拒绝冲突，只有内容一致才允许补记。RecoveryIntegrityTests、RecoveryRecheckTests、端到端 4 和 9 |
| D07 | 同卷占用后降级复制再逐项删除，或跨卷仅检查默认流、先删除文件再发现子目录被锁，会破坏整树或丢失命名流 | [迁移实现](docs/audit/transfer.md)仅不同卷走暂存，核实两端对象、目录成员、文件内容与可保留元数据，持有删除所需句柄。TransferAuditTests、TransferMetadataTests、端到端 3 |
| D08 | 准备后用相同长度和时间替换文件，或同时改源和副本为相同新内容。只比两端一致无法证明与用户批准的原始对象一致 | 将已记录的指纹传至同卷改名前及跨卷锁定核对阶段，按相同顺序重算目录和流。prepared-payload-before 的 4 个失败全部收录在 TransferAuditTests |
| D09 | 选择父目录或父键后，未选、受保护、跨目标或已变化的子项可能被一起清掉。仅比较路径和时间无法发现内容置换 | [选择策略](src/OpenUninstall.Core/JunkSelectionPolicy.cs)按资源身份合并，保留弱证据，整批预检父子冲突，文件、键和值都带扫描观察值。JunkSelectionAuditTests、StartupIdentityTests、端到端 9 |
| D10 | 旧 Oculus 入口以名称遍历多个库，可直接删目录、清单和干预服务，没有回滚。仅封住前端仍可从辅助器进入 | [平台层](docs/audit/bcu-providers.md)移除卸载实现及补全路径，只保留清单。旧入口拒绝并引导至官方客户端。OculusHasNoRemovalImplementation、旧命令与便携匹配反例。未删除真实游戏 |
| D11 | 在测试目录用旧截图写法打开同名单字节文件，开始抓图前文件已被截断。路径规范化还可能折叠尾点 | [宿主](docs/audit/host.md)先在内存验证 PNG，再仅新建文件，原始分段先检查。HostPathTests、HostPolicyTests 核对已存在路径、硬链接、尾点和错误状态 |

## P1 · 误卸、授权不一致和错误成功

| 编号 | 复现与根因 | 修复和回归 |
| --- | --- | --- |
| H01 | CLI 遇到两个同名软件会随输入顺序选择首项。界面焦点和勾选也可能各指不同目标 | [CLI](docs/audit/cli-process.md)按唯一名称或明确 ID 解析，界面共享单一目标队列，隐藏选择禁止提交。CliAndProcessAuditTests、Web 交互、真实场景 7 和 8 |
| H02 | 前端自行推导命令，执行时又解析参数。登记、安装目录、同长度同时间的卸载映像或模式变化时旧确认可复用 | [同一份后端计划](src/OpenUninstall.Core/UninstallPlan.cs)生成展示与提交令牌，重新枚举并绑定登记、作用域和内容。启动前复核已打开的映像，避免二次展开。EnginePlanAuditTests、EngineRecheckTests、CliAndProcessAuditTests |
| H03 | 产品 A 的正常或静默值可指向 MSI 产品 B。单凭 Bundle 键 GUID 还会把厂商命令补成另一操作 | 识别系统 MSI 入口和唯一产品操作数，对照登记产品，禁止 Bundle 被推断为 MSI。UninstallIdentityTests 和[独立复核](docs/audit/engine-recheck.md) |
| H04 | 危险脚本删局部路径时可能被扩大成整个目录，或高危项只登记了静默参数却显示为标准交互 | 只接管可核实为精确安装根的限定语法。拒绝无法确认的脚本和自动同意、高危混选。EnginePlanAuditTests、EngineRecheckTests、端到端 2 和 6 |
| H05 | Steam 的尾部数字、静默选项或重复清单可误选游戏。Store 保护字段缺失、截断清单和异常文本可能被当成可删或已成功 | [平台与来源](docs/audit/bcu-providers.md)校验唯一正整数、库和清单。Steam 走官方交互。Store 复核当前用户、包状态、结束计数和操作后的清单。BcuProviderAuditTests、InventoryDiagnosticsTests |
| H06 | Scoop 或 Chocolatey 发现过程执行外部工具，解析到的包名可能成为选项。不同来源和作用域还会被合并，旧缓存恢复禁用命令 | 发现阶段只读已知清单，核对管理器位置、包 ID、作用域和命令，缓存仅补展示信息。BcuProviderAuditTests 的双作用域、畸形元数据和附加项反例 |
| H07 | 卸载后复用旧缓存、新装软件改名、变更注册键或来源获取失败时，缺失记录可被误当成已卸载。合成目录还可能丢失来源 | [清单诊断](docs/audit/inventory-diagnostics.md)将启用范围、清单、失败来源放在一次刷新中。目录回收与残留清理拒绝不完整来源。按包身份和安装路径再核对。EngineRecheckTests、InventoryDiagnosticsTests、JunkSelectionAuditTests |
| H08 | 父进程退出 0 但子进程未结束，或者登记消失但 NSIS 仍在。零超时也曾启动测试子进程 | [进程等待](src/OpenUninstall.Core/JobProcessRunner.cs)在启动前处理取消和超时，跟踪 Job 或已观测后代，结合来源刷新及卸载映像复核。CliAndProcessAuditTests、UninstallIdentityTests、端到端 1、8、10 |
| H09 | 旧的 COM 检查把服务器叶键当 GUID 根处理。启动值或快捷方式在发现后已改指另一目标，旧候选仍指向该位置 | 核对 COM 叶键默认值、子项和在用文件。[启动项](docs/audit/startup-identity.md)按真实文件、原始注册表名称与命令绑定，清理前将观察值传给日志式恢复服务。StartupIdentityTests、JunkSelectionAuditTests |
| H10 | CLI 直接接受恢复根外的清单。界面预演可随刷新、换行或重复提交而误用。调试页和离屏入口也需隔离写能力 | GUI、CLI 走同一写入协调。宿主按页面、消息、类型、路径和内容约束一次性确认。自动化入口只读。HostPolicyTests、Web 恢复冲突、端到端 4、5 和 9 |
| H11 | 异步空档和关闭路径可能早于引擎持锁或响应，跨进程并发会破坏状态。管理员子进程只看互斥对象是否新建，旧句柄存在时两端都可能退出 | [HostLifetime](src/OpenUninstall.Host/HostLifetime.cs)在首次等待前占位，写入和交接期拒绝普通关闭。新实例确认就绪后接管锁，取消可恢复。HostLifetimeTests、真实跨进程锁。未执行真实 UAC |
| H12 | 审计记录保留测试令牌、路径和错误上下文。审计文件经硬链接重定向会向其他文件追加数据 | [日志服务](src/OpenUninstall.Core/AuditLogService.cs)按字段和类型白名单过滤，核对实际文件并拒绝多链接。CliAndProcessAuditTests 的并发、硬链接、敏感字段和异常用例。旧日志保持原样 |

## P2 · 功能、误报及交付质量

| 编号 | 复现与根因 | 修复和回归 |
| --- | --- | --- |
| M01 | 目录名模糊比较、前缀、版本和同厂商干扰。22 组样本有 10 个误报和 2 个漏报。普通证据还会掩盖弱启动项证据 | [21 个扫描器](docs/audit/bcu-scanners.md)使用名称边界、版本与厂商约束，来源交叉时降低等级。同物按等级再按分数取弱证据。BcuScannerAuditTests、StartupIdentityTests。最终 TP 8、FP 0、FN 0、TN 14 |
| M02 | 一个扫描器的初始化或延迟枚举失败影响其余来源。只读扫描部分路径会请求写权限、创建键，快捷方式和公共驱动器扫描越界 | 隔离失败扫描器，丢弃其不完整结果。扫描只读，限定 AppID、路径段、重解析点和遍历预算。BcuScannerAuditTests、BcuProviderAuditTests、[工厂诊断](docs/audit/inventory-diagnostics.md) |
| M03 | 无效参数可被静默忽略，授权、拒绝与失败退出状态不清。3010 提示丢失，用户可能直接进入残留清理 | [CLI](docs/audit/cli-process.md)按子命令校验选项，拒绝歧义和部分匹配。CLI、Web 显示待重启，排除未核实和失败项。CliAndProcessAuditTests、EngineRecheckTests、ui-3010-after |
| M04 | 全选后右侧队列和详细预检渲染一万行，末页风险可能被忽略。重复点击、取消失败或异步旧响应可干扰当前批次 | 队列和命令每页 25 项，按完整集合校验并一次提交。保留取消重试、可见错误、键盘焦点和部分清理后的手动取消项。[37 项前端测试](TEST-REPORT.md)和[压力数据](PERFORMANCE-REPORT.md) |
| M05 | 快速枚举预加载图标，收集后仍保留 817 个 GDI 对象。默认 XML 构造器路径每次生成动态程序集，连续非法字符损坏导出 | 图标懒加载并验证文件，XML 复用默认类型序列化器，按合法字符和代理对过滤。HostPathTests、LibraryAuditTests、三组 25 轮刷新 |
| M06 | 552 像素工作区无法容纳固定 620 最小高度。旧截图尺寸被裁，校验仍通过 | [宿主适配](docs/audit/host.md)限制正常窗口尺寸，离屏按实际像素换算。加入四组工作区和四组 DPI 用例，截图对每张执行严格宽高检查。原 24 张异常全部有对应复验 |
| M07 | 旧包缺辅助器运行时 DLL，部分 RID 资产选错，旧 GUI 和 ObjectListView 被不必要地带入构建 | 移除不需要的引用，统一目标平台和辅助器复制规则，同一构建图生成五个入口并验证同名依赖。RuntimeDependencyTests、[实际包](docs/audit/evidence/package.json) |
| M08 | 在旧目录增量发布会混入日志和旧 JS。原包缺对应归属材料，构建完成不能证明可解压使用 | 从空暂存区组装，保留上一版本。验证许可文本、PE、入口、图标和每个 ZIP 项，再对解压目录实测。15 项验包器回归及 10 项端到端场景 |
| M09 | CI 漏掉工程或包级实测，Release 重建与测试包不一致。发布任务范围过大，标签曾直接插入脚本 | [两份工作流](docs/audit/ci.md)共用只读构建和验收，发布单独校验标签及工件摘要。离线反例检查、actionlint 及本地解压链通过。托管结果按提交单独记录 |
| M10 | 开发依赖 jsdom 链路中的 parse5 被依赖审计标记。个别 RESX 格式串含损坏的花括号或遗漏计数参数 | [前端依赖](docs/audit/web-performance.md)锁定兼容版本，全量和生产审计均通过。修复希腊语与繁体中文资源，用 [check-resources.py](tools/check-resources.py) 逐项对照格式参数 |

## P3 · 已处理和保留的观察

- **已处理**。重写 [README](README.md)、[安全说明](SECURITY.md)和[参与说明](CONTRIBUTING.md)中的命令、风险及实际保护范围。把阶段性复测和最终结果分开，防止重复计数或把静态盘点误读为已执行所有来源。按文件列出 [BCU 变更](NOTICE) 和[许可材料](docs/audit/notices.md)。
- **保留观察**。立即复用刚退出的预览配置时中位数约 9.46 秒，间隔复用为 4.12 秒。未出现误操作或数据变化。进程句柄仍有波动，长时趋势未知。详见[性能报告](PERFORMANCE-REPORT.md)。
- **维护项**。NuGet 标记三个测试工程使用的 xUnit 2.9.2 系列为 Legacy。保留本轮用来对比基线的运行器，未跳过用例，也未把测试依赖打包。资源检查保留 84 个使用中性语言回退的项，没有对所有语言做母语校对。
- **公开分发前仍需核实**。第三方片段、图标和部分 SDK 的许可来源有记录边界。旧组件源码留在仓库中。当前包无 Authenticode 签名。远端 CI、签名或公开发布都没有作为已完成项计入本次结果。

## 复核时特别容易误读的结论

1. 仅凭厂商程序返回成功码，无法证明应用、数据和进程都已经消失。登记注销及部分安装路径的后验检查仍只覆盖可观测信息。
2. 全批预检会拒绝已知冲突。多项操作开始后发生的新错误仍可能产生部分成功。单次注册表事务、同卷改名与跨卷暂存具有不同保证。
3. 指纹和确认令牌用于检测变化。它们不能证明来源可信，也不能阻止同权限进程、驱动或管理员在最后检查后改写数据。
4. 没有运行的外部平台删除、完整 VM、电源故障、真实提权和托管 CI 的限制列于[最终说明](FINAL-WALKTHROUGH.md)。
