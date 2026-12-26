# OpenUninstall 2.0.1 文档复审

2026-12-26，复审对象为本地共享工作区，包含尚未发布的修改。只对照本地文本和源码，未运行构建、测试、产品或发布流程，未联网核验徽章、外部链接和 GitHub 发行附件。工作区中原先没有 `docs/CONTINUATION-BRIEF.md`，本轮仅补[历史提示](../CONTINUATION-BRIEF.md)，未重建交接内容。

## 读者可见的勘误

| 主题 | 当前说明与核对依据 |
| --- | --- |
| 版本与运行环境 | [README](../../README.md) 区分本地源码和远端同版本包。对照 [Host](../../src/OpenUninstall.Host/OpenUninstall.Host.csproj)、[CLI](../../src/OpenUninstall.Cli/OpenUninstall.Cli.csproj)、[KlocTools](../../third_party/bcu/source/KlocTools/KlocTools.csproj) 和 [BCU 公共属性](../../third_party/bcu/source/Directory.Build.props)，便携目录依赖 x64 .NET 8 共享框架及桌面运行时，桌面界面还依赖 WebView2 Runtime。所带 SDK 文件和加载器不能代替运行时。 |
| 默认范围与界面 | 对照 [引擎](../../src/OpenUninstall.Core/BcuEngineService.cs)、[界面初始设置](../../web/src/App.tsx) 和 [界面组件](../../web/src/components/)。区分六类默认发现来源、启动项关联、系统组件显示开关和可选便携扫描。移除全覆盖、固定冷启动耗时与已验证 Authenticode 的说法。Steam 走客户端交互，Oculus 仅展示。 |
| 确认与风险 | [计划解析](../../src/OpenUninstall.Core/UninstallPlan.cs)、[进程等待](../../src/OpenUninstall.Core/JobProcessRunner.cs) 和 [宿主策略](../../src/OpenUninstall.Host/HostPolicy.cs) 分别限定命令、等待与消息调用。标准计划不保证出现对话框，停止等待不终止卸载器。Release 忽略开发源，非提权 Debug 的回环开发页也无卸载、清理和还原权限。 |
| CLI | 逐项对照 [解析器](../../src/OpenUninstall.Cli/CliOptions.cs) 与 [命令分派](../../src/OpenUninstall.Cli/CliApplication.cs)。补全同名选择、默认请求静默、高危交互、清理精确路径和还原位置。两项授权开关只对实际执行同时必需。真实位置的还原预演需要 `--allow-real`，不加 `--apply`。CLI 两次调用之间没有确认绑定，预演也可能写入日志或缓存。 |
| 残留 | [引擎](../../src/OpenUninstall.Core/BcuEngineService.cs) 的 `MapJunkDto`、`ScanJunkInternal` 和 `CleanJunkAsync` 配合 [合并规则](../../src/OpenUninstall.Core/JunkSelectionPolicy.cs) 与 [在用检查](../../src/OpenUninstall.Core/LiveOwnership.cs)。整目录和整键须手选，按名称扫描清空预选，因此 CLI 即使传入两个执行开关也可能处理零项。卸载计划直接回收安装目录是另一处确认，可能移走其中的用户文件。 |
| 恢复与隐私 | [安全说明](../../SECURITY.md) 按 [路径和注册表策略](../../src/OpenUninstall.Core/SafetyGate.cs)、[注册表快照](../../src/OpenUninstall.Core/RegBackupService.cs)、[批次日志](../../src/OpenUninstall.Core/RecoveryJournal.cs)、[还原](../../src/OpenUninstall.Core/RollbackTrashService.cs)、[转移](../../src/OpenUninstall.Core/VerifiedTransfer.cs) 和 [元数据限制](../../src/OpenUninstall.Core/TransferMetadata.cs) 写明可恢复对象、冲突与部分失败。移除全类型、整机回滚、零联网和绝对安全承诺。 |
| 开发与交付 | [贡献指南](../../CONTRIBUTING.md) 对齐 [构建](../../tools/build.mjs)、[共享工作流](../../.github/actions/verify-windows/action.yml)、[本地验包](../../.github/scripts/Test-PortablePackage.ps1) 和 [发布](../../.github/workflows/release.yml)。列出三个 .NET 测试工程和前端入口，移除固定通过总数。默认跳过签名，可选本地签名覆盖两个入口。`notices/` 共 19 份材料，另有包根许可证。 |

