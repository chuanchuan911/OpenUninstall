# 卸载与残留清理复核

2026-12-26 首轮隔离副本。基于 `7561e2e2cd6e4c2056752a844a55580610d91ecc` 加当时工作区改动。下文行号和结果对应复制时的代码，主线正在并行整改。未发现足以定为 P0 的证据。优先阻断目标产品冲突、高危项自动确认和无法证明卸载完成时的后续清理。

## 复现结果

新增 [EngineRecheckTests.cs](../../src/OpenUninstall.Tests/EngineRecheckTests.cs)。Windows x64、.NET SDK 8.0.428、运行时 8.0.34、VSTest 17.11.2、xUnit 2.9.2、VS 适配器 2.8.2。11 项中 10 项在安全断言处失败，1 项对照通过，退出码 1。没有夹具初始化失败。下表以测试方法起始行定位。A、B 为不同的随机 GUID。失败表示首轮行为违反表中预期，未执行任何卸载或清理。

|优先级和测试行|最小输入|首轮观察与应有行为|
|---|---|---|
|P1 · 47|WindowsInstaller=1，注册键 A，标准 `/I{A}`，静默 `/X{B} /qn`|允许静默卸载 B。应拒绝产品冲突。|
|P1 · 60|同一类键 A，仅标准 `/I{B}`|转换成 `/X{B}` 后仍允许。标准模式也必须核对产品。|
|P1 · 72|Bundle 键 A，`Package Cache\{A}\setup.exe /uninstall`，无静默值，调用 BCU 的 MSI 命令补全器|标准计划保留厂商程序，静默计划改用 `msiexec /qb /X{A} REBOOT=ReallySuppress /norestart`。Bundle GUID 不足以认定 MSI 产品，应保留可信厂商操作或禁用静默。|
|P1 · 92|Example Driver 只有 `QuietUninstallString`，参数 `--unattended`|高危标准计划仍允许执行并称“仅允许交互”。不能把来源明确的静默值提升为交互命令。|
|P1 · 102|临时 Chocolatey 清单，标题 Example Driver，包 ID 为 example|高危标准计划允许 `uninstall example -y -r`。应拒绝自动确认或提供可验证的交互操作。|
|P2 · 118|CLI 注入单项和批次均成功、退出码 3010、带“需要重启”提示的结果|人类可读输出称“已卸载”，丢失重启提示。应明确待重启，避免宣称最终完成。|
|P1 · 156|同名同目录的便携程序从 `unins000.exe` 换为 `unins001.exe`|后验返回已不在。应视为仍在或未能确认。|
|P1 · 172|旧卸载注册键已不存在，新键下名称、目录、卸载命令相同|后验也返回已不在。更换注册键不足以证明产品已移除。|
|对照 · 189|同一 Chocolatey 包 `RatingId = Choco example`，显示名称改变|通过。虽然计算 ID 变化，卸载后验仍识别同包。|
|P1 · 200|同包改名重现，旧包的一项手选注册表键已有有效观察值|清理前 `LiveOwnership.Reject` 返回 null。应沿用包身份核对并阻止清理。|
|P1 · 218|无注册项的 SimpleDelete 便携目录，预览后新增 `new-content.txt`|重建计划仍匹配原令牌。应要求重新确认发生变化的目录内容。|

### 从断言到实际影响

- **产品与命令来源**。BCU 的 `Factory/RegistryFactory.cs` 164–186、293–317、355–366 和 `Factory/InfoAdders/UninstallerTypeAdder.cs` 59–63、`MsiUninstallStringGenerator.cs` 12–23 会把分属不同来源的命令带入 MSI 分支。`UninstallPlan.cs` 50–51、95–102 与 `BcuEngineService.cs` 1495–1510 可验证操作形态或改写开关，却没有把实际操作数与可信产品身份逐一对齐。即使执行后发现 A 仍在，A 的备份也无法恢复已误操作的 B。Bundle 情形更常见的结果可能只是命令失败。测试只检查命令生成，未证明存在对应的另一个已装产品。回归时需保留合法 MSI 正例，避免仅因测试中的假程序路径受限而掩盖产品冲突。
- **交互承诺**。`RegistryFactory.cs` 179–186、`QuietUninstallStringCopier.cs` 10–13 会补齐缺失命令。`ChocolateyFactory.cs` 55–68 在生成命令时已带自动确认。`UninstallPlan.cs` 34、50–68、133–134 和弹窗 `UninstallModal.tsx` 246–255 按请求模式展示风险。即使命令文本准确，用户也可能没有所承诺的二次交互机会。另见 `ScoopFactory.cs` 182–188 的 `-NonInteractive` 和全局范围参数，需逐项区分执行环境、包范围和厂商向导。此处未运行脚本。
- **结果语义**。`BcuEngineService.cs` 579–590、617–628、1593–1613 允许 MSI 3010 保持成功标志，同时写入警告并跳过该项自动扫描。弹窗 101、415–429 展示警告。`CliApplication.cs` 210–218 的普通输出仅按成功分支报告，JSON 仍可从子项读取警告。第 118 行只验证普通输出，未运行 CLI 入口或产生系统重启。
- **后验与清理**。`BcuEngineService.cs` 651–665、2520–2528 依赖旧键、计算 ID 及部分来源的 `RatingId`。前两者可随注册或命令变化。按 576–613 行，返回 0 且后验漏判的项目可进入自动残留扫描。扫描后仍有独立清理检查，未证明发生自动删除。建议对同名、同目录及一致的厂商或命令等组合证据返回“仍在”或“无法确认”，避免只按目录存在断定已安装。`LiveOwnership.cs` 18–35、58–69 未同等检查原始残留所属包的身份。`Models.cs` 52–70 的应用 ID 和名称与 `JunkSelectionPolicy.cs` 41–61 的内容观察值都不能单独证明归属未变。第 200 行手工构造待复核候选，未证明扫描器会自动推荐该键。
- **目录确认范围**。`UninstallPlan.cs` 106–129 未绑定目录树内容。`BcuEngineService.cs` 532–540、1655–1692、1725–1726 重新校验计划后才交给 `RecoveryJournal.cs` 56–78 在移动时观察目录。新增文件可随整个目录进入回收批次，能否恢复取决于该批次。可在用户选择目录回收时生成观察值，并像残留清理 966–984 行那样在变更前核对。第 218 行仅验证令牌。

