# OpenUninstall 2.0.1 便携包离线核验

2026-12-26 在 Windows x64、CPython 3.12.10、zlib 1.3.1 上复核。使用[独立验证器](../../tools/verify-portable.py)读取同一检出目录内的项目参照文件、指定包和可选 ZIP。只使用 Python 3 标准库，不执行包内程序，不解压，不调用构建、联网或发布工具。

## 调用

在仓库根目录运行。第三条命令假设调用方已准备好 ZIP。CI 应在解压和运行夹具之前检查退出码。

```powershell
python -B -m unittest discover -s tools/tests -p test_verify_portable.py -v
python -B tools/verify-portable.py --package out/OpenUninstall-candidate
python -B tools/verify-portable.py --package out/OpenUninstall-candidate --zip out/OpenUninstall-win-x64-portable.zip --json out/package-verification.json
if ($LASTEXITCODE -ne 0) { throw 'Portable verification failed' }
```

- 必填参数为 `--package`。可独立使用 `--zip` 和 `--json`。成功返回 0，核验或报告写入失败返回 1，参数错误返回 2。
- 标准输出给出 JSON。指定 `--json` 时还会写入已存在的父目录，可复用空文件或本工具先前生成的报告。拒绝写入包内、覆盖输入 ZIP、链接或其他已有内容。核验失败时也应读取退出码，不能依据旧报告放行。
- 报告包括文件数、字节数、内容摘要、入口和图标哈希、许可文件差异计数、已通过核对的 ZIP 摘要及固定诊断。不记录本机路径、用户名、未知成员名、文件正文或原始异常。遇到结构错误可提前失败，报告只包含已完成的检查。
- `package.content_sha256` 对每个文件的原始字节计算 SHA-256，按区分大小写的 ASCII 相对路径排序。逐行拼接小写十六进制摘要、两个空格、以 `/` 分隔的路径和 LF，再计算整个字节串的 SHA-256。包根目录名、时间戳及 ZIP 压缩参数不进入该摘要。`zip.sha256` 直接覆盖输入 ZIP 的全部字节，含压缩元数据。

## 覆盖范围

1. 对根目录和子项逐项检查链接、重解析点、硬链接、大小及大小写冲突。在 Windows 通过标准库 `ctypes` 枚举文件及目录的数据流，拒绝额外的数据流，枚举出错也会失败。拒绝空文件和空目录。包内容及 ZIP 文件各限 128 MiB，包内至多 1,024 项、8 层。
2. 核对每个入口的 AMD64 EXE、同名托管 DLL、apphost 里的 DLL 名、`.runtimeconfig.json` 的 .NET 8 框架及 `.deps.json` 的活动目标和项目版本。Host 与 CLI 的版本为 2.0.1，三个 Helper 为 6.3。遍历每份依赖图的 runtime、native、resources 和 runtimeTargets，核对独立的 2.0.1 路径清单，保留语言目录和不同架构的运行时路径。检查 DLL 的 PE 头。五个入口分别引用 72、66、3、28、28 个 DLL 路径，合并为 76 个。具体布局见[运行时依赖复核](runtime-dependencies.md)。
3. 通过 PE32+ 节表和资源目录读取 Host 和 CLI 的 RT_VERSION 固定产品及文件版本，均应为 `2.0.1.0`。从主程序唯一的 RT_GROUP_ICON 读取帧描述和资源 ID，按 ID 查找中性语言的 RT_ICON，与 [icon.ico](../../assets/icon.ico) 对应帧逐字节比较。拒绝多余、重复、缺失或越界的帧。核对 ICO、SVG 在 `assets/`、`web/public/` 和包内的内容，以及首页引用的两个 favicon 和实际 JS、CSS 文件。
4. 根目录的 LICENSE、NOTICE、THIRD_PARTY.md、README.md、SECURITY.md 及 BCU-LICENSE.txt 分别与仓库原件比较。后者取自 `third_party/bcu/Licence.txt`。对 [19 份许可材料](../../third_party/notices/)按相对路径和原始字节全量核对。清单外文件一律拒绝，包括额外 DLL、旧前端文件、日志、调试产物和用户配置。换行符变化也会改变结果。
5. ZIP 可以直接存放入口，或统一位于单层 `OpenUninstall/` 下。目录记录可省略，只允许对应实际文件祖先的空目录记录。拒绝混合根、重名及大小写别名、点段、绝对路径、反斜杠、盘符、ADS、设备名、尾点、空段、NUL、链接和特殊条目。仅接受本版本使用的便携 ASCII 路径及存储或 DEFLATE 压缩。检查中央目录与本地头的名称、压缩方式、可用的尺寸及 CRC，限制扩展字段，按预期长度限制解压输出，逐文件比较全部字节，拒绝缺项、多项和隐藏的超长负载。

