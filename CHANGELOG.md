# 更新记录

## 0.4.1 (2026-12-12)

- 关闭本插件的自动检查时，同时取消排队与进行中的后台检查，忽略迟到结果。手动检查和其他插件不受影响；重启时保留完整的插件更新缓存并跳过损坏记录。
- Cancel queued and in-flight background checks per plugin without interrupting manual checks or other plugins. Keep the complete update cache across restarts and skip malformed records.

## 0.4.0 (2026-12-06)

- 新增 `find_element`：按名称、控件类型或 AutomationId 搜索整个窗口的控件树，匹配项直接获得元素编号；带 `timeout_ms` 时等待控件出现，或用 `until: "disappear"` 等它消失。控件树被 `maxElements` / `max_depth` 截断时会明确提示。
- 坐标点击现在按指针下的控件判断是否需要审批；回车、空格和带换行的输入按焦点控件判断。经典对话框里的「确定」「是」还会结合对话框标题和提示文字判断，例如“确定删除？”会先审批。
- `launch_app` 只启动窗口程序（完整路径或 `notepad` 这类程序名）、`list_apps` 的应用 ID，以及 http / https / mailto / ms-settings 链接；脚本、快捷方式、安装包、控制台程序和 mshta、wscript、rundll32 等宿主程序一律拒绝。审批前先由 helper 解析目标，审批提示写明实际要运行的程序。
- 硬拒绝改为按程序名和整词匹配，“reset.txt”“运行报告.docx”“Bookkeeper.xlsx”这类标题不再被误拦。应用自己的对话框（另存为、确认框）可以操作；资源管理器的「运行」对话框、凭据提示和 UAC 仍然拒绝，并新增开始菜单、Windows 搜索、任务管理器、注册表编辑器等启动面。
- 资源管理器和打开/保存对话框的地址栏只能提交已存在的本地文件夹绝对路径：在地址栏里回车、`type_text` 带换行、点「转到」按钮或选中建议/历史条目时，只要内容不是已存在的文件夹（例如 `cmd /c ...`、`shell:` 位置、网络路径）就返回 `hard_denied`。规则在 helper 里执行，`approval: never` 和 `cua` 调用同样生效；在文件列表里打开文件不在此列。
- 修复 PrintWindow 截图相对窗口偏移约 7px、DPI 虚拟化窗口按错误比例裁切、深色窗口被当成黑边裁掉；水平滚轮方向修正；`press_key` 的 `question`、`plus` 等符号键按目标窗口的键盘布局补上 Shift。
- UWP 应用按 AUMID 识别，不再统一显示为 ApplicationFrameHost；隐藏（cloaked）窗口不再列出，操作时返回 `window_cloaked`；以管理员身份运行的窗口拒绝输入并返回 `target_elevated`；被模态对话框禁用的窗口会指出挡住它的对话框；锁屏界面在前台时按锁定处理。
- 性能：进程信息改用轻量查询，`list_windows` 在测试机上从 33–50ms 降到 1–4ms；UIA 控件树通过 CacheRequest 批量读取。
- Helper 协议升级到 v4。
- `cua` 对齐官方 DSH CUA 接口（`@deepseek-ai/dsh-cua` 0.2.3）：方法名、`{ method, params }` 原始请求、字符串 `windowId`、`snapshotId`、动作返回 `{ dispatched, foregroundChanged }`、截图像素与窗口框千分比坐标、按行滚动，并新增 `findApps`、`listActions`、`performAction`、`invoke`、`getActionSchema` 等方法；原始请求按 Schema 逐字段校验。0.3.x 的调用形式仍然兼容。
- 不兼容变更：程序里的 `window.getAccessibilityTree()` 现在直接返回控件树文本，不再返回带 `tree` / `elements` 的对象。
- `cua` 的错误改用 DSH CUA 错误码（如 `STALE_SNAPSHOT`、`OBSERVATION_REQUIRED`、`WINDOW_OBSCURED`、`APP_ACCESS_DENIED`），插件原错误码保留在 `legacyCode`；平铺工具的错误码不变。
- 应用授权问题改用官方问题 ID `cua-app-access`，选项为「本会话允许 / 拒绝 / 始终允许」；关闭询问返回 `approval_denied` 且不记录决定，子任务返回 `approval_unavailable`。显式移动真实指针改为每个会话只问一次（`cua-system-input`），参数改名 `useSystemInput`、配置改名 `requireSystemInputApproval`，旧名仍可用。
- 完全权限（DSH 审批策略 `never`）下，应用授权、真实键鼠输入和敏感动作确认改为弹出问题卡询问，与官方 DSH CUA 一致。此前完全权限会直接拒绝这些请求，没有存过「始终允许」的应用都无法操作。敏感动作的问题卡（`cua-action-approval`）每张只放行一次；其他权限模式不变，宿主既没有问题卡也没有审批服务时仍然拒绝。
- 修复 DSH `0.2.3-alpha` 上 `cua_run_code` 每次都报 `Cannot redefine property: inspect`：该版本的 PTC 运行时自带只读的 `inspect` 全局，插件改用 `Object.defineProperty` 覆盖它。
- 新增配置 `blockSystemInput`（拒绝所有真实键鼠输入，只保留观测与 UIA 动作）、`agentPreset`（`ptc` 预设的 Agent 拿到原始 `cua`，其他 Agent 拿到 `cua_run_code`，与官方按 Agent 注册的规则一致）和 `maxAppMatches`。
- `perform_secondary_action` 接受 `ExpandCollapse.Expand` 这类 Pattern.Action 名称和参数。输入途中窗口失去前台时停止发送并报 `focus_lost`，用户正在用鼠标时报 `input_busy`；输入前就被策略拒绝的请求不再清空观测。
- 提供 `cuaAccess` 与 `cuaPrograms` 服务；DSH 0.2.3-alpha 的提示段退役、run_code 图片与 PTC 状态丢失通知按探测启用。宿主要求提高到 DSH `>=0.2.2-rc.5`。
- 在 DSH `0.2.2-rc.5` 与 `0.2.3-alpha.4` 的真实 CLI 中验证：18 个工具与随包技能注册、每个 Agent 只注册一个 cua 工具（非 `ptc` 预设拿到 `cua_run_code`）、完全权限下的应用授权、动作确认与键鼠询问、`cua_run_code` 程序实跑、默认模式下的动作审批、截图附件、原生输入、取消及回合清理。
- Add `find_element`: search a window's whole accessibility tree by name, control type or AutomationId; matches get element indexes, and `timeout_ms` / `until: "disappear"` wait for UI to appear or go away. Truncated trees now say so.
- Pixel clicks are judged by the control under the pointer, and Enter, Space and typed newlines by the focused control; OK / Yes in a classic dialog is also judged by the dialog's title and message.
- `launch_app` starts windowed programs, app ids from `list_apps`, and http, https, mailto or ms-settings links only. Scripts, shortcuts, installers, console programs and script hosts are refused, and the approval prompt names the program that would run.
- Hard deny matches program names and whole words, so titles such as "reset.txt" no longer trip it. App dialogs are reachable; the Explorer Run dialog, credential prompts and UAC stay denied, and the Start menu, Windows Search, Task Manager and Registry Editor are added.
- The address bar of File Explorer and of Open/Save dialogs commits only an absolute path to an existing local folder. Return, a line break in `type_text`, the go button and suggestion or history picks are refused with `hard_denied` for anything else, such as `cmd /c ...`, `shell:` locations or network paths. The helper enforces this in every approval mode and for `cua` calls; opening files from the file list is not covered.
- Fix PrintWindow captures that were about 7px off the window, DPI-virtualized crops, dark windows cropped as black borders, the reversed horizontal wheel, and punctuation keys that lost Shift.
- Identify packaged apps by AUMID, skip cloaked windows (`window_cloaked`), refuse input to elevated windows (`target_elevated`), name the dialog that blocks a disabled window, and treat the lock screen curtain as locked.
- `list_windows` went from 33-50 ms to 1-4 ms on the test machine; the UI Automation walk reads through a CacheRequest. Helper protocol v4.
- `cua` follows the official DSH CUA interface (`@deepseek-ai/dsh-cua` 0.2.3): method names, raw `{ method, params }` requests, string `windowId`, `snapshotId`, `{ dispatched, foregroundChanged }` action results, screenshot-pixel and frame-thousandth coordinates, line scrolling, and the new `findApps`, `listActions`, `performAction`, `invoke` and `getActionSchema`. Raw requests are checked field by field against the schema. 0.3.x call forms still work.
- Breaking: `window.getAccessibilityTree()` in a program now returns the tree text instead of an object with `tree` / `elements`.
- `cua` errors carry DSH CUA codes (`STALE_SNAPSHOT`, `OBSERVATION_REQUIRED`, `WINDOW_OBSCURED`, `APP_ACCESS_DENIED` …) with the plugin code in `legacyCode`; flat-tool codes are unchanged.
- The application access question uses the official id `cua-app-access` with "Allow for this session / Deny / Always allow"; a dismissed question returns `approval_denied` without recording a decision, and a subagent gets `approval_unavailable`. An explicit real-pointer move asks once per session (`cua-system-input`); the parameter is now `useSystemInput` and the setting `requireSystemInputApproval`, and the old names still work.
- Under Full access (DSH approval policy `never`), app consent, real-input requests and sensitive-action confirmations ask through a question card, as the official DSH CUA does. Full access used to refuse them, so an app without an "Always allow" grant could not be operated. A sensitive-action card (`cua-action-approval`) allows one action; other permission modes are unchanged, and a host with neither questions nor approvals still refuses.
- Fix `cua_run_code` failing on every call on DSH `0.2.3-alpha` with `Cannot redefine property: inspect`: that PTC runtime defines a read-only `inspect` global, which the plugin now replaces with `Object.defineProperty`.
- New settings: `blockSystemInput` refuses all real mouse and keyboard input and keeps observation and UI Automation actions; `agentPreset` gives Agents on the `ptc` preset the raw `cua` tool and other Agents `cua_run_code`, as the official provider does; `maxAppMatches` caps `findApps`.
- `perform_secondary_action` accepts Pattern.Action names such as `ExpandCollapse.Expand` with an argument. Input stops with `focus_lost` when the window loses the foreground and fails with `input_busy` while the user is using the mouse; refusals raised before any input no longer discard observations.
- Provide the `cuaAccess` and `cuaPrograms` services; prompt-section retirement, run_code images and the PTC state-lost notice of DSH 0.2.3-alpha are enabled when the host offers them. Requires DSH `>=0.2.2-rc.5`.
- Verified in the real DSH `0.2.2-rc.5` and `0.2.3-alpha.4` CLI: the 18 tools and the bundled skill register, each Agent gets a single cua tool (`cua_run_code` off the `ptc` preset), app consent, action confirmation and the system-input question under Full access, a `cua_run_code` program run, action approval in the default mode, screenshot attachments, native input, cancellation and turn cleanup.

