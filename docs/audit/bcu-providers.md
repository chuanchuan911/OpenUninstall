# BCU 平台发现和卸载复审

基线为 `7561e2e2cd6e4c2056752a844a55580610d91ecc`，检查日期为 2026-12-26。范围是 `third_party/bcu/source/` 下的三个平台辅助器，以及 `UninstallTools/` 中除 `Junk/` 之外的代码。卸载管理器实际位于 `UninstallTools/Uninstaller/`。本记录只覆盖本次分工，宿主 Core、共享 KlocTools 和 Junk 的变更分别验收。

## 可复现问题与处置

| 入口 | 基线问题及风险 | 修复和复核依据 |
|---|---|---|
| Oculus | 凭一个名字遍历所有库，杀客户端，删目录及清单，重启服务。同名安装、核心包和中途失败均无回滚保障。 | 彻底移除操作实现。仅查询本机默认库和当前用户注册库，约束清单、目录和启动文件。旧卸载入口固定返回 50 并提示在官方 Meta Quest / Oculus 客户端手动卸载。发现、命令补全、合并及直接调度均不生成或恢复命令。见 `OculusHasNoRemovalImplementation` 和 `OculusInventoryStaysManualEvenWithAStaleCommandOrPortableMatch`。 |
| Store | 查询时标记保护，卸载直接把传入字符串送给系统。缺失标记默认为可删，PowerShell 导出可绕过辅助器。异常文本中的数字还可能被当成成功码。 | 只从当前用户 Main 包中精确匹配完整包名，重新检查状态、系统签名、框架、资源、捆绑包、Windows 路径及关键包名。缺失或无效保护字段禁止生成命令。导出也经过受检查的辅助器。等待上限 10 分钟，超时尝试取消。拒绝、取消、超时分别返回 5、1223、1460，其他错误不返回成功。见 `StoreIncompleteOrProtectedDataCannotGainCommands` 等。 |
| Steam | 任意尾部整数、负值和旧静默命令可能选错游戏。忽略启动失败，按文件存在性判断容易把访问错误当成完成。可从伪造的 common 路径和 RatingId 拼接高置信度残留。 | 仅生成 `SteamHelper.exe uninstall <正整数>`，拒绝静默开关。机器注册位置、清单名、清单 AppID 和库位置须一致。单次查询排除重复有效清单，启动前再次要求唯一匹配，官方客户端交互，20 分钟单调计时。非零退出报错，只有明确的文件不存在才视为清单移除。仅当本次发现时验证过的库、游戏目录、ID 和当前对象相符且清单已不存在，才考虑该 ID 的 downloading、shadercache 和 temp 子目录，排除重解析点。注册表或缓存单独提供的路径不足以认领残留。见 `SteamOnlySuggestsTheConfirmedGamesCacheAfterManifestDisappears`。 |
| Scoop | 扫描会从当前目录或 PATH 取脚本和 PowerShell，使用宽松执行策略，无限读管道。导出文本能成为选项，管理器还会把全局根目录作为残留。 | 只读默认或显式配置位置的 install.json、manifest.json，current 链接只能指向同一应用内的版本目录。安装作用域由根目录决定，系统 PowerShell 用 `-NoProfile -NonInteractive -File` 调用本地 shim。保留全局参数，拒绝选项、路径和批量目标。管理器只列出，无共享根残留。 |
| Chocolatey | PATH 探测会运行未知程序，错误退出仍可接受 stdout。详细文本分段会漏最后一包，另附可执行的二次卸载残留。 | 只查机器配置根或默认目录，匹配本地程序、lib 子目录、nuspec ID 和同名 nupkg。禁 DTD，跳过畸形记录与批量目标。移除进程残留。Scoop、Chocolatey 都不在扫描时运行包管理器，BCU 直接调度还核对本次发现对象的命令和身份。见双作用域、恶意选项、伪造来源和损坏清单夹具。 |
| 合并与缓存 | 不同商店、不同完整包名、同目录产品被模糊合并，单批重复项又未去重。旧缓存或反射补全可能恢复被禁命令或调用写入备注的 setter。 | 按来源、完整身份和范围合并。新增项即刻参加本批去重。便携扫描不提供覆盖受管目录的第二条路径。匹配缓存只补充图标和大小，不传入命令、身份或残留。损坏缓存读取不直接删除文件。反射和导出排除备注 setter。 |
| 启动项 | 查询 Browser Helper Objects、StartupApproved、旧 MSConfig 以及 Run 失败路径可以创建注册表键。以名字或字符串前缀关联会误认同名项或目录前缀。 | 四处扫描改为只读，显式编辑路径另行保留。层级最深且唯一的安装目录才能匹配启动文件。静态复核读取路径，并用 Editor 与 EditorPro 夹具验证边界。 |
| 进程与批量任务 | 模拟模式先复制 NSIS 文件，启动无进程可被当成成功，旧批量逻辑会接管其他 MSI 会话、目录字符串相似进程，把 1627 当成 NSIS 成功。 | 移除临时副本及解析失败后的 shell 回退，模拟不启动守护进程。查询对 stdout、stderr 和进程退出共享期限，失败丢弃输出。直接 MSI、修改和批量等待上限 30 分钟。批量只跟踪自身任务，平台辅助器按其退出协议处理。显式取消与失败分开，只有 MSI 特有的 1641、3010 按重启成功归类。见 `ProcessExitPolicy`、模拟 NSIS 和三项模拟进程测试。 |