## 候选快照与复核

直接只读检查 `out/OpenUninstall-candidate` 时发现两处缺陷。19 份 notices 均未随包，另有一份旧的 THIRD_PARTY.md，大小为 1,013 字节，SHA-256 为 `b5706247bd0234fcc5c1dc74d1f47a42c365f5b152de85744308758b4ad6f982`。同期工作区该文件为 8,469 字节，SHA-256 为 `dc3bbfb64036cbbc050c884d2fd3e444f8008d78083805ef7929805057216195`。

在系统临时目录下独占新建 GUID 子目录，核对实际父目录、名称及重解析点，再从已检查的内存快照写入副本。确认与原候选逐文件一致后分两步补齐。下表仅记录这次快照，后续构建应重新验证。

| 输入 | 退出码 | 文件 | 字节 | 内容 SHA-256 |
| --- | ---: | ---: | ---: | --- |
| 原候选及原样副本 | 1 | 102 | 31,409,028 | `aebe12d8418d2d240d3945a08b00a4761465407769d51a6a83e1ba96fdddd4fa` |
| 副本仅补 notices，根文档仍旧 | 1 | 121 | 31,686,345 | `f4c18a3264fe931a9e7f1cd64edd1af2371e06e599b3d647946e365c1df35749` |
| 副本再同步 THIRD_PARTY.md | 0 | 121 | 31,693,801 | `c41376571ec9bd0771b11fb6791d4a74c1aebbed8405fb523aaaa03625915d24` |

原候选主程序 SHA-256 为 `85f7ebe7f923fb278c3112cf7b02b035ba641afa55cc30c95ae1f86d90b5d3bc`。项目 ICO 与包内 favicon.ico 均为 81,511 字节，SHA-256 为 `2168219273be3916246c2c53867bec2f5ab71eb0b23562ebac92b2e5aa74d6bf`。16、24、32、48、64、128、256 像素七帧全部一致，帧长依次为 968、1,727、2,510、4,639、7,235、18,760、45,554 字节。JSON 保留每一帧的完整 SHA-256。

对补齐后的副本制作临时 ZIP，三次都返回 0，逐项匹配 121 个文件。Python 样本按路径排序，固定时间为 2026-12-26 零时，ZipInfo 的 create_system 为 0、external_attr 为 32，DEFLATE 级别为 6。.NET 样本保留临时文件元数据，重复压缩可能得到不同的 ZIP 摘要。

| 临时 ZIP | 字节 | ZIP SHA-256 |
| --- | ---: | --- |
| Python 平铺 | 9,124,281 | `78c6f16f289fbea21ceb7b0a6b9d036d1b3cd7da074cd59e235d36a39ec967d7` |
| Python 单顶层目录 | 9,127,669 | `12186cab40a6f7a1fea9975096d2e843f72672e03c398d8f1355ccf249a2916f` |
| .NET ZipFile.CreateFromDirectory 平铺 | 9,474,352 | `b9f3872357ce9bf5d017bbdf2ea9743cd4aa06233cd6dd13052de6463792c2af` |

## 测试与边界

[15 项本地测试](../../tools/tests/test_verify_portable.py)全部通过。使用内存构造的 PE 和清单，以及临时目录中的普通文件、硬链接、NTFS 命名流和 ZIP。覆盖损坏的版本和图标、缺失的入口和语言资源、篡改依赖、额外文件、许可差异、重复或危险路径、ZIP 本地名称冲突、伪造长度、报告隐私及写入边界。测试无需既有候选、SDK 或真实应用。

验证器针对当前框架依赖型 x64 包和同一次检出的可信项目参照文件。验证时应保持目录静止。更改版本、依赖、语言集、Web 分块或许可目录后需同步复核规则。验证器不认证签名、源码来源、依赖 DLL 的可信发行哈希、程序集运行行为或许可充分性。参见[第三方材料复核](notices.md)。本次未修改原候选或 dist，未运行主项目构建、E2E、卸载、签名、推送或发布。临时副本通过仅表明这份快照补齐上述材料后满足静态检查，正式产物仍须单独验收。
