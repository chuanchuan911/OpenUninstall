# Web 前端功能审查

2026-12-26，Windows，基线 `7561e2e`。核对了 `web/` 下原有 25 个跟踪文件及本次新增的对话框、组件测试。下文文件名均相对 `web/`。仅在内存中模拟宿主消息，未连接桌面程序、控制浏览器或对真实应用、注册表、回收站执行操作。

## 修改前的复现记录

Node 24.11.1、pnpm 11.22.0。原版 `pnpm test` 的 5 个纯函数测试通过，`pnpm build` 通过。保留生产源码不变，先加入 jsdom、Testing Library 和首批 8 个交互用例。首次试跑发现虚拟列表需要读取 `clientWidth/clientHeight`，补齐模拟视口后重新跑基线，13 项中原有 5 项通过，新增 8 项失败。表中记录当时实际执行到的失败断言，后续扩展测试不计入基线。

| 复现动作 | 旧版观察 | 根因与修复文件 |
| --- | --- | --- |
| 默认焦点 Alpha，勾选 Beta | 详情标题仍是 Alpha | `src/App.tsx`、`src/components/DetailStage.tsx` 只在至少两项时使用勾选。现单选目标优先，扫描、详情和卸载共用目标，点击其他行会提示先清空勾选。 |
| 切换到仅含 Beta 的商店分类 | 详情仍是 Alpha | `src/components/AppsView.tsx` 独立持有筛选，父组件按全量列表选焦点。现共享同一筛选、排序和搜索结果，无勾选时回落到可见行，无匹配时不提供操作。 |
| 勾选 Alpha 和 Beta，搜索 Beta | 卸载和扫描按钮仍可点击 | `src/App.tsx`、`src/components/AppsView.tsx`、`src/components/DetailStage.tsx` 原先只提示数量。现保留已勾选队列，存在隐藏项时同时锁定按钮和事件入口，显示全部后可复核。 |
| 带 `?select=3` 启动 | 自动勾选了 Driver | `src/App.tsx` 启动预选直接截取最大项。`src/lib/safetyLogic.ts` 和列表现为启动、批选、Shift 共用风险约束。预选只取当前筛选中非高危、非 Oculus 项。 |
| 打开标准卸载确认 | 未出现模拟宿主的 `backend-standard-Alpha` | `src/components/UninstallModal.tsx` 使用前端推导命令。`src/types.ts`、`src/lib/bridge.ts` 和 `src/lib/safetyLogic.ts` 现从宿主计划同时生成展示和提交凭据。 |
| 选中 Oculus 项并检查标准卸载按钮 | 按钮可用 | `src/components/DetailStage.tsx` 和 `src/lib/safetyLogic.ts` 现识别来源及卸载类型，阻止自动卸载并引导 Meta Quest 官方客户端。扩展回归另测缺计划、空令牌和拒绝原因。 |
| 扫描后筛选文件，点击仅选安全推荐，再清理 | 请求仍含文件和隐藏注册表项 | `src/components/JunkView.tsx` 原来从全量结果重选。现推荐只取当前筛选，隐藏勾选锁定清理，提交重新核对可见项及安全标记。 |
| 未预演直接查看还原按钮 | 按钮可用 | `src/components/RecoveryView.tsx` 原来直接发送 `apply=true`。现须同一份列表的同一条记录预演成功、无冲突，再审阅路径、摘要、详情并确认。 |

## 后续审查与回归

