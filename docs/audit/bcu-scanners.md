# BCU 残留扫描器审计

基线为 `7561e2e`。范围是 `third_party/bcu/source/UninstallTools/Junk` 的 37 个原文件，另加本次抽出的路径检查 `JunkPath.cs`。宿主的安全闸门、回滚、清理执行和工厂生成逻辑仅查阅调用点。测试位于 [BcuScannerAuditTests.cs](../../src/OpenUninstall.Tests/BcuScannerAuditTests.cs)。

## 复验方式和结果

只运行下列筛选测试。首轮先加入基线可编译的 20 项，留存失败输出后才修改 Junk 源码。后续增加了 22 项，不改动已有测试。

```powershell
dotnet test src/OpenUninstall.Tests/OpenUninstall.Tests.csproj --no-restore --filter FullyQualifiedName~BcuScannerAuditTests --logger "console;verbosity=detailed" -m:1
```

Windows x64，.NET 8。基线 **5/20 通过、15/20 失败**，首次修复后原 20/20 通过，扩展后 **42/42 通过**。基线失败包括四个路径边界、三个 Steam 参数误匹配、名称矩阵、版本与厂商冲突、其他程序的卸载器目录、共享卸载器、孤儿目录、两种合并问题和空证据。空集合的首个断言先抛错，后续数值散列与重复项的问题由源码检查发现并在修复后验证。

`KnownTruth_NameRecognitionAndSelection` 对 22 个产品名与目录名组合逐一标注。每次只计指定目录是否出现在真实 CommonDrive 扫描结果中。正例有原名、大小写与下划线、带版本原名或无版本目录、独立厂商前缀、点号及两个中文短名。反例有 Pro、单字符差异、旧备份、另一版本、Helper、厂商名与相似厂商、中文近名等。这里的高置信指 BCU 的 Good 或 VeryGood，宿主还会检查是否在用、安全权限和类型。

| 指标 | 基线 | 修复后 |
| --- | ---: | ---: |
| 真阳性 / 正例（召回） | 6/8 | 8/8 |
| 假阳性 / 反例 | 10/14 | 0/14 |
| 真阴性 / 反例 | 4/14 | 14/14 |
| 精确率 | 6/16 | 8/8 |
| 正确分类 / 总数 | 10/22 | 22/22 |
| 纯名称达到高置信 / 总数 | 15/22 | 0/22 |
| 反例达到高置信 / 反例 | 9/14 | 0/14 |

独立的共享路径表从 1/5 正确到 5/5，Steam 操作数表从 3/6 到 6/6。新增路径归属表有 4 个正例、10 个反例，分别命中 4/4、排除 10/10。独占安装目录、卸载器文件、安装树内的卸载器目录三个直接证据样本都达到高置信（3/3）。这些集合使用不同的判定单位，不能相加作为真实软件的识别率。

测试按用例在系统临时位置新建 GUID 目录，联接点及其重定向目标均在同一临时根内。只在样本内创建文件、目录和一个 NTFS 联接点，测试结束删除样本。注册表测试以纯函数、内存结果和注入缓存为输入，没有创建、改写、删除真实注册表项。未调用实际卸载、清理、备份、还原、外部包管理命令、全套测试或 E2E。

## 运行时发现与逐项结论

`RuntimeInventory` 通过 `ReflectionTools.GetTypesImplementingBase<IJunkCreator>` 对实际加载的 UninstallTools 程序集取类型，用 `Activator.CreateInstance` 逐个构造并断言名称。两次运行都得到 **23 个可构造类型**，包括下表 21 个 Finder、`UninstallTools.Junk.ProgramFilesOrphans` 和 `UninstallTools.Factory.SteamFactory`。普通扫描现在只从该程序集发现，按全名排序，跳过单独入口的孤儿扫描，目标没有适用安装目录时跳过 COM 预加载。构造成功只证明运行时发现，不等于读取过每个真实系统数据源。

下表编号对应 `UninstallTools.Junk.Finders` 下的命名空间和同名源码文件。所有行均逐文件阅读并经运行时构造。最后一列单独标记实际检查深度。

