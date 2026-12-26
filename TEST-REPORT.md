# OpenUninstall 2.0.1 本地验收报告

2026-12-26，Windows x64 普通用户会话。最终包 [SHA-256 与文件检查](docs/audit/evidence/package.json) 对应 `bd9779ae18b187bf10b400c4b19f9509e077253b0318d959ca828ebe7f1a7e31`。只统计最后一轮完整执行。早期失败样本、定向复测和重复跑的数据另列，不叠加成最终通过数。

## 1. 判定与原始证据

| 项目 | 实际结果 | 对照材料 |
| --- | --- | --- |
| 基线 `7561e2e` | 原 .NET 38/38，Web 5/5。新反例仍能复现数据丢失和目标误判 | [原测试逐项复核](docs/audit/original-tests.md) |
| Debug 和 Release x64 | 各 11 工程，0 警告、0 错误。最终 Release 由打包脚本单图构建 | `debug-full-2.log`、`package-final-2.log` |
| .NET 核心和 CLI | 560/560。TRX 起止间隔 65.496 秒 | `core-integrated-1.trx` |
| .NET 宿主 | 80/80。TRX 起止间隔 3.504 秒 | `host-integrated-1.trx` |
| .NET 来源及运行时 | 70/70。TRX 起止间隔 3.391 秒 | `providers-integrated-1.trx` |
| 前端 | 37/37，0 失败、0 取消、0 跳过、0 待办。冻结安装、TypeScript 和 Vite 构建通过 | `web-test-1.log`、`web-build-1.log`、[Web 专项](docs/audit/web.md) |
| 资源和发布校验 | 69 个 RESX、4,838 个文本项、184 个格式参数记录、3 个 ICO 和 1 个 SVG。验包器 15/15 | [资源](docs/audit/evidence/resources.json)、[验包器](tools/tests/test_verify_portable.py) |
| 可交付 ZIP | 121 个文件，5 个应用入口，76 个不同 DLL 路径，19 份材料无缺失或改写，7 帧图标匹配。源目录与解压副本逐文件一致 | [包验证](docs/audit/evidence/package.json) |
| 真实安装、卸载及异常 | 解压副本上 10/10 场景，包括两轮正向 NSIS。3/3 独立进程中断场景通过 | [验收](docs/audit/evidence/acceptance.json)、[逐次恢复](docs/audit/evidence/interruption.json) |
| 原生宿主 | 最终 32/32 张尺寸符合、散列互异且画面非空，逐张复核。另有 20 次新进程计时 | [截图记录](docs/audit/evidence/renders.json)、[启动](docs/audit/evidence/startup.json) |
| 依赖与 CI 配置 | NuGet 11 工程和 pnpm 生产、全量审计均未报告已知漏洞。YAML、脚本语法及 actionlint 本地通过 | [CI 复核](docs/audit/ci.md)、[依赖复核](docs/audit/runtime-dependencies.md) |
| GitHub 托管运行 | 本表仅统计本机实测。主分支的构建和测试结果按提交单独记录 | [GitHub Actions 运行记录](https://github.com/chuanchuan911/OpenUninstall/actions/workflows/ci.yml?query=branch%3Amain) |

[脱敏测试记录](docs/audit/evidence/tests.json)保存每组 TRX 的 SHA-256、总数、执行数、失败方法和最终每个测试方法的参数行数。**710 次 .NET 执行，0 失败、0 跳过**。其中 BcuProviderAuditTests 有 40 行编入两个配置，按共享行只算一次为 670 行，由 329 个不同的类名和方法名组合产生。不能仅按 TRX 的显示文字去重，长注册表参数会显示成同样的截断文本。

### 分组计数

| 最终工程 | 组别和执行数 |
| --- | --- |
| 核心 · 保护与还原 | SafetyGateAuditTests 78、RegistryAuditTests 55、TransferAuditTests 12、TransferMetadataTests 21、RecoveryAuditTests 4、RecoveryIntegrityTests 6、RecoveryRecheckTests 24 |
| 核心 · 卸载、归属及执行 | EnginePlanAuditTests 27、EngineRecheckTests 24、UninstallIdentityTests 30、JunkSelectionAuditTests 18、StartupIdentityTests 19、CliAndProcessAuditTests 36 |
| 核心 · 清单和其他原有行为 | CoreEngineTests 38、InventoryDiagnosticsTests 47、InventoryPerformanceTests 1、BcuScannerAuditTests 42、BcuProviderAuditTests 40、LibraryAuditTests 38 |
| 宿主 | HostPolicyTests 49、HostLifetimeTests 8、HostPathTests 23 |
| 来源及运行时 | BcuProviderAuditTests 50、RuntimeDependencyTests 20 |

原有 38 个 CoreEngineTests 的方法名和参数行数在最终结果中完整保留。首轮测试夹具出现的权限、路径深度、同一全局锁被占用等问题也保留记录。修复使用独立临时路径、测试进程内隔离的 HKLM 映射、显式解绑测试联接点和仅在准备阶段等待空闲。产品写锁仍即时拒绝。最终全量命令没有用筛选器或允许无测试通过。

## 2. 先失败再复测

专项数字对应当时的副本和测试范围。相邻两列的测试数可能不同，右列经常含扩展回归。失败次数不可换算为独立缺陷数。具体原因及代码路径见[缺陷报告](AUDIT-FINDINGS.md)。

| 场景 | 整改前观察 | 整改后证据 |
| --- | --- | --- |
| 文件保护、超限、链接和注册表别名 | 聚焦 58 项中 45 失败 | [保护复核](docs/audit/safety-gate.md)，最终 78/78 |
| 注册表冲突和损坏快照 | 28 项全部失败，包含实际覆盖新值 | [注册表](docs/audit/registry.md)，最终 55/55 |
| 清理与恢复、跨卷 | recovery-before 3/4 失败，volume-first 1/8 失败 | recovery-after1 4/4、volume-second 8/8，后续扩展到 12 项搬迁 |
| 恢复载荷、准备后变更 | integrity-before 5/6、prepared-payload-before 4/12 失败 | integrity-regression2 189/189、prepared-payload-after1 123/123 |
| 辅助器、扫描器、启动项 | 原平台 19/19、扫描 15/20、启动第一轮 13/14 失败 | [平台](docs/audit/bcu-providers.md)、[扫描](docs/audit/bcu-scanners.md)、[启动](docs/audit/startup-identity.md) |
| 卸载身份与执行文件 | plan-identity-baseline 7/26、uninstall-binding-before 32/34、binary-observation-before 3/23 失败 | 对应扩展复测 66/66、100/100、80/80 |
| 选择、缓存失效和目录归属 | selection-before 7/8、junk-lifetime-before 5/43、ownership-before 3/3 失败 | 对应复测 54/54、117/117、138/138 |
| 列表不完整 | 工厂初测 13/19 失败，Store 结束计数反例 6/7 失败 | [清单诊断](docs/audit/inventory-diagnostics.md)，最终 47/47 |
| 图标及 XML | lazy-icon-before 4/23、xml-before 2/2 失败 | 23/23、78/78，另见[性能](PERFORMANCE-REPORT.md) |
| 界面 | 原 5 项通过，新增 8 项交互失败。待重启时单独新增的用例也曾两次失败 | 37 项全过，含目标一致性、资格、预检、重复点击、冲突和末页状态 |
| 原生尺寸 | 首轮脚本报 28 张，但像素复核发现 24 张不符合请求 | 严格核对宽高，增加 8 项宿主测试和 4 张短工作区截图，最终 32 张均符合 |
| 依赖与打包 | 初测 13 项运行时检查中 6 失败，旧候选缺材料，过期日志或 JS 可混入 | RuntimeDependencyTests 20/20，验包器 15/15，实际 ZIP 反解通过 |

## 3. 最终包真实隔离实测

Windows 实机上以每次生成的随机标识划分测试目录、卸载登记和独立 HKCU 子树。引擎数据、备份、回收、日志均另设根目录。只读枚举会接触本机应用元数据。**实际卸载只针对本轮创建的专用样本**。没有卸载日常软件或游戏，也未在系统盘上制造真实空间耗尽。

| 序号 | 输入及判定 | 结果 |
| --- | --- | --- |
| 1 | 真 NSIS 安装两轮，按名称及身份检测，检查缺授权拒绝，静默卸载并等待子进程。验证负载、登记、中文目录、多类型注册表、预演、回滚和审计 | 两轮均识别 Win32 / NSIS，每轮命中两项。未选择时删除 0，明确选择时清理 2。文件字节、DWORD、BINARY 和登记恢复均通过 |
| 2 | 专用 PowerShell 整目录删除登记 | 直接回收接管，未按危险脚本执行。内容和登记均恢复 |
| 3 | 进程占用同卷目录里的文件 | 原件和同级文件均保留，未发生逐个删除 |
| 4 | 在原位置创建新的非空冲突项 | 不覆盖新对象，备份保留 |
| 5 | 另一进程持有全局写锁 | 竞争写入被拒绝，释放后可继续 |
| 6 | 专用 CMD 删除指令 | 文件和登记由受控回收流程处理并恢复 |
| 7 | 两个显示名完全相同的样本 | 名称选择被拒绝，两个程序均未运行 |
| 8 | 按唯一 ID 选中，程序退出 0 但未卸载 | 只启动指定项，结果不误报完成 |
| 9 | 选择后部分对象失效，另测试损坏的备份 | 失败时未部分清理，损坏的备份保留，合法副本可重试 |
| 10 | 卸载登记已消失，NSIS 安装负载和卸载映像仍在 | 不把仅移除登记当作卸载完成 |

[本机脚本](.github/scripts/Test-PortablePackage.ps1)先验证目录和 ZIP，再通过 `OU_E2E_PACKAGE` 指向刚解压的目录执行 [test-e2e.mjs](tools/test-e2e.mjs) 和 [test-crash.ps1](tools/test-crash.ps1)。整个验包阶段耗时 151.518 秒，出口 0。事后再次核实安装器、四处目录和四处注册表路径均不存在，未发现中断夹具遗留目录。交付压缩包直接复制已测 ZIP，重新计算散列，验证器生成的 JSON 与首份字节一致。

### 三次独立进程退出

[中断夹具](tools/fixture-recovery/InterruptedProcess.cs)加载受测包的 Core，在指定动作已执行而整批尚未结束时使独立进程退出。新 CLI 进程读取每份未完成批次，先预演再还原并重复执行。子进程退出码为故意设计的检查点。

| 退出点 | 退出码 | 已记入条数 | 可恢复 / 实际恢复 / 重复恢复 |
| --- | ---: | ---: | ---: |
| Move 后 | 81 | 1 | 1 / 1 / 0 |
| RemoveKey 后 | 82 | 2 | 2 / 2 / 0 |
| RemoveValue 后 | 83 | 3 | 3 / 3 / 0 |

第三组另建三个冲突对象，预演和执行均报告失败 3、还原 0。撤去夹具冲突后恢复 3，逐项核对文件摘要和 DWORD、BINARY、QWORD。正式还原后重复执行均为 0。另一次实际服务器重启中断早期测试，确认没有残留写进程并复查该专属批次后，恢复 2、再次恢复 0，已清场。它独立保留在验收记录中，未计入上表。

真实跨卷样本的 TRX 有 12 条 `physicalCrossVolume=True`，源 G、目标 C。磁盘不足通过暂存后抛出 `0x80070070` 注入。没有实施断电、设备移除或物理盘满测试。恢复动作完成但状态尚未补记由构造中间状态验证。真实独立进程退出覆盖的是清理阶段，不能据此承诺任意断电点均能自动回滚。

## 4. 准确性和真实界面

| 指标 | 样本和分母 | 结果 |
| --- | --- | --- |
| 程序识别 | 两次已知身份、版本和封装的正向安装，另设同名歧义和唯一 ID 负例 | 正向 2/2，歧义不启动，按 ID 只启动指定项 |
| 名称分类 | [22 组标注样本](docs/audit/bcu-scanners.md)，其中 8 个正例、14 个反例 | 基线正确 10/22。最终正确 22/22，TP 8、FP 0、FN 0、TN 14 |
| 残留发现 | 上述正例与真实 NSIS 每轮预置的目录、注册表键分开统计 | 名称召回 8/8，NSIS 发现 4/4 |
| 残留误报 | 名称负例中误命中的比例 | 基线 10/14，修复后 0/14。真实测试每轮恰好返回预置的两项 |
| 默认选择 | 纯名称达到 BCU 高置信的样本和查找残留时的实际默认项分开统计 | 高置信从 15/22 降至 0/22。两轮真实名称查询 0/4 默认勾选，未选择时实际移除 0。默认集合为空时不计算精确率 |
| 恢复完整性 | 两轮 NSIS 各两个残留项，另测卸载登记与三次进程中断 | 4/4 残留项通过内容核对，登记 2/2，三个中断批次累计 6/6。分母不含厂商自行移除的其他数据 |

测试没有为全机软件建立独立真值清单。以上指标不外推到所有用户或所有程序。范围限制、遗漏原因和逐个扫描器的命中条件见[扫描器记录](docs/audit/bcu-scanners.md)。

- 原生窗口按墨玉黑曜、素纸暖白、北欧雾蓝、松烟黛绿四个主题各捕获应用、深度残留、恢复、设置四页。在 1220×780、100% 下共 16 张。四页再分别捕获 980×620、100%，1440×900、125%，1920×1080、150%，1500×690、125%，增加 16 张。
- 每张核验实际像素、不同散列及采样颜色数。本次颜色数为 95–571。逐张查看了标题栏、选中行与详情是否一致、主要按钮、目录换行、恢复和残留空状态、主题选择及设置滚动区域。无白屏、相同整页或关键按钮相互覆盖。短页面的部分详情和设置位于滚动区。没有为此切换用户显示器的物理 DPI。
- 真实截图使用仿真 HKCU 登记与不可执行的预览文件。页面加载与原生消息走实际宿主。包括卸载确认、键盘、重复点击、批次部分失败和恢复冲突在内的交互测试使用 React + jsdom 和内存消息替身。GUI 的实际写入、真实 UAC 窗口和各厂商交互对话框没有进行端到端点击。
- 本机原始日志与 TRX 保存在 `out/audit-7561e2e/evidence/`。原生 PNG 位于 `out/audit-7561e2e/ui-final-2/screenshots/`。最终解压验收日志位于 `out/accept-d8904b23789f4d7cb10a8a9764112fc5/`。原始材料可能含个人路径，未打进便携包。[脱敏目录](docs/audit/evidence/)只保留核对所需结果。

## 5. 复跑入口

需要 Windows x64、.NET SDK 与桌面运行时 8、WebView2、Node 24、pnpm 11.22.0、Python 3、PowerShell 7 和 NSIS 3。实测 SDK 8.0.428、运行时 8.0.34、Node 24.11.1、Python 3.12。先在独立工作副本中运行，使用普通账户，不与另一套全局锁测试并发。下列命令按顺序列出，每个非零退出都应停止并查看原因。打包会替换本地 `dist/OpenUninstall` 并把上一包留在 `out`。

```powershell
dotnet build OpenUninstall.sln -c Debug -p:Platform=x64 -m:1 --nologo
dotnet build OpenUninstall.sln -c Release -p:Platform=x64 -m:1 --nologo
pnpm --dir web install --frozen-lockfile
pnpm --dir web test
pnpm --dir web build
pnpm --dir web audit --prod
pnpm --dir web audit
dotnet list OpenUninstall.sln package --vulnerable --include-transitive
dotnet list OpenUninstall.sln package --deprecated --include-transitive
python -B .github/scripts/check-ci.py
python -B tools/check-resources.py --report
$env:OU_NO_SIGN = '1'
node tools/build.mjs
dotnet test src/OpenUninstall.Tests/OpenUninstall.Tests.csproj -c Release -p:Platform=x64 -m:1 --nologo -- RunConfiguration.TreatNoTestsAsError=true
dotnet test src/OpenUninstall.Host.Tests/OpenUninstall.Host.Tests.csproj -c Release -p:Platform=x64 -m:1 --nologo -- RunConfiguration.TreatNoTestsAsError=true
dotnet test src/OpenUninstall.ProviderAudit.Tests/OpenUninstall.ProviderAudit.Tests.csproj -c Release -p:Platform=x64 -m:1 --nologo -- RunConfiguration.TreatNoTestsAsError=true
./.github/scripts/Test-PortablePackage.ps1 -Local
./tools/test-render.ps1 -Package dist/OpenUninstall
python -B tools/audit-inventory.py
```

本轮另给 `dotnet test` 指定了各自的 TRX 文件名、证据目录及隔离数据根。CI 离线检查器还用到了本机 PyYAML。独立工具 `actionlint v1.7.9` 对 `ci.yml` 与 `release.yml` 返回 0，无诊断。见[性能复跑](PERFORMANCE-REPORT.md)及[最终边界](FINAL-WALKTHROUGH.md)。
