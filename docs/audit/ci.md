# Windows CI 与标签发布复审

2026-12-26，基线 `7561e2e`。核对了两条工作流、工作区中的三个测试工程、前端脚本、打包脚本及 NSIS 夹具。此次只在本机做静态验证，未发起 Actions 运行、发布或真实安装卸载。

## 基线缺口

- CI 和 Release 各维护一份命令，使用 Node 22 和浮动的 pnpm 11。两边的构建脚本都已调用 `pnpm build`，随后也有 `pnpm test`。仅执行 `OpenUninstall.Tests` 无法覆盖新建的 Host.Tests、ProviderAudit.Tests。
- 两边均未安装或核对 NSIS，未从 ZIP 还原后运行夹具。原流程直接压缩整个输出目录，只有发布时计算 ZIP 摘要，未检查包内文件集合及还原结果。旧本地输出目录中可见 `OculusHelper.log` 文件名，未读取日志内容，也无法据此判断历史发行包是否包含日志。
- 发布工作流给整个作业授予写权限，检出时保留凭据，且把 `github.ref_name` 直接插入两段 PowerShell 源码。带有引号或子表达式的标签可能改变脚本语义。

## 合并后的强制检查

[CI](../../.github/workflows/ci.yml) 保留 main、master 的 push 和 pull_request。[Release](../../.github/workflows/release.yml) 仍由 `v*` 标签 push 触发。两者在 `windows-latest` 上以 `contents: read` 检出，关闭凭据留存，调用[同一个组合操作](../../.github/actions/verify-windows/action.yml)。

1. 选择 Node 24、pnpm 11.22.0 和 .NET 8。在运行器检出目录缺少 `global.json` 时临时指定 8.0 SDK 的最新可用功能带，核对实际版本。检查两个 Program Files 目录下的 NSIS，缺失时用 Chocolatey 安装，再定位并验证 `makensis.exe /VERSION` 为 3.x，把绝对路径传给夹具。缺工具、安装失败或版本不符均中断。
2. `OU_NO_SIGN=1` 下执行默认 `node tools/build.mjs`，由它在 web 目录依次执行冻结锁文件安装和 `pnpm build`。随后执行 `pnpm test`，再串行运行 OpenUninstall.Tests、OpenUninstall.Host.Tests、OpenUninstall.ProviderAudit.Tests。每个项目独立执行 `dotnet test -c Release -p:Platform=x64 -m:1`，不加筛选，要求发现测试。每次调用立即检查退出状态，失败不会被后续命令覆盖。
3. [验包脚本](../../.github/scripts/Test-PortablePackage.ps1) 检查 `dist/OpenUninstall` 中宿主、CLI、三个辅助器及其运行配置、核心依赖、WebView2 x64 加载器、网页资源和许可文件。只接受规定位置与类型的文件，拒绝空文件、重解析点、日志、调试符号、注册表备份及无关 JSON。在运行器临时目录创建 ZIP，解压到独立目录，比较两棵树的文件数、区分大小写的相对路径和逐文件 SHA-256。
4. 把解压目录的绝对路径传给 `OU_E2E_PACKAGE`，执行完整的 `node tools/test-e2e.mjs`。夹具使用随机运行标识、独立的 HKCU 项和临时数据路径，包含两轮真实 NSIS 安装卸载及全部五类场景。工作流只转发场景编号，失败报告退出码，不回显可能含清单、备份路径的 CLI 诊断。E2E 后复核原 ZIP 摘要，上传且只上传该 ZIP，缺失即失败，保留 14 天。不重新压缩运行后的目录，不归档日志、测试结果或整个 out 目录。
5. 仅标签工作流的 `release` 作业拥有 `contents: write`。它依赖前述作业成功，在新运行器下载本次工件，不检出代码、不执行包内程序。下载的 ZIP 须匹配验包作业单独输出的 SHA-256。标签从环境变量 `GITHUB_REF_NAME` 读取，仅允许小写 v 后接 ASCII 字母或数字，余下可含字母、数字、点、下划线、加号、短横线。通过后仅重命名 ZIP，生成 `SHA256SUMS.txt`，继续用 `gh release create --verify-tag --generate-notes` 发布原格式的两个附件。

