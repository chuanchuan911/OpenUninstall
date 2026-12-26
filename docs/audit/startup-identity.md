# 启动项身份与重复候选复核

2026-12-26，OpenUninstall 2.0.1 工作区，基线提交 7561e2e2cd6e4c2056752a844a55580610d91ecc 加当时未提交的更改。Windows x64，.NET SDK 8.0.428，运行时 8.0.34，xUnit 2.9.2，VS 适配器 2.8.2。

## 实测结果

在独立 GUID 临时副本中按下列过滤器运行 Release 测试。所有编译产物均在副本中。每例使用独占临时目录，注册表样本仅位于 `HKCU\Software\OpenUninstall\Baseline_<GUID>\Run`。用 WScript.Shell 在临时目录写入真实 .lnk，目标为虚构的 `Orbit Studio\sample.exe` 和 `Orbit Studio Pro\sample.exe`。未创建或执行目标程序。

~~~powershell
dotnet test src/OpenUninstall.Tests/OpenUninstall.Tests.csproj -c Release -p:NuGetAudit=false --filter 'FullyQualifiedName~StartupIdentityTests|FullyQualifiedName~StartupUsesTheTargetCommandAndRejectsASharedTree'
~~~

|阶段|总计|通过|失败|测试运行时间|
|---|---:|---:|---:|---:|
|修复前，13 个新增用例和 1 个原有对照|14|1|13|37.2922 秒|
|修复后，同一组|14|14|0|4.6545 秒|
|补充生产枚举、启动目录与环境变量用例|18|18|0|5.9210 秒|
|再补仅参数提及目标应用的两种情况|20|20|0|5.4057 秒|

以上为各次独立运行的 VSTest 结果，耗时受本机负载影响。最终副本中的 10 个相关源码及测试文件均已与共享工作区逐个核对 SHA-256。

|修复前的实际观察|失败例数|修复后的断言|
|---|---:|---|
|同名 Run 值或快捷方式改指另一应用，或只将 --quiet 改为 --new，仍返回启动项。快捷方式还原了旧时间戳。|4|旧项失效，残留扫描不再返回它。|
|展开结果相同但原始值改变，以及含空格的未加引号命令，仍被识别为可清理。|2|核对值类型、未展开文本和当前展开结果，拒绝歧义命令。|
|扫描器返回后再换目标，首次记录指纹仍允许新对象。|2|拒绝观察替换件，即使传入替换件的有效指纹，清理前复核仍拒绝。|
|不同应用接管原安装目录后，复核仍放行。|2|重新检查启动程序安装目录与在用应用的重叠。|
|同一 .lnk 或同一注册表值分别得到 startup 与 file 或 regValue 两种键。|2|同一物理路径或键名加值名产生相同去重键。|
|启动项 6 分、需确认，普通文件 4 分、高置信，按分数合并得到高置信。|1|两种输入顺序均保留需确认且默认不勾选，保留安全否决和跨应用冲突。|

后续用例通过带有临时路径的 StartupPointData 调用生产枚举方法。RunOnce 标志将 6 分降至 1 分。值换成 DWORD、链接损坏、原始字节不变但环境变量改变指向、仅在参数中出现旧应用路径，都无法通过核验。临时用户和公共启动目录中的链接由普通快捷方式扫描器跳过，同级 StartupPlus 中的链接保留一次。旧链接更换参数后也不会退回普通文件候选。

## 改动范围

- BCU 的 Startup/Normal/StartupEntryFactory.cs 和 StartupEntry.cs 在枚举时记录位置及命令身份。注册表保留类型、原始文本与展开后的命令，快捷方式记录解析目标和主数据流 SHA-256。只允许能明确解析为直接本地 .exe 的活动启动项进入清理。
- BCU 的 Junk/Finders/Misc/StartupJunk.cs 和 ShortcutJunk.cs 先核对原始身份和独占目录，普通快捷方式扫描跳过两类启动目录。
- Core 的 BcuEngineService.cs 仅改 ScanJunkInternal 和 MapJunkDto。先保留启动项原始节点，再按实际文件路径或规范化键名与值名合并。JunkSelectionPolicy.cs 的 MergeEvidence 按置信等级、分数依次比较，Observe 调用 StartupIdentity.cs 的专用核对。注册表身份检查和指纹使用同一份快照，快捷方式解析、身份核对与文件指纹计算期间拒绝写入和重命名。
- LiveOwnership.cs 的 Reject 在清理前复查安装位置和观察值，继续沿用恢复日志原有的文件及注册表指纹格式。卸载、后验及日志写入逻辑未改。
- [StartupIdentityTests.cs](../../src/OpenUninstall.Tests/StartupIdentityTests.cs) 新增 19 例。[BcuScannerAuditTests.cs](../../src/OpenUninstall.Tests/BcuScannerAuditTests.cs) 仅更新原启动项夹具，把伪装成 .lnk 的文本和反射改写路径换成真实临时快捷方式，保留全部原断言。

## 边界

未访问真实 Run 项或枚举真实启动目录，未提权，未执行实际卸载、清理、E2E 或全套测试。通过隔离输入分别验证扫描、映射、合并、观察和清理前复核，没有驱动界面点击或执行磁盘删除。用户与公共启动目录任一无法确认时，普通快捷方式扫描保守跳过。超过 4 MiB 的链接、可能达到解析缓冲区截断边界的目标、非直接可执行命令均不进入启动项清理。校验以位置、命令和内容为依据，无法区分同一位置字节完全相同的替换件，也不提供跨进程持续锁定。
