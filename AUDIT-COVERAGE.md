# OpenUninstall 2.0.1 审查覆盖清单

基线为 `7561e2e2cd6e4c2056752a844a55580610d91ecc`。当前对象是本地整改后的工作树和由它生成的 Windows x64 便携包。旧版结果只用于复现和对照。

- [逐文件 CSV](docs/audit/file-inventory.csv)包含路径、基线状态、模块、参与方式、MSBuild 项、发现条件、风险、核对方法、专题定位和工作树 SHA-256。
- [清单汇总 JSON](docs/audit/evidence/file-inventory.json)包含工程图、BCU 类型与开关、Web 导入边、资源和缺项。定位规则与复算方法见[清单说明](docs/audit/inventory-method.md)。
- [缺陷](AUDIT-FINDINGS.md)、[保护矩阵](SAFETY-MATRIX.md)、[测试](TEST-REPORT.md)、[性能](PERFORMANCE-REPORT.md)和[最终结论](FINAL-WALKTHROUGH.md)分别回答发现了什么、如何拦截、实际跑了什么、运行代价以及还有哪些边界。

## 一、分母和核对方法

| 范围 | 数量 | 复核方法 |
| --- | ---: | --- |
| Git 基线 | 1,848 | 固定提交的树清单与当前 Git 可见文件取并集 |
| 最终工作树 | 1,967 | 1,965 份文件记录字节散列。CSV 和汇总 JSON 两份生成物不互相散列，以只读复算校验 |
| Release x64 | 11 工程 | 5 个应用入口、3 个库及 3 个测试工程。逐工程查询 MSBuild，再对照实际构建和 ZIP |
| C# 编译输入 | 247 份去重路径 | 自有产品 26、BCU 产品 197、仅测试 24。223 份产品源码都有逐文件表行 |
| 生产 Web 源码 | 17 份 | 16 份入口依赖、1 份纯类型。HTML、公共图标、锁文件和测试另列。没有未连入入口的 `web/src` 文件 |
| BCU 目录 | 1,792 份 | 567 份 C# 中有 370 份未编入。1,498 份各类存量文件不属于活动输入，另有 16 份仅为 MSBuild None。四个旧二进制只核对归档和排除 |
| 发布内容 | 121 份 | 逐项对照文件集合、ZIP 字节、运行清单、资源、许可和 PE 图标。解压副本实测 |
| 需要逐文件表的输入 | 428 份 | 自有源码、活动 BCU、测试、None 项、Web、工程、资源、许可、构建、验收、CI 和清单脚本均有表行。范围按 `review_input_records`，不把审计文档当作产品输入 |

工程内 Compile 数按项目列出。Host 6、CLI 3、Core 17，KlocTools 64、UninstallTools 127、SteamHelper 10、OculusHelper 8、StoreAppHelper 8。核心、宿主、来源测试工程分别引用 20、6、2 份源码。BCU 共享文件、宿主的三个策略文件和一份平台测试源码会在不同工程重复编译。

按路径留痕、逐项代码审阅、自动化分支测试和真实执行是不同证据。**没有把全部上游存档、每一行代码和每个外部平台都申报为已运行。** 本轮只在隔离对象上执行会改变数据的测试。未跟踪且被忽略的构建目录、依赖缓存、个人配置和本地日志不在 Git 分母内。

## 二、入口与写入路径

```mermaid
flowchart TD
    UI["React 选择、预检、确认"] --> Bridge["WebView2 消息与 WPF 权限检查"]
    Bridge --> Engine["BcuEngineService"]
    CLI["oucli 参数校验与预演"] --> Engine
    Engine --> Inventory["BCU 工厂、辅助器和来源诊断"]
    Inventory --> Plan["应用身份、登记与可执行文件观察"]
    Plan --> Confirm["确认令牌与进程内、跨进程写锁"]
    Confirm --> Refresh["重读来源、检查权限和备份"]
    Refresh --> Vendor["厂商程序或受限辅助器"]
    Vendor --> Wait["Job 与进程树等待、卸载后复核"]
    Wait --> Scan["残留扫描及候选归属"]
    Inventory --> Scan
    Scan --> Validate["选择校验、刷新所有者、核对内容"]
    Validate --> Gate["SafetyGate 与操作前记录"]
    Refresh -->|确认的整目录回收| Gate
    Gate --> Transfer["同卷改名或跨卷验证"]
    Gate --> Registry["注册表快照与单项事务"]
    Transfer --> History["逐项保存状态与批次清单"]
    Registry --> History
    History --> Restore["恢复中心预演、冲突检查、按项恢复"]
```