## 如何使用早期记录

原始记录保留当时的现象、复现条件和限制。下表标出不宜直接沿用的部分，后续改动的存在不能代替复测。

| 专项记录 | 与当前工作区的差异或证据限制 |
| --- | --- |
| [原始测试](original-tests.md)、[前端首轮](web.md)、[前端性能](web-performance.md) | 旧 README 的 31 项、原始测试的基线计数及各轮前端统计属于不同快照或筛选范围，不能相加。后续前端记录提到的 CI Node 22 已改为 Node 24。合成列表测量不代表 WebView2 冷启动或全机扫描。 |
| [库复审](libraries.md)、[运行时依赖](runtime-dependencies.md) | 较早候选仍含 ObjectListView，且 Oculus 依赖缺失。当前项目已排除旧界面引用，Oculus 使用 System.Text.Json。依赖探针、旧候选文件数及摘要只描述对应样本，最终包需按五个入口重新核查。 |
| [许可材料](notices.md)、[候选验包](package-verification.md) | “未带 notices、根文档旧版”发生在整合前的候选包。构建脚本现已复制 19 份材料，[验包器](../../tools/verify-portable.py) 会对照源码。补齐副本的结果不能转用到新包。修改 README 或 SECURITY 后需要重建。材料齐备不能证明图标、引用片段及各依赖的授权范围。 |
| [CI](ci.md)、[CLI 与进程](cli-process.md) | 早期 CI 报告只列五类场景。[夹具](../../tools/test-e2e.mjs) 随后还覆盖 CMD 回收、同名、退出零但目标仍在、过期选择及备份损坏等情况。验包现含 Python 检查和 `-Local` 分支。CLI 合成选择测试与独立预演无法证明实际卸载或清理结果。 |
| [平台发现](bcu-providers.md)、[扫描器](bcu-scanners.md)、[引擎首轮复核](engine-recheck.md)、[启动项](startup-identity.md) | 部分交接建议已有后续实现。包括 MSI 身份核对、直接回收目录内容记录、已安装同包复查、启动项去重、COM 目标比对和 CLI 重启提示。首轮失败及源码行号不能直接当作当前状态。完整调用链仍需结合最终复测判断。 |
| [注册表](registry.md)、[跨卷](transfer.md)、[恢复复核](recovery-recheck.md) | 早期的存在性判定、备份重复打开和转移风险已有后续修改。当前新建快照和批次使用格式 3，在读取备份时核对预期根键、视图及内容。旧格式缺少同等记录。限定服务测试不能证明整批事务性、断电可恢复性或其他设备行为。 |
| [宿主](host.md)、[安全检查](safety-gate.md)、[来源诊断](inventory-diagnostics.md) | 策略用例、路径样本及工厂层的来源失败回调各有边界。需分别核实实际 UAC、WebView2、真实存储与来源异常如何影响卸载前后核验及清理。来源返回部分数据时，缺少某个目标不足以证明卸载完成。 |

## 本轮未作结论的事项

- 静态复核时，[发现层](../../third_party/bcu/source/UninstallTools/Factory/ApplicationUninstallerFactory.cs) 已提供来源失败回调，Core 的 `ReadInventoryAsync` 将条目与不完整来源保存在同次快照中。`CanVerifyOrigin` 已用于计划生成、执行前刷新、卸载后核验和清理前复查。仍需用最终运行记录核实来源失败、部分结果、无法关联来源的候选及并发刷新场景，防止仅因条目消失就报告成功或进入清理。
- 当前源码和待交付 ZIP 需要同一次构建与验证。以根目录最终验收报告记录的版本、范围、结果和例外为准。旧候选摘要、定向测试结果和远端 CI 徽章不能替代该证据。
- 不据此确认云端 Actions、签名、真实第三方卸载或对外发布情况。分享复现材料时使用相对路径和虚构样本，移除用户名、应用清单、原始日志和备份。