## 证据和重跑

- 修复前先在未改动的平台源码上运行独立工程。19 项全部失败，包含四个非法 Steam ID、NSIS 模拟、重复字段、同批去重、旧命令复活、Store 保护、进程错误输出以及启动项目录边界。首轮修复后 18 项通过，唯一失败为 NSIS 模拟复制。移除复制后 19 项通过。初版非零退出用例直接调用 Chocolatey 的旧私有进程函数。删除其 CLI 扫描后，对共用进程函数施加相同模拟输入，另用不可执行的空 choco.exe 文件验证静态发现。
- 最终独立工程 49 项通过。主测试工程只运行同一个类的 40 项，均通过。独立工程通过宏增加 9 个需要直接引用辅助器的用例。两个数字有重叠。没有运行全套。使用 .NET SDK 8.0.428 和单独的 ProviderAudit 构建配置。
- 模拟进程只使用系统 cmd.exe 的内建 echo、exit、有限循环以及缺失文件。清单、包、缓存和空程序均在独立 GUID 临时目录，测试仅删除其自身夹具。没有真实卸载、服务控制、真实软件删除或注册表写入测试。
- 另对本机构建的三个辅助器作只读查询。StoreAppHelper /query 退出 0，143 条，其中 43 条受保护。SteamHelper l /i 退出 0，6 条。OculusHelper /query 退出 0，0 条。仅记录汇总，不保存个人软件清单。
- 在仓库根目录运行以下两条定向命令。

```powershell
dotnet test src/OpenUninstall.ProviderAudit.Tests/OpenUninstall.ProviderAudit.Tests.csproj -c ProviderAudit -p:NuGetAudit=false -m:2 --filter BcuProviderAuditTests
dotnet test src/OpenUninstall.Tests/OpenUninstall.Tests.csproj -c ProviderAudit -p:NuGetAudit=false -m:2 --filter BcuProviderAuditTests
```

## 边界与交接