| # | Finder | 基线问题及处理 | 定向验证 |
| --- | --- | --- | --- |
| 1 | Drive.CommonDriveJunkScanner | 去扩展名和空目录加分把 .old、近名抬高。保留完整名称，拒绝冲突所有者，按层扫描，每根最多检查 4096 个目录，根和子项都避开联接点，缓存仅属于当前实例。 | 22 组名称、同名版本与近似厂商、联接根、同构夹具 |
| 2 | Drive.InstallLocationScanner | 原有路径校验只排除部分根。共享基类检查本地路径、目录属性、受保护位置、其他安装与卸载路径，保留 Store 风险。 | 私有正例、共享卸载器、重解析祖先 |
| 3 | Drive.PrefetchScanner | 同名 EXE 无法区分路径。校验八位十六进制后缀，最多读 8192 项，排除其他软件也使用的名称，单独命中仅供复核。Windows 目录由最终过滤器保护。 | 注入文件索引，独占和同名 |
| 4 | Drive.SpecificUninstallerKindScanner | InstallShield 曾直接推荐整个父目录。要求文件位于私有安装树内，MSI 仅处理实际 .msi，跳过系统和重解析路径。 | 私有 Inno 与共享 InstallShield、Inno |
| 5 | Drive.UninstallerLocationScanner | Program Files 文本前缀及任意目录通配 GUID 会误伤。检查分段包含和归属，Windows Installer 缓存只检查确切 GUID 目录，最终保护 Windows 路径。 | 注入临时程序根，内外目录 |
| 6 | Drive.WerScanner | 旧逻辑按首个下划线截断后做前缀匹配。要求 AppCrash_ 开头并完整匹配含下划线的 .exe，限制每个档案目录 4096 项。 | 注入精确、截断、扩展及共享名称 |
| 7 | Misc.ShortcutJunk | 任意 Steam 字样及孤立数字曾触发匹配。改为识别启动协议或 steam.exe 的 -applaunch 参数，普通链接须指向独占安装目录。每根最多看 8192 项、读 2048 个链接，深度上限 8，跳过重解析项。 | 六组 Steam 参数，未解析真实 .lnk |
| 8 | Misc.StartupJunk | 直接信任关联启动项可能查询 WMI 服务或任务。仅接受启用的普通启动项、私有命令路径并检查仍存在。 | 临时启动文件，独占、近名和共享 |
| 9 | Registry.AppCompatFlagScanner | 文本前缀会混淆 Orbit 和 Orbit Pro。仅接受私有安装目录内的值名。 | 共用路径判定表 |
| 10 | Registry.AudioPolicyConfigScanner | 去盘符后 Contains 会跨卷命中。只接受可还原盘符的完整 EXE 路径，无法映射的设备路径跳过。 | 解析与路径判定 |
| 11 | Registry.ComScanner | 同 GUID 合并不同 hive、位数、版本，随后扩散到 ProgID、接口及扩展。按原视图保留直接 InprocServer32 和 TypeLib 版本平台叶键，模块确已缺失才供复核。取消接口、扩展交叉扫描，每个分支有 8192 项预算。 | 注入跨 hive、跨版本和已存在 DLL |
| 12 | Registry.DebugTracingScanner | 仅凭文件名给直接证据。只读打开，限制已知 RAS 后缀，排除重名 EXE，仅供复核。 | 共用后缀解析和 EXE 名缓存 |
| 13 | Registry.EventLogScanner | 旧实现把多文件字符串当单一路径。要求精确来源名，分号分隔的所有消息文件都归属目标，仅供复核。 | 混合路径与同根路径 |
| 14 | Registry.FirewallRuleScanner | 首个 App 字段和文本前缀可能错误归属。只接受唯一完整 App 字段和分段匹配。 | 重复 App、其他字段、真实字段格式 |
| 15 | Registry.HeapLeakDetectionScanner | 文化相关小写及 EXE 重名误判。使用 OrdinalIgnoreCase 索引和独占文件名，仅供复核。 | 注入诊断缓存 |
| 16 | Registry.InstallerFoldersScanner | 旧判断遗漏嵌套及卸载器冲突。允许精确根和子目录，排除冲突树。 | 同根、兄弟和嵌套路径 |
| 17 | Registry.RegisteredApplicationsFinder | 根据值名递推删除厂商父键、Store 相对键过宽。检查相对 Software 路径及 Capabilities 后缀，要求唯一指向且拥有者名称匹配，停止推导父键。 | 五组路径格式 |
| 18 | Registry.SoftwareRegKeyScanner | 任意默认值可能把整棵树判给目标，跨 hive 复制证据放大误判。现逐根独立判断，优先首层，每根最多检查 4096 项。名称精确匹配且无冲突才产生候选。仅已知路径字段全部支持归属且没有子键时增加直接证据。 | 同构夹具内存名称判定、其他版本 |
| 19 | Registry.TracingScanner | 原先任意下划线后缀都能命中。与 DebugTracing 共用 RAS 后缀解析并检查其他所有者。 | 合法后缀和备份名 |
| 20 | Registry.UninstallerKeySearcher | 仅存在即加 20 分，MSI 还会全量枚举共享组件。限定卸载产品叶键，复核当前显示名和已知版本、厂商。仅按确切产品码查 Products、Features，均需人工复核。 | 五组卸载键结构，不操作 MSI |
| 21 | Registry.UserAssistScanner | 两个 GUID 括号错误，解码后按字符串前缀匹配。修复 GUID，按分段路径匹配，保留原始值名作为身份。 | 四个 GUID、ROT13 中文往返、共用路径判定 |