## 0.3.4 (2026-11-28)

- 更新详情页现在会保留较新检查的结果，慢轮询返回时不再把版本或任务状态退回旧值。
- Keep newer update-check results and job status when an older background request finishes later.

## 0.3.3 (2026-11-23)

- 接入 `DSH_CU_AUDIO=1` 环境变量开关至 `resolveConfig`（与报错提示及原生 helper 对齐），修复侧栏槽位 `sidebar.panellist` 的 `label` 为动态函数以支持运行期中英文切换刷新，并将中文标签与 `locale/zh.json` 统一为「电脑操作」，均补充契约单元测试。
- 全面重构修正 `docs/REFERENCE.zh.md` 与 `docs/REFERENCE.en.md`（同步协议 v3、区域裁剪与 `mouse_move`、17 平铺工具 + CUA/PTC、7 道安全闸门、24 行错误码处置表、去重章节、移除本机硬编码路径，并修复语言切换与工作台/详情页更新说明）。
- Wire `DSH_CU_AUDIO=1` into `resolveConfig` to match tool guidance and the native helper; pass `sidebar.panellist` `label` as a live locale thunk and align its Chinese label (`电脑操作`) with `locale/zh.json` (with contract tests); rewrite `docs/REFERENCE.{zh,en}.md` for protocol v3, region crop, `mouse_move`, 17 tools + CUA/PTC, 7 safety gates, error-code recovery table, and clean cross-links.