- 未验证真实卸载、提权、重启、真实超时后的系统状态、官方客户端确认对话框、真实多库冲突、服务和任务编辑。Steam 的清单消失只是一项完成信号，系统层的实际状态仍需复扫。Store 超时后的取消是尽力而为。没有可用的本机 Oculus 样本。
- 只识别可验证的本地布局。依赖 PATH 才能发现的自定义根、只有导出文本的老式 Scoop、缺少当前版本或包文件的安装、指向根目录外的重解析路径可能不显示。Scoop 和 Chocolatey 的管理器本身设为仅展示。未验证所有历史布局、脚本执行策略、文件签名或检查后文件被替换的竞态。Scoop 的用户根与全局根来自配置，脚本仍需宿主执行策略与权限约束。
- 没有修改 DTO 或已有工程。Scoop 保持 PowerShell 类型，RatingId 为 `Scoop <name>` 或 `Scoop <name> (global)`，全局命令尾部有 `--global`。管理器是 `Scoop`，不提供安装根作为清理目标。宿主若只检查路径中是否有 scoop/apps，需另核对自定义根和全局作用域显示。Chocolatey 的 RatingId 保持 `Choco <id>`。BCU 内部的命令来源核对不替代 Core 自身的计划校验。
- 读取注册表和软件目录与保存宿主自己的缓存是两种操作。启用信息缓存后仍会保存指定的 InfoCache.xml。未将手动编辑、导出、备份 API 移除。旧的 SimpleDelete 字符串生成器仍存在，BCU 直接调度拒绝该类型，Core 自行负责可回滚处理。未全面重写旧 WinForms 管理工具或所有非平台启发式规则。
- 本次只改分工内文件，不修改 NOTICE。下表内所有“修改”行组成父代理应合并进 NOTICE 的完整源文件清单。每个改动文件保留原有归属并带 OpenUninstall 修改标记。

## 逐文件记录

共 102 个 C# 文件，含 11 个辅助器文件、91 个 UninstallTools 文件。设计器文件只审阅事件连接、访问器和副作用调用面。另检查四个工程的依赖、启动入口、Steam 的调试参数。未逐项翻译或视觉检查 93 个 resx、图标、位图和类图，也没有审计 Junk 子树。