## 其余源码和接入路径

| 文件或入口 | 结论 |
| --- | --- |
| IJunkCreator.cs、Finders/JunkCreatorBase.cs、JunkPath.cs | 保持 Setup、FindJunk 契约。统一驱动器绝对路径语法、大小写、斜杠及双向分段重叠，拒绝相对路径、设备路径、UNC、遍历和备用流。实际文件扫描从卷根向下检查重解析点。 |
| JunkManager.cs | 分离发现与执行，按扫描器隔离构造、Setup 和延迟枚举异常，Trace 记录，丢弃失败批次，不弹窗。按类型及真实资源身份合并，注册表值使用键路径和原始值名，启动项使用类型、位置及命令。同一资源跨目标保留归属并一并降级。注入异常扫描器验证后续正常结果与附加项仍返回。 |
| ProgramFilesOrphans.cs | 普通 FindJunk 是空操作。FindProgramFilesJunk 单独调用 FindAllJunk。移除全树 GetFiles，限制两层和每根 4096 项。每个目录最多抽查 257 个直接成员，仅 256 个以内的纯子目录容器允许继续递进。只显示未被占用的空叶目录供复核。验证安装祖先、非空数据、空目录与联接根。 |
| Factory/SteamFactory.cs（范围外） | 也是 IJunkCreator。管理器在调用前检查 Steam App 加正整数 ID 及本地目录。工厂内部的缓存目录推导仍由工厂负责。 |
| ApplicationUninstallerEntry.AdditionalJunk | ScoopFactory 的全局目录和 ChocolateyFactory 的进程由 InfoAdderManager 合并传入。仅接纳原归属一致、存在、路径安全且无其他占用的文件项副本，强制人工复核。忽略跨对象附加项、外部命令与非文件对象。内存测试验证原证据未被污染。 |
| Confidence/ConfidenceGenerators.cs | 用完整名称、下划线与空格归一化、独立版本后缀和完整厂商前缀替代近似距离及子串匹配。保留名称中的点号、Helper、产品数字等。短中文允许两字及以上精确匹配。 |
| Confidence/ConfidenceCollection.cs、ConfidenceRecord.cs、ConfidenceRecords.cs、ConfidenceLevel.cs | 保留既有等级和分数阈值。证据去重，空集合和无理由记录不抛错。原始分仍为求和，评级另行检查直接证据、人工复核标志、共享及 Store 风险，正分不能抵消否决条件。 |
| Containers/IJunkResult.cs、JunkResultBase.cs | 保持接口，复制证据集合再合并，避免回写工厂对象。测试覆盖两种顺序、重复证据、跨目标及相同显示文字。 |
| Containers/RegistryKeyJunk.cs、RegistryValueJunk.cs | 区分键、值和显示别名，保留键名原意，拒绝含 NUL 的输入。无法备份的类型显式失败，不弹断言。宿主的多类型回滚需走 Core。 |
| Containers/FileSystemJunk.cs、RunProcessJunk.cs、StartupJunkNode.cs | 核查了旧 Delete、Backup、Open 副作用。扫描没有调用它们。进程结果不会进入最终列表，普通启动项仅供复核。旧容器 API 仍具副作用，宿主应继续使用可回滚的 Core 执行路径。 |

## 限制及 Core 交接

- 本次不验证真实 HKCU/HKLM、Windows Shell、MSI 服务、完整机器负载和用户界面。受限遍历会漏掉超预算、重解析、网络、无盘符设备、短拉丁名、模糊名称、间接 COM 关联和非空孤儿目录。系统 API 单次调用仍可阻塞，数量与深度上限不能提供硬超时。Core 需处理取消、总时限及可观察的部分扫描状态。
- 现有 KlocTools 的 ResolveShortcut 只取 Shell Link 的目标文件路径，未拼接参数。Steam 操作数测试覆盖传入完整命令或协议的判定，实际只解析到 steam.exe 时会跳过，不能据此宣称真实游戏链接全覆盖。
- 长产品名同名数据目录与 HKCU Software 根键可出现在候选中。只有名称时不能排除同名用户数据或跨版本共享，需显式选择。对既有 NSIS 夹具只做同构样本和静态调用检查，未执行安装、卸载或清理。
- Core 合成高置信安装目录、跨目标去重及父子折叠时应保留最严格风险。清理前重新按当前文件身份、联接点、安装快照、关联启动命令与注册表内容核验，避免扫描后替换。COM 叶键应检查自身默认值，不能再追加 InprocServer32。仅凭高原始分不能设置默认勾选。
- 已通知主代理更新 NOTICE 并处理宿主侧事项。本次只改 Junk 子树、定向测试和本报告。