| 文件 | 根因与处理 | 已验证与边界 |
| --- | --- | --- |
| `src/App.tsx`、`src/components/AppsView.tsx`、`src/lib/safetyLogic.ts` | 旧 Shift 更新函数读取可变锚点，端点还可加入高危项。现先捕获锚点，排序、筛选、换页、清空、移除和刷新后旧范围失效。高危项只允许逐项勾选。防止重名 ID 误选时跳过所有标识冲突项并提示，其他应用仍可用。 | 实测 Shift 跨越驱动、以驱动为端点、排序后选择、批选保留手动高危项、队列移除至单项、启动搜索、刷新后风险升级或令牌改变、重复 ID。未实测万级列表滚动。 |
| `src/App.tsx`、`src/components/DetailStage.tsx` | 加载期间旧清单仍可操作，恢复列表未防乱序，签名及复制反馈可能对应上一个应用。现按请求序号接纳结果，失败清空旧清单，刷新期间暂停操作，按目标复位详情。 | 延迟响应验证应用、签名、恢复记录和残留的旧结果均不能替换新值。未调用真实证书接口。 |
| `src/components/UninstallModal.tsx`、`src/components/Dialog.tsx` | 原卸载后清理期间仍可关闭，取消请求失败会卡住，进度和结果会暗示成功。现使用原生模态框，在进行中阻止关闭及重复提交，取消失败允许重试，超时或执行状态不明时暂停后续清理。 | 交互验证双击只提交一次、取消失败、取消事件、禁选项、实际备份路径、关闭自动扫描及不确定结果。原生焦点循环及 WebView2 顶层遮罩未实测。 |
| `src/components/JunkView.tsx`、`src/App.tsx`、`src/lib/safetyLogic.ts` | 切换页面会重建默认选择，输入新目标时仍能清旧结果。现由父组件保存勾选，按已成功清理的 ID 删除，保留失败项及手动取消项。新目标、重扫、恢复或卸载后淘汰旧结果。 | 实测清理中导航锁、部分成功、手动取消、扫描报错、目标输入变更、未知清理结果。未移动真实文件。 |
| `src/components/RecoveryView.tsx` | 预演结果可能被换行、刷新、失败或重复点击复用。绑定记录对象和请求阶段，确认后即消费预演，等待中暂禁导航。宿主正式请求返回冲突预演时明确显示未执行和原因。 | 实测跨记录、取消、刷新、失败、双击和复核冲突。未还原真实文件或键值。 |
| `src/components/DetailStage.tsx`、`src/components/JunkView.tsx`、`src/components/RecoveryView.tsx`、`src/components/SettingsView.tsx`、`src/components/UninstallModal.tsx` | 旧文案把登记体积或移入回收站的大小当成释放空间，夸大备份与恢复能力。现分开显示占用估算、计划备份、实际备份记录和处理项数。 | 断言确认、清理结果不承诺释放空间或无损备份。未测量磁盘空间。 |
| `src/components/TopBar.tsx`、`src/components/SettingsView.tsx`、`src/lib/themes.ts`、`src/lib/bridge.ts` | 窗口、复制和提权拒绝未反馈，异常设置可能阻止启动，缺宿主时返回虚构目录。现反馈调用错误，检查设置类型，断开宿主时显示不可用。 | 实测主题、偏好持久化、Escape、窗口错误、剪贴板拒绝、提权取消和缺宿主。未操作系统窗口或 UAC。 |
| `src/index.css`、`src/components/AppIcon.tsx`、各视图与对话框 | 原点击行依赖鼠标，开关缺少名称，窄窗口的固定栏宽可能挤压内容。补充键盘行操作、勾选及展开状态、焦点轮廓、减少动画、文字对比度、窄屏换行和分栏堆叠。装饰性图标隐藏于辅助技术，回退字符按 Unicode 码点取值。 | 实测空格勾选、开关名称及状态、Escape 不误清搜索框。CSS 通过构建，未实测读屏器、实际字体、跨显示器缩放和 125% 至 200% DPI。 |
| `src/main.tsx`、`index.html`、`public/favicon.svg`、`public/favicon.ico` | 核对 React StrictMode、中文语言、视口、入口及相对图标路径。无需修改。 | 测试也以 StrictMode 挂载。检查构建 HTML 引用、SVG 内容、ICO 文件头与 7 个条目，未做像素比对。 |
| `tsconfig.json`、`vite.config.ts`、`pnpm-workspace.yaml` | 检查严格类型选项、相对资源基址、构建目标和依赖构建许可。无需修改。 | 生产源码经 TypeScript 及 Vite 构建。测试仍由 esbuild 转译后交给 Node 运行。 |
| `package.json`、`pnpm-lock.yaml`、`tests/run-tests.mjs`、`tests/safetyLogic.test.ts`、`tests/interactions.test.tsx` | 新增仅开发用依赖及交互测试。测试运行器在项目依赖目录下生成独立临时包，执行后移除。原有 5 项断言未改。 | 真实 React、TanStack 虚拟列表及消息桥，jsdom 模拟尺寸和对话框开关，内存消息桩支持乱序、拒绝、序列化及挂起。未启动真实浏览器。 |

## 宿主联调与复测

- `apps.list` 的 `standardPlan` 和 `silentPlan` 提供 `command`、`modeLabel`、`willBackupReg`、`needsAdminHint`、`allowed`、`reason` 与 `token`。整批存在高危项时强制标准计划，并要求显式风险确认。其他情况按静默开关读取对应计划，具体执行方式由宿主决定。旧的 `resolveEffectiveUninstallCommand` 仅供既有纯函数测试使用。
- `apps.uninstallBatch` 发送 `appIds`、`silent`、`autoScanJunk`、`allowCritical`、`planTokens`。令牌按原样的应用 ID 配对，界面不会发送命令文本。任一计划缺失、拒绝、命令或令牌为空，均阻止该模式的整个批次。宿主仍需依据最新清单校验计划。
- `recovery.restore` 先发送 `apply=false`，独立确认后才发 `apply=true`。后者若返回 `dryRun=true`，界面提示未执行。进度事件只有通道及可选应用 ID，同通道的重叠请求无法严格区分每条进度消息。最终结果按请求序号隔离。
- 在 `web/` 执行 `pnpm test` 和 `pnpm build`。本次共 29 项通过（5 项原测试、24 项组件交互），无跳过，生产构建通过。前后端字段仅与共享目录中的宿主和引擎源码核对，尚未在实际 WebView2 和 Windows 桌面链路端到端验证。