- **卸载**。标准和静默模式由后端生成同一结构的计划。确认后重新核对目标身份、命令和操作范围。等待、取消、未完成和需要重启分别进入结果。后验不明确的目标不能提供自动清理依据。
- **清理**。发现结果与真实写入分开。选定 ID → 获取写锁 → 刷新清单和来源状态 → 归属、父子项和内容检查 → 操作前落盘 → 实际迁移或注册表事务 → 逐项保存结果。不会把 BCU 的旧 Delete 方法作为本工具清理入口。
- **恢复**。记录路径及类型 → 核对来源目录和清单 → 预演 → 核验当前冲突与备份 → 写恢复中状态 → 非覆盖迁移或受保护的注册表补写 → 记入完成。旧清单缺少摘要时能提供的保证较少。

## 三、发现器和实际运行范围

| 路径 | 运行条件及限制 | 详细记录 |
| --- | --- | --- |
| 程序发现 | 11 个工厂。Registry、Steam、Store、Oculus、Chocolatey、Scoop 启用。Directory 按需，默认关闭。Predefined、Script、WindowsFeature、WindowsUpdate 关闭。另有 MSI 枚举 | [来源](docs/audit/bcu-providers.md)、[列表不完整](docs/audit/inventory-diagnostics.md) |
| 信息补全和启动 | 21 个补全器按字段、优先级和模式调度。快速列表跳过 3 个图标预加载器。普通启动、计划任务、浏览器、服务 4 个工厂参与发现，残留只接受符合条件的普通启动项 | [启动项](docs/audit/startup-identity.md)、[主链](docs/audit/core-integration.md) |
| 残留发现 | Drive 6、Misc 2、Registry 13，共 21 个具体 Finder。另有仅对确认游戏启用的 SteamFactory 和单独入口 ProgramFilesOrphans。受保护路径会跳过部分扫描器 | [逐扫描器表](docs/audit/bcu-scanners.md)、[精确类型及条件](docs/audit/inventory-method.md) |
| 共享库 | 复查 KlocTools、路径归属、PE 解析、XML 缓存、HelperTools 和旧组件去留。旧 GUI 及 ObjectListView 不在最终产品构建内 | [共享库](docs/audit/libraries.md)、[运行时](docs/audit/runtime-dependencies.md) |

## 四、八阶段证据索引

| 阶段 | 完成内容 | 定位 |
| --- | --- | --- |
| 1 基线 | 原 38 项核心测试、5 项前端测试复现。清单与逐文件表分开验证 | [原测试](docs/audit/original-tests.md)、[清单工具](tools/audit-inventory.py) |
| 2 数据 | 路径、注册表、同卷与跨卷、清单、冲突及重试 | [文件](docs/audit/safety-gate.md)、[注册表](docs/audit/registry.md)、[转移](docs/audit/transfer.md)、[恢复](docs/audit/recovery-recheck.md) |
| 3 引擎和 BCU | 逐项盘点工厂、辅助器、命令及卸载前后复核 | [引擎反例](docs/audit/engine-recheck.md)、[平台](docs/audit/bcu-providers.md) |
| 4 准确性 | 22 组标注样本、启动项、父子冲突和实际 NSIS 残留 | [扫描器](docs/audit/bcu-scanners.md)、[验收记录](docs/audit/evidence/acceptance.json) |
| 5 并发与权限 | 写锁、窗口生命周期、进程树、恢复确认、审计和 CLI 退出码 | [CLI](docs/audit/cli-process.md)、[宿主](docs/audit/host.md) |
| 6 前端 | 选择、预检、键盘、批量、清理、恢复、设置、四主题和缩放 | [交互](docs/audit/web.md)、[大列表](docs/audit/web-performance.md)、[原生截图摘要](docs/audit/evidence/renders.json) |
| 7 工程 | 依赖、资源、声明、文档、性能与发布脚本 | [资源](docs/audit/resources.md)、[归属](docs/audit/notices.md)、[文档](docs/audit/documentation.md)、[流程](docs/audit/ci.md) |
| 8 交付 | 最终包构建、解压核对、真实卸载、独立进程中断和验收 | [验包器](docs/audit/package-verification.md)、[本地最终包](docs/audit/evidence/package.json)、[本机结果](TEST-REPORT.md)、[主分支运行记录](https://github.com/chuanchuan911/OpenUninstall/actions/workflows/ci.yml?query=branch%3Amain) |

## 五、如何查一个文件

在 CSV 首列查仓库相对路径，查看「参与方式」和「专题定位」，后者给出报告与行号。未纳入的上游文件按编译图差集分类。`python -B tools/audit-inventory.py --check` 会重新计算并拒绝缺少审阅表行或过期的输出。已分别用 36 份缺行和旧散列的状态验证退出失败，失败时不改写清单。要更新本机记录，请先完成代码和报告核对，再按[方法说明](docs/audit/inventory-method.md)重建并检查。
