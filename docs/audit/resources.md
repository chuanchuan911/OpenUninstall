# 编译资源与归档二进制复核

对照 Release x64 的 MSBuild 输入，逐项读取 3 组中性资源和 22 种翻译，共 69 个 RESX 文件。使用 Python 标准库解析 XML，不反序列化资源对象。4,838 个非空字符串的 184 个编号占位符与中性资源一致。缺译的 84 个键使用语言回退。此检查能发现格式和引用错误，不能判断翻译质量。

对基线运行 `python -B tools/check-resources.py --root out/audit-7561e2e/baseline` 退出 1。希腊语 `ToFuzzyTimeSinceString_Hours_Since` 的 `{0)` 会触发格式化异常，繁体中文 `Progress_MSI_sub` 遗漏 `{0}`。恢复占位符后，当前树运行 `python -B tools/check-resources.py --report` 退出 0。打包门禁也调用同一检查。RESX 的修改说明及 Apache-2.0 标记保留在文件头和 NOTICE 中。

另外验证 3 个图标的目录、边界、PNG 或 DIB 帧头，以及 SVG 标签和引用。包中 PE 图标由独立验包脚本逐字节对照。四个未参与构建的旧二进制只核对路径、大小、SHA-256 与排除状态，未加载或执行。其内容与可信性不在本次产品安全结论内。可复查[逐文件大小、散列与计数](evidence/resources.json)。

| 仓库路径 | 核查对象 | 结果 |
| --- | --- | --- |
| `third_party/bcu/source/KlocTools/Properties/Localisation.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.ar.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.cs.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.de.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.el.resx` | 文本 58，占位符 6 | 键集完整，修正括号 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.es.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.fr.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.hu.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.it.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.ja.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.ko.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.nl.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.pl.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.pt.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.pt-BR.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.ru.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.sl.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.sv.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.tr.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.uk.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.vi.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.zh-Hans.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Properties/Localisation.zh-Hant.resx` | 文本 58，占位符 6 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.ar.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.cs.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.de.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.el.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.es.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.fr.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.hu.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.it.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.ja.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.ko.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.nl.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.pl.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.pt.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.pt-BR.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.ru.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.sl.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.sv.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.tr.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.uk.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.vi.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.zh-Hans.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/KlocTools/Resources/CommonStrings.zh-Hant.resx` | 文本 1，占位符 0 | 键集完整 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.resx` | 文本 155，占位符 2 | 键集完整 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.ar.resx` | 文本 144，占位符 2 | 11 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.cs.resx` | 文本 144，占位符 2 | 11 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.de.resx` | 文本 153，占位符 2 | 2 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.el.resx` | 文本 154，占位符 2 | 1 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.es.resx` | 文本 153，占位符 2 | 2 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.fr.resx` | 文本 154，占位符 2 | 1 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.hu.resx` | 文本 154，占位符 2 | 1 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.it.resx` | 文本 153，占位符 2 | 2 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.ja.resx` | 文本 153，占位符 2 | 2 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.ko.resx` | 文本 154，占位符 2 | 1 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.nl.resx` | 文本 153，占位符 2 | 2 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.pl.resx` | 文本 152，占位符 2 | 3 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.pt.resx` | 文本 129，占位符 2 | 26 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.pt-BR.resx` | 文本 153，占位符 2 | 2 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.ru.resx` | 文本 152，占位符 2 | 3 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.sl.resx` | 文本 150，占位符 2 | 5 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.sv.resx` | 文本 153，占位符 2 | 2 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.tr.resx` | 文本 153，占位符 2 | 2 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.uk.resx` | 文本 152，占位符 2 | 3 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.vi.resx` | 文本 154，占位符 2 | 1 项回退到中性资源 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.zh-Hans.resx` | 文本 155，占位符 2 | 键集完整 |
| `third_party/bcu/source/UninstallTools/Properties/Localisation.zh-Hant.resx` | 文本 154，占位符 2 | 1 项回退到中性资源，恢复计数 |
| `assets/icon.ico` | 16/24/32/48/64/128/256 px | PNG，索引、帧尺寸与字节范围一致 |
| `third_party/bcu/source/SteamHelper/steam.ico` | 50 px | DIB，索引、帧尺寸与字节范围一致 |
| `third_party/bcu/source/StoreAppHelper/icon.ico` | 50 px | DIB，索引、帧尺寸与字节范围一致 |
| `assets/icon.svg` | 256 × 256 视图 | 5 个本地渐变，无外部引用或脚本 |
| `third_party/bcu/source/NBug_custom/NBug.Configurator/NBug.Configurator.exe` | 归档二进制，156672 字节 | 未编译、未随包、未运行 |
| `third_party/bcu/source/NBug_custom/NBug.Configurator/NBug.Examples.WinForms.exe` | 归档二进制，46080 字节 | 未编译、未随包、未运行 |
| `third_party/bcu/source/NBug_custom/NBug.Configurator/NBug.dll` | 归档二进制，185856 字节 | 未编译、未随包、未运行 |
| `third_party/bcu/source/es.exe` | 归档二进制，154736 字节 | 未编译、未随包、未运行 |