## 0.3.2 (2026-11-20)

- 升级共享更新组件至 0.2.10，移除跨插件右下角浮动提醒，保留工作台及插件详情页更新控制。

- 环境释放统一规范无会话 scope，正确撤销尚在等待的应用授权请求，避免释放后晚到授权重新生效。

## 0.3.1 (2026-11-20)

- 完成发布前授权、会话隔离、撤销、取消与工作台输入限制复查，并验证原生组件构建及不操控桌面的契约回归。
- Verify application consent, session isolation, revocation, cancellation, workbench input limits, native builds, and mock contract regressions before release.
- 同步共享更新组件 0.2.9，修复取消窗口和失败响应清理，并确保运行中旧协调器在空闲后接管修复。

## 0.3.0 (2026-11-20)

- 新增 Harness「电脑控制」工作台，支持四种 Suite 同步布局、权限矩阵、截图与 UIA 联动、操作审计、PTC 和内联更新。
- 接入 provider 互斥槽位、`/cu` 直控命令、应用授权持久化、撤销代次和原生 64px 图标。
- 提供 17 个平铺工具、保留式 CUA 应用和窗口对象，以及可用 TypeScript PTC 运行时下的 `cua_run_code`。
- Helper v3 增加客户区千分比坐标、窗口平移补偿、缩放与 DPI 防护、区域截图、长按释放校验和拖拽路径校验。
- 原生编译产物按内容哈希缓存，子进程剥离 Electron 与 Node 调试环境变量。截图诊断记录抓屏和附件阶段耗时。
- 修复工作台请求体按字符而非字节限制造成的边界，超限流式请求现在在触碰执行后端前拒绝。
- Preserve the 0.3.0 Computer Use workbench and safety model; bound streaming request bodies by UTF-8 bytes before dispatch and retain the Windows fixture regression.