| 源文件（相对 third_party/bcu/source/） | 状态 | 审阅内容 |
|---|---|---|
| `OculusHelper/OculusApp.cs` | 复核 | 查询结果字段、核心标记和启动文件 |
| `OculusHelper/OculusManager.cs` | 修改 | 库注册范围、清单解析、目录约束，移除删除、杀进程和服务控制 |
| `OculusHelper/Program.cs` | 修改 | 保留查询，旧卸载入口仅报不支持并返回 50 |
| `SteamHelper/Misc.cs` | 修改 | 协议程序名与参数切分，修复分隔符先后顺序 |
| `SteamHelper/Program.cs` | 修改 | 参数互斥、静默拒绝、清单分组、退出码及标准错误 |
| `SteamHelper/SteamApplicationInfo.cs` | 修改 | 清单名与内部 ID 一致性、重复字段、安装子目录和唯一来源 |
| `SteamHelper/SteamInstallation.cs` | 修改 | 机器注册位置、协议处理器、libraryfolders.vdf 与路径校验 |
| `SteamHelper/SteamUninstaller.cs` | 修改 | 客户端启动、退出码、取消、清单消失及 20 分钟期限 |
| `StoreAppHelper/App.cs` | 复核 | 包全名、显示信息、安装位置与保护标记传输 |
| `StoreAppHelper/AppManager.cs` | 修改 | 当前用户包查询、保护复核、清单、部署结果与超时取消 |
| `StoreAppHelper/Program.cs` | 修改 | 查询协议、拒绝、取消、超时和异常返回码 |
| `UninstallTools/ApplicationEntrySerializer.cs` | 修改 | JSON 与 XML 导出，排除有副作用的忽略属性 |
| `UninstallTools/ApplicationUninstallerEntry.cs` | 复核 | 命令与派生路径、缓存标识、证书、注册表访问、备注 setter |
| `UninstallTools/Controls/FilterEditor.Designer.cs` | 复核 | 筛选控件事件连接 |
| `UninstallTools/Controls/FilterEditor.cs` | 复核 | 筛选目标、条件同步与搜索事件 |
| `UninstallTools/Controls/UninstallListEditor.Designer.cs` | 复核 | 列表修改与文件导入事件连接 |
| `UninstallTools/Controls/UninstallListEditor.cs` | 复核 | 条件添加删除、导入及选中项同步 |
| `UninstallTools/Controls/UninstallerIconGetter.cs` | 复核 | 图标选择、缓存与释放 |
| `UninstallTools/CustomNotesManager.cs` | 复核 | 静态读取和显式 SetNote 保存链路，阻断其他反射入口 |
| `UninstallTools/Dialogs/StartupManagerWindow.Designer.cs` | 复核 | 启动项刷新、菜单、确认与导出事件连接 |
| `UninstallTools/Dialogs/StartupManagerWindow.cs` | 复核 | 区分刷新和显式删除、启动、编辑、备份事件，未操作真实窗口 |
| `UninstallTools/Factory/ApplicationEntryTools.cs` | 修改 | 按来源及身份匹配，隔离不同注册表范围与目录前缀 |
| `UninstallTools/Factory/ApplicationUninstallerFactory.cs` | 修改 | 并行汇总、同批去重、便携项覆盖和缓存复制范围 |
| `UninstallTools/Factory/ApplicationUninstallerFactoryCache.cs` | 修改 | 损坏缓存读取不删原文件，核对锁及临时文件替换 |
| `UninstallTools/Factory/ChocolateyFactory.cs` | 修改 | 本地安装证据、包名限制、管理器保护、去掉二次进程 |
| `UninstallTools/Factory/ConcurrentApplicationFactory.cs` | 修改 | 工作线程错误和超时传递 |
| `UninstallTools/Factory/DirectoryFactory.cs` | 修改 | 目录排除边界与重解析点 |
| `UninstallTools/Factory/FactoryThreadedHelpers.cs` | 复核 | 并行补全、WMI 分桶、有效性复算和进度 |
| `UninstallTools/Factory/FactoryTools.cs` | 修改 | 进程期限、协议字段、受管命令来源、本地路径和只读条目有效性 |
| `UninstallTools/Factory/IUninstallerFactory.cs` | 复核 | 扫描入口、启用条件接口及返回集合 |
| `UninstallTools/Factory/InfoAdders/AppExecutablesSearcher.cs` | 修改 | 可执行文件枚举、排序和链接过滤 |
| `UninstallTools/Factory/InfoAdders/BasicIconGetter.cs` | 复核 | 显示图标解析与文件读取 |
| `UninstallTools/Factory/InfoAdders/CertificateGetter.cs` | 复核 | 证书提取来源和失败回退 |
| `UninstallTools/Factory/InfoAdders/ExecutableAttributeExtractor.cs` | 复核 | 文件版本资源、名称与备注填充 |
| `UninstallTools/Factory/InfoAdders/FastSizeGenerator.cs` | 修改 | Everything 管道期限、目录遍历预算 |
| `UninstallTools/Factory/InfoAdders/FileIconGetter.cs` | 复核 | 文件图标回退到卸载器的条件 |
| `UninstallTools/Factory/InfoAdders/GenerateSteamHelperStrings.cs` | 修改 | 从严格 App ID 生成唯一交互命令并清空旧静默值 |
| `UninstallTools/Factory/InfoAdders/IMissingInfoAdder.cs` | 复核 | 补全器的前置与产出字段契约 |
| `UninstallTools/Factory/InfoAdders/InfoAdderManager.cs` | 修改 | 缓存字段反射、受保护命令阻断及跨来源合并 |
| `UninstallTools/Factory/InfoAdders/InfoAdderPriority.cs` | 复核 | RunFirst 至 RunDeadLast 顺序 |
| `UninstallTools/Factory/InfoAdders/InnoSetupQuietUninstallStringGenerator.cs` | 复核 | Inno 静默生成与不重启参数 |
| `UninstallTools/Factory/InfoAdders/InstallDateAdder.cs` | 复核 | 文件与目录时间回退 |
| `UninstallTools/Factory/InfoAdders/InstallLocationGenerator.cs` | 复核 | NSIS 和 Inno 位置推断 |
| `UninstallTools/Factory/InfoAdders/Is64BitGetter.cs` | 复核 | 首个可执行文件的架构读取 |
| `UninstallTools/Factory/InfoAdders/KnownNameIconGetter.cs` | 复核 | 已知图标名称与搜索目录 |
| `UninstallTools/Factory/InfoAdders/MsiInfoAdder.cs` | 复核 | MSI 产品状态、属性与组件路径补全，快速模式条件 |
| `UninstallTools/Factory/InfoAdders/MsiUninstallStringGenerator.cs` | 复核 | 非空产品 GUID 的标准及静默命令调用 |
| `UninstallTools/Factory/InfoAdders/NsisQuietUninstallStringGenerator.cs` | 复核 | 自动化程序存在性、配置与启动参数 |
| `UninstallTools/Factory/InfoAdders/PredefinedAppQuietUninstallStringGenerator.cs` | 复核 | Edge 特例匹配和静默参数替换 |
| `UninstallTools/Factory/InfoAdders/QuietUninstallStringCopier.cs` | 复核 | 仅静默命令复制路径，在受管入口前阻断 |
| `UninstallTools/Factory/InfoAdders/SimpleDeleteUninstallStringGenerator.cs` | 复核 | 旧直接删除字符串生成路径，BCU 执行端拒绝 |
| `UninstallTools/Factory/InfoAdders/UninstallerSearcher.cs` | 复核 | 可执行文件和批处理名称推断，受管只读条目不进入该路径 |
| `UninstallTools/Factory/InfoAdders/UninstallerTypeAdder.cs` | 复核 | MSI、PowerShell、Inno、NSIS 检测及 SimpleDelete 回退 |
| `UninstallTools/Factory/InfoAdders/VersionCleaner.cs` | 复核 | 版本规范化调用 |
| `UninstallTools/Factory/InfoAdders/WebBrowserMarker.cs` | 复核 | 已安装浏览器路径匹配 |
| `UninstallTools/Factory/Json/DynamicStringArrayConverter.cs` | 复核 | Scoop 变长和嵌套 bin 字段读取 |
| `UninstallTools/Factory/Json/PowerShellDateTimeOffsetConverter.cs` | 复核 | PowerShell 时间格式解析，移除 export 路径后不再用于 Scoop |
| `UninstallTools/Factory/OculusFactory.cs` | 修改 | 库条目验证、仅展示和官方客户端手动处理说明 |
| `UninstallTools/Factory/PredefinedFactory.cs` | 复核 | 空模板入口与配置 |
| `UninstallTools/Factory/RegistryFactory.cs` | 修改 | 注册表视图、GUID、Steam 类型识别及卸载键精确匹配 |
| `UninstallTools/Factory/ScoopFactory.cs` | 修改 | 用户和全局根、current 指向、版本及包名校验，移除共享目录候选 |
| `UninstallTools/Factory/ScriptFactory.cs` | 修改 | 动态属性赋值排除备注写入，宿主默认关闭 |
| `UninstallTools/Factory/SteamFactory.cs` | 修改 | 从 ID 重建命令、在内存中绑定库证据及反射残留入口 |
| `UninstallTools/Factory/StoreAppFactory.cs` | 修改 | 全名语法、保护缺失、图标和导出 |
| `UninstallTools/Factory/WindowsFeatureFactory.cs` | 修改 | WMI 40 秒超时后不让后台查询阻止宿主退出 |
| `UninstallTools/Factory/WindowsUpdateFactory.cs` | 修改 | 默认受保护，只有可卸载的规范更新 GUID 才生成命令 |
| `UninstallTools/KnownFolders.cs` | 复核 | 已知文件夹的只读系统调用和内存回收 |
| `UninstallTools/ListGenerationProgress.cs` | 复核 | 进度字段、内层报告与回调 |
| `UninstallTools/Lists/ComparisonMethod.cs` | 复核 | 比较方式枚举 |
| `UninstallTools/Lists/ComparisonTargetAttribute.cs` | 复核 | 可反射比较的属性范围 |
| `UninstallTools/Lists/ComparisonTargetInfo.cs` | 复核 | 比较属性读取器及枚举值 |
| `UninstallTools/Lists/Filter.cs` | 复核 | 包含排除条件、空输入和条件合取 |
| `UninstallTools/Lists/FilterCondition.cs` | 复核 | 目标比较、反向匹配及正则分支，未将其作为授权依据 |
| `UninstallTools/Lists/ITestEntry.cs` | 复核 | 筛选接口与启用状态 |
| `UninstallTools/Lists/UninstallList.cs` | 复核 | XML DTD 限制、载入、保存及排除优先级 |
| `UninstallTools/Properties/Localisation.Designer.cs` | 复核 | 生成的本地化访问器和事件副作用检索 |
| `UninstallTools/Properties/Resources.Designer.cs` | 复核 | 生成的资源访问器和事件副作用检索 |
| `UninstallTools/Startup/Browser/BrowserEntryFactory.cs` | 修改 | 只读枚举浏览器辅助对象，缺键跳过 |
| `UninstallTools/Startup/Browser/BrowserHelperEntry.cs` | 复核 | 区分读取、显式移动、删除及导出 |
| `UninstallTools/Startup/Normal/IStartupDisable.cs` | 复核 | 枚举与启用、禁用操作契约 |
| `UninstallTools/Startup/Normal/NewStartupDisable.cs` | 修改 | StartupApproved 只读打开和状态字节判断 |
| `UninstallTools/Startup/Normal/OldStartupDisable.cs` | 修改 | MSConfig 禁用项枚举改为只读 |
| `UninstallTools/Startup/Normal/StartupEntry.cs` | 复核 | 属性初始化、启用禁用和删除委派 |
| `UninstallTools/Startup/Normal/StartupEntryFactory.cs` | 修改 | Run 与启动文件夹查询，删除异常分支建键 |
| `UninstallTools/Startup/Normal/StartupEntryManager.cs` | 复核 | 显式删除、转换、迁移和备份，未调用写操作 |
| `UninstallTools/Startup/Normal/StartupPointData.cs` | 复核 | 启动位置、用户范围与注册表视图描述 |
| `UninstallTools/Startup/Service/ServiceEntry.cs` | 复核 | 服务状态、启用、删除和备份入口 |
| `UninstallTools/Startup/Service/ServiceEntryFactory.cs` | 复核 | WMI 服务枚举与显式状态修改分离 |
| `UninstallTools/Startup/StartupEntryBase.cs` | 复核 | 命令解析、文件描述及抽象编辑接口 |
| `UninstallTools/Startup/StartupManager.cs` | 修改 | 启动项只匹配唯一最深安装目录，清空旧关联 |
| `UninstallTools/Startup/Task/TaskEntry.cs` | 复核 | 任务属性、删除和 XML 备份入口 |
| `UninstallTools/Startup/Task/TaskEntryFactory.cs` | 复核 | 根任务集合及动作命令解析 |
| `UninstallTools/ThreadedWorkSpreader.cs` | 修改 | 进度并发及工作线程异常、取消回传 |
| `UninstallTools/UninstallToolsGlobalConfig.cs` | 修改 | 开关、宿主缓存位置、已知目录及 Program Files 边界 |
| `UninstallTools/Uninstaller/BulkUninstallConfiguration.cs` | 复核 | 模拟、保护、超时检测及重试选项 |
| `UninstallTools/Uninstaller/BulkUninstallEntry.cs` | 修改 | 进程所属范围、失败和取消、等待上限、返回码分类 |
| `UninstallTools/Uninstaller/BulkUninstallTask.cs` | 修改 | 队列取消、类型互斥、模拟模式禁用守护程序 |
| `UninstallTools/Uninstaller/MsiUninstallModes.cs` | 复核 | 修改、普通、静默模式 |
| `UninstallTools/Uninstaller/NoWayToUninstallException.cs` | 复核 | 无有效卸载渠道时的失败类型 |
| `UninstallTools/Uninstaller/UninstallManager.cs` | 修改 | 卸载、MSI 和修改入口保护，模拟无临时文件，启动失败与等待上限 |
| `UninstallTools/Uninstaller/UninstallStatus.cs` | 复核 | 完成、失败、跳过、保护、无效等状态契约 |
| `UninstallTools/UninstallerType.cs` | 复核 | 来源类型和枚举兼容性 |