## 本机离线复核

仓库根目录运行以下命令即可复查，不需要网络、令牌、NSIS 或已有构建输出。检查器依赖 Python 3.10 以上、PyYAML、pwsh 和 Node。本机使用 Python 3.12.10、PyYAML 6.0.3、PowerShell 7.6.11、Node 24.11.1。

```powershell
python -B .github/scripts/check-ci.py
git diff --check -- .github docs/audit/ci.md
```

[检查器](../../.github/scripts/check-ci.py) 通过，输出 `OK: 3 YAML files, 3 test projects, 7 PowerShell bodies, 2 JS syntax checks`。核对了触发器、权限、公共步骤、测试入口、失败处理、验包顺序及摘要传递。PowerShell 只解析语法树，Node 只对两个脚本执行 `--check`。差异检查通过，Git 提示工作流文件将按本地设置转成 CRLF。

另在内存逐项改坏输入，漏掉宿主测试、容忍错误、重复 YAML 键、把标签直接插入脚本、移除摘要比较、让 E2E 指向原目录、通配上传、破坏 PowerShell 括号这八种情况均被拒绝。直接用 PowerShell 测试标签正则，`v2.0.0`、`v2.0.1` 和带预发布及构建后缀的示例通过，含引号和子表达式、正反斜线、分号、星号或换行的六个示例被拒绝。

## 首轮静态复核的边界

未执行构建、测试、压缩解压、NSIS、工件上传下载或 `gh`，未修改共享构建目录。静态检查无法验证 GitHub 对工作流表达式的求值、运行器镜像和包源可用性、桌面运行时、HKCU 与进程行为、工件服务和令牌权限。未安装或运行 actionlint。首轮实际云端执行仍须确认这些条件。分支保护是否要求 CI 通过取决于仓库设置，本次未读取或更改。

## 集成复验

后续把资源校验、15 项验包器反例和三次真实工作进程退出后的恢复检查接入共享步骤。检查器先核对 3 份 YAML、3 个测试项目、8 段 PowerShell 和 2 份 JavaScript。补充渲染及启动测量脚本后合计核对 10 段 PowerShell。另在本地用 actionlint v1.7.9 检查两份工作流，退出 0，无诊断。Windows 本机已运行构建、前端及 .NET 测试，对 ZIP 解压副本跑完 NSIS 和中断恢复。详见[本地验收数据](../../TEST-REPORT.md)。

## 同步主分支后的托管检查

[首次运行](https://github.com/chuanchuan911/OpenUninstall/actions/runs/51978413966)的构建成功，核心测试 559/560。Windows Server 2025 上的 C → D 目录搬迁在首次移动时返回拒绝，原断言没有提供具体原因。后续为往返测试增加了阶段、错误码和代码位置诊断，并在返回方向同样校验暂存回调、发布路径和源消失。新增两例检查父目录索引属性不同时的内容、属性和时间精度。本机 C → G 和 G → C 两组专项测试各 59/59。托管环境的完整结果按[主分支提交](https://github.com/chuanchuan911/OpenUninstall/actions/workflows/ci.yml?query=branch%3Amain)单独核对。

首次运行还提示部分外部 Action 依赖弃用的 Node 20。核对六个外部 Action 的入口后改用 Node 24 版本，固定到具体提交，检查脚本拒绝浮动引用。主分支运行不触发标签发布。

[第二轮](https://github.com/chuanchuan911/OpenUninstall/actions/runs/51979572228)中，同一个目录用例及两项新增用例都在核对暂存副本的访问控制列表时停止。`TransferByCopy` 第 75 行调用 `Verify`，随后在 `TransferMetadata.Read` 第 78 行拒绝显式访问规则或受保护的 DACL。三次均已完成暂存，原件仍在，目标均未发布。原夹具直接沿用工作区父目录的权限，无法保证新建对象只带继承规则。测试现只对每次新建的随机父目录设置当前用户可继承的权限，保留跨盘路径以及产品原有的拒绝条件。详见[跨卷复核](transfer.md)。