## 0.2.20 (2026-11-20)

- 升级共享更新组件至 `@stardustlc/dsh-updates@0.2.7`：对话页「有新版本」提醒浮卡支持无交互 15 秒自动收起（悬停、聚焦、查看记录或确认弹窗时自动暂停，安装成功提示 6 秒收起，安装中/失败/需要重启仍保持常驻不隐藏）。
- Upgrade `@stardustlc/dsh-updates` to `0.2.7`: auto-dismiss idle update reminder cards after 15s and silent complete cards after 6s while pausing on hover/focus/notes/dialogs and keeping active, failed, or restart-required cards pinned.

## 0.2.19 (2026-11-20)

- 升级共享更新组件至 `@stardustlc/dsh-updates@0.2.6`：同步修复浮卡与日历按钮重叠、详情页/工作台挂载时更新提示不及时让位、`package-moved` 与包管理器错误诊断文案，并保留过期检查自动刷新。
- Upgrade `@stardustlc/dsh-updates` to `0.2.6`: fix floating Calendar FAB clearance, reminder yield on native detail/workbench mount, and `package-moved` / package-manager error guidance; retain stale-check refresh.

## 0.2.18 (2026-11-18)

- 升级共享更新组件至 `@stardustlc/dsh-updates@0.2.5`：独立安装插件详情页底栏去重（保留组合包组件委派与对话页热更新卡片），补齐 `bundle-in-use` 组合包占用提示说明，并在检查结果过期或远端版本变更时自动刷新元数据，彻底消除 `check-first` 卡顿。
- Upgrade `@stardustlc/dsh-updates` to `0.2.5`: deduplicate standalone native plugin detail footers while keeping Suite delegation and in-chat reminder cards, surface clear `bundle-in-use` guidance, and automatically refresh expired update checks without `check-first` stalls.