## 仅由代码路径支持的风险

以下各项未纳入上表的失败计数。行号以 Core 的 `BcuEngineService.cs` 和 BCU 的 `third_party/bcu/source` 为基准。

1. **P1，恢复入口不完整**。1725–1765 行的已注册 SimpleDelete 把目录与卸载键都写入批次，但在有单独注册表备份时优先返回 `.regbak.json`。按 705–740 行、`CliApplication.cs` 115–118、217 和弹窗 429 行操作该路径，只能恢复键。应优先返回完整 `manifest.json`，并验证按结果中给出的路径能一并恢复两者。清单仍可能从恢复中心找到。
2. **P1，超时和重启后批次仍可能继续**。`SteamHelper/SteamUninstaller.cs` 26–39、`StoreAppHelper/AppManager.cs` 35–46 及各自 `Program.cs` 85–88、56–59 有独立超时并返回 1460。外层 541–542、1569–1613 行可将已经退出的助手归入普通失败，无法保证底层操作也已停止。MSI 1641 表示已启动重启，见 `ResultWin32.cs` 2516 及 `BulkUninstallEntry.cs` 500，Core 同样未单独处理。另在 1499、1507、1530 行，原命令已有静默开关可跳过追加禁止重启参数。应分别核对静默和重启策略，遇到未决执行或已开始重启应停止后续写入。
3. **P1，刷新不等于完整可核验**。229–305、640–665、917–918 行确有强制刷新，缓存主要补图标和大小。全局列表非空不足以证明目标来源成功返回。`RegistryFactory.cs` 61–94、250–290、`ApplicationUninstallerFactory.cs` 304–322、`FactoryTools.cs` 25–64 可跳过出错项或产生空结果。若其他来源有数据，本次来源失败仍可能表现为程序消失。扫描锁释放后再读共享列表和可变的扫描盘设置也缺少同一代快照的保证。建议随快照携带范围与各来源完成状态，覆盖不足时禁止报告已卸载和自动清理。
4. **P2，重扫与旧结果**。794–855 行按名称扫描可复用已有列表，719–741 行恢复仅使扫描设置失效。1819–1840、1980–1986 行的空目标或异常分支可能保留上一批残留 ID。Web 在 `App.tsx` 432 行附近有失效和刷新处理，清理 917–984 行还有活跃程序和观察值复查。建议让每次重扫先失效旧批次，并逐一验证空结果、失败和恢复后的调用。
5. **P1，关键数据归属不足**。`UninstallPlan.cs` 63、107–114 行的壳命令删除计划应核对原操作数与实际回收目录是否等价，单文件删除不能扩大到整个安装目录。`SpecificUninstallerKindScanner.cs` 20–38、56、`UninstallerLocationScanner.cs` 32–36、`JunkCreatorBase.cs` 69–88 可能把含卸载器的子目录视为强关联。1918–1943、2347–2351 行对安装根的手选规则未必覆盖含其他数据的子目录。`SoftwareRegKeyScanner.cs` 140–155 行的安装路径和无子键也不能证明其余值可删。2147–2180 行对厂商一级键检查子键数量及发布者名称，单个子键、发布者缺失或别名仍可能漏判。归属未确认的目录、共享厂商键和含未知值的键应默认不选，优先限定到有证据的文件或值。
6. **P1，启动项关联**。旧应用对象传入 545–546、576–613 行的后续扫描。`StartupJunk.cs` 24–26 与 `StartupEntry.cs` 124–135 的存在检查不能排除同名启动项已经改指向。`ShortcutJunk.cs` 59–64、95–101 与启动项扫描也可能各自收录同一快捷方式。2266、2327、2344–2351 行按种类区分 ID，`JunkSelectionPolicy.cs` 32–39、67–75 和嵌套选择裁剪不能保证同物同策略。两项已交独立复核，本文件未添加对应测试。