## 0.2.17 (2026-11-18)

- 升级共享更新组件至 `@stardustlc/dsh-updates@0.2.4`：对话页新增一键热更新提醒卡片，自动检查周期缩短至 6 小时，手动热更新后可顺手开启包含兼容功能小版本的空闲自动更新。
- Upgrade `@stardustlc/dsh-updates` to `0.2.4`: add an actionable in-chat hot-update reminder card, 6-hour background update checks, compatible minor+patch idle auto-updates, and a post-update opt-in prompt.

## 0.2.16 (2026-11-18)

- 同步 `@stardustlc/dsh-updates` 0.2.3：侧边栏工作台平时默认隐藏底部更新栏（零高度占用），仅在检测到兼容新版本或执行更新时浮现单行精简提示条；完整更新设置与检查入口统一保留在 DSH「插件」详情页底部。
- Sync `@stardustlc/dsh-updates` 0.2.3: keep the sidebar workbench update footer hidden by default when up-to-date, surfacing a single-line compact strip only for actionable updates or active jobs while retaining full controls in native Plugin Details.

## 0.2.15 (2026-11-18)

- 更新区底部新增克制、无打扰的 GitHub 点赞与问题反馈快捷链接，并完善中英文检索关键词。
- Add subtle, non-intrusive GitHub Star and issue feedback links in the update footer, and expand search keywords.

## 0.2.14 (2026-11-18)

- 同步 `@stardustlc/dsh-updates` 0.2.1：恢复 Suite 整包统一更新（移除独立拆包迁移），保留整包与独立插件的原地热更新与失败自动回滚。
- Sync `@stardustlc/dsh-updates` 0.2.1: restore unified Suite bundle updates (removing standalone conversion) while retaining in-place hot reload and automatic rollback.

## 0.2.13 (2026-11-18)

- 深度适配 DSH 0.2.2：补齐 manifestVersion 1、双语元数据与 win32 平台声明；改用 Cordis 4 `ctx.effect` 异步清理桥接进程与光标状态，合并同会话并发启动并兼容 `ctx.approval` 审批服务。
- Deeply adapt to DSH 0.2.2: declare manifestVersion 1, bilingual locale metadata, and win32 platform support; migrate bridge and cursor teardown to Cordis 4 `ctx.effect`, deduplicate concurrent session startups, and support `ctx.approval` fallback.

## 0.2.11 (2026-11-17)

- 在原生插件详情页单独检查和安装兼容版本。自动安装默认关闭，可为该插件开启空闲时的稳定补丁更新。
- Check and install compatible versions separately from the native plugin details. Automatic installation is off by default. Enable it for this plugin to apply stable patches while idle.

## 0.2.10 (2026-11-14)

- 适配 DSH 0.2.2-rc.3：最低 Harness 版本声明提升至 0.2.2-rc.3，运行时代码未变。
- Support DSH 0.2.2-rc.3: raise the minimum Harness declaration to 0.2.2-rc.3; runtime code is unchanged.

## 0.2.9 (2026-11-04)

- 同步共享界面：嵌入设置时继承宿主底色，输入框跟随主题，空状态保持可读宽度；新版 DSH 可显示插件设置图标。
- Align embedded surfaces, themed inputs, readable empty states and optional native settings icons.


## 0.2.8 (2026-11-03)