## 核对通过的路径与证据限制

- Web 的 `App.tsx` 165–187、`safetyLogic.ts` 13–33、`UninstallModal.tsx` 70、86–94、333–343 选择对应模式的实际计划。Host 的 `HostPolicy.cs` 85–118 和 `MainWindow.Rpc.cs` 148–156 传递确认信息。Core 383–404、423–435、532–540、1569 行刷新重建计划，`JobProcessRunner.cs` 402–422、437、468–475 消费解析后的命令。令牌包含程序大小和修改时间，未绑定二进制内容。CLI 的预演与应用是独立调用，`CliApplication.cs` 95–99、170–210 不会沿用上一次预演的令牌。
- `UninstallManager.cs` 25–38 使用 Steam AppID 和 Store 包全名，`FactoryTools.cs` 112–125 为 Scoop 和 Chocolatey 保留来源标记。标记能限定命令来源，仍需独立核对包身份、作用域和确认方式。
- `ComScanner.cs` 32–42、91–98 限定缺失的私有绝对路径及无子键的 InprocServer32 或 TypeLib 叶节点。Core 2046–2068、2183–2190、2268–2291、2344–2351 行区分注册表值和键，Classes 默认不选。`LiveOwnership.cs` 67 行及 `RecoveryJournal.cs` 88–150 有存活检查和观察值核对。仍应在首次记录观察值时重验叶节点和原目标，避免扫描至首次观察间已换成另一个缺失路径或新增子键。Web 显示值名，CLI 普通残留列表 238–239 行只显示路径，258–267 行选择器不支持该值类型。
- 既有 `EnginePlanAuditTests.cs` 19–35 的手工条目不能覆盖 BCU 读取和补全。`tools/test-e2e.mjs` 207–237 分开执行 CLI 卸载与残留选择，315–320、424–429 自行查找回收清单，456–477 覆盖原键仍在和路径消失。无法据此推断返回的恢复路径完整、跨版本身份稳定，或交互模式确实需要确认。此前 66/66、54/54 及 9 组沙箱结果均未在此复跑。

## 隔离复现方法

在全新 GUID 临时目录按原相对位置复制 Core、Cli 和 `assets/icon.ico`，排除 `bin`、`obj` 和目录联接。`third_party/bcu/source` 下复制 KlocTools、UninstallTools、HelperTools 及同级的 `GlobalAssemblyInfo.cs`、`Directory.Build.props`、`Licence.licenseheader`、`app.manifest`。测试项目只复制项目文件、`TestEnvironment.cs` 和本次测试文件。临时副本根目录作为当前目录，在已有本地 NuGet 缓存的环境执行以下 PowerShell。

```powershell
$copyRoot = (Get-Location).Path
$env:TMP = $copyRoot
$env:TEMP = $copyRoot
$project = 'src/OpenUninstall.Tests/OpenUninstall.Tests.csproj'
dotnet restore $project -p:NuGetAudit=false -p:RestoreSources="$copyRoot" --verbosity quiet
dotnet test $project --no-restore -c Release -m:2 --filter 'FullyQualifiedName~OpenUninstall.Tests.EngineRecheckTests' --logger 'console;verbosity=normal' -p:NuGetAudit=false
```

每例使用独立的临时目录，涉及注册表时新建 `HKCU\Software\OpenUninstall\Baseline_{GUID}` 键。测试只读取单一合成注册项或自建包清单，程序和包文件均为无执行能力的文本。Bundle 用例在生成命令后将系统程序路径替换为临时文本文件。后验直接注入两份内存集合并调用 `IsEntryStillInstalledAfterRefresh`，CLI 注入内存回调。未枚举真实安装清单、运行卸载器、进入全局互斥锁、执行真实清理或跑 E2E。

首轮副本的 SHA-256 前 16 位为 `BcuEngineService.cs EAD7F2BB4E0298F8`、`LiveOwnership.cs 458CE69F14F69BFB`、`JunkSelectionPolicy.cs 09750222EACC4B31`、`UninstallPlan.cs B28621B6DF23A4DD`、`Models.cs C06B335279BFB5EE`、`CliApplication.cs 4B25B86468095A60`、`RegistryFactory.cs 25A73800B4601A83`、`MsiUninstallStringGenerator.cs 4641ED9277C90963`、`EngineRecheckTests.cs 5386E11243A5BEA3`。