- 文档整理：删除重复且过时的「安装」小节，安装路径只保留原生插件管理 + 重启 + `computer_use_health` 自检。
- 「配置」改为完整选项表（含 `appConsent`、`redactApps`、`riskyPattern`、`launchTimeoutMs` 等），删掉第二份不完整的配置示例。
- 「安全模型」补齐实际闸门顺序：硬拒绝 → 可达性 → 应用授权 → 动作审批 → `redactApps` → 前台证明 → 快照 TTL。
- 新增「失败与恢复」错误码表（18 行），说明每个失败该由用户还是助手处理；合并重复的「已知限制 / 已知边界」。
- 中英文 README 都指向随包技能 `computer-use-windows`，作为助手侧的操作与失败处置手册。
- Documentation pass: remove the duplicated installation section, publish one complete configuration table, document the real safety-gate order, merge the duplicated limitation sections, and add an error-code recovery table plus the bundled skill reference.

## 0.2.7 (2026-10-30)

- 重整中英文首页：用途、三步流程图、安装入口与操作示例；详细配置与边界集中到完整说明。
- 保留下载统计、独立更新选择、问题反馈和贡献入口；原封面与运行功能保留。
- Refresh bilingual landing pages, workflow artwork, quick starts and reference navigation.


## 0.2.6 (2026-10-30)

- 原生插件列表与详情新增专门生成的鲸鱼娘图标：大头像、独立功能符号、透明留白，适合 30 / 36 px 显示；原封面保留。
- Add purpose-made whale-girl artwork with a distinct function emblem, transparent padding and small-size readability; preserve the original cover.


## 0.2.5 (2026-10-29)

- 补齐中英文使用流程：准备、入口、具体操作与结果核对；新增累计 npm 下载徽章并保留月统计。
- Add practical getting-started workflows and lifetime npm download badges alongside monthly counts.

## 0.2.4 (2026-10-29)

- 同步仓库与 npm 的简明介绍、中英文 README 和反馈入口；本次为文档与包元数据更新。
- Sync npm descriptions and both README guides with the repository, including issue and pull-request links.
- Include the English guide in the npm package.

## 0.2.3 (2026-10-27)

- 修复分批更新时的新旧更新控件混用：保留原页面、草稿与安装保护，空闲后接管旧控制器，兼容旧入口。

## 0.2.2 (2026-10-27)

- 更新控件移至原有工作台或原生插件详情页底部；更新记录与选项原地展开，移除独立更新菜单与页面。
- 保留原页面操作与草稿，自动安装默认关闭；安装前确认，遇到未保存修改或运行任务时暂停。

## 0.2.1 (2026-10-27)

- Refresh shared update controls for independent and Suite installations, with explicit whole-bundle scope.
- Keep automatic installation off by default and preserve independent installation behavior.

## 0.2.0 (2026-10-26)

- Add this plugin’s own update controls and independent preferences. Automatic installation stays off until explicitly enabled.
- Confirm manual installs, preserve local sources and disabled state, pause for tasks or unsaved changes, and use native DSH recovery without forced restarts.
- Require the public DSH 0.2.1-rc.3 update APIs; Suite components remain managed through Suite.

## 0.1.2 — 2026-10-18

- 适配真实 DeepSeek Harness：标准 JSON Schema 参数、模型可见的截图附件、审批审计，
  以及会话独立的应用授权、helper 和观测缓存；修正截图缩放后的坐标换算。
- 超时或取消后停止原生请求，确认旧 helper 退出后再返回失败。长文本输入可中途取消，
  按键和鼠标按钮在退出路径释放；回合结束时主动关闭 helper 与覆盖层。
- 输入或抓屏失败后清除观测，要求重新执行 `get_window_state`；截图 id 跨 helper 重启唯一。
  更新时若旧 helper 正被占用，可将新版编译到独立路径。
- 原生协议升级到 **2**。默认 helper 会自动重编译；使用自定义 `helperPath` 时需同步更新。
- 增加 18 项参数、策略和进程生命周期回归，并在 DSH `0.2.1-rc.2`、
  `0.2.1-alpha.5` 中验证真实截图、审批、输入、取消及回合清理。

本版未验证音频录制、多应用长任务或与 Codex 的模型任务成功率对比。
Codex SDK 和二进制未纳入分发，改进为独立实现。
