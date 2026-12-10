# 路由、窗口、Mock 与版本

> 本文件是 SoufflePet React UI 桥接契约 v1 的一个分册；入口与索引见 [../SKILL.md](../SKILL.md)。
> 章节编号沿用原契约（§1–§13），跨分册引用保持稳定。

## 9. 路由

- `#/chat/:sessionId`；`#/chat` 自动跳到活动会话。
- `#/settings/{llm,models,appearance}`；`#/extensions/{plugins,skills,mcp}`（插件、技能、MCP 合并页，页内标签切换）；`#/tasks/{tasks,history}`（自动化任务独立页，页内标签切换，缺省为 `tasks`）。
- 页面启动时若 URL 无路由，用 snapshot 的 `activeSessionId` 替换；非法路由回落到 `#/chat`。
- 宿主 `nav.goto` 只改 hash，不重建窗口；浏览器前进/后退可用。
- 侧栏开合与抽屉是纯页面状态；开合偏好同步到 `UiSidebarCollapsed`（防抖 300 ms）。桌面宽度下收起即完全隐藏（宽度 0，不保留图标轨道），开关固定在标题栏最左侧；<720 px 使用抽屉，抽屉开合不写入折叠偏好。
- 会话搜索是「工作区」分区右侧操作区里的一个图标：点击后整个操作区（标题 + 选择工作区 + 新建会话）展开为搜索输入框，`Esc` 或点 × 收起并清空关键字；收起态不常驻搜索框。

## 10. 窗口行为

- 关闭 = `Hide()`；退出由托盘/应用生命周期负责。
- 标题栏空白区 `pointerdown` → `window.drag`（宿主 `ReleaseCapture + WM_NCLBUTTONDOWN/HTCAPTION`）。
- 8 向缩放：页面最外圈 6 px 判定并设 cursor，`pointerdown` → `window.resize`；宿主 `GetCursorPos` 填 lParam 后发 `WM_NCLBUTTONDOWN`。最大化时页面禁用边带。
- 双击标题栏 → `window.maximize`；最大化状态由 `window.state` 同步。
- 首次显示 1120×760 DIP，最小 400×520；几何与置顶状态存 `ui-window.json` 并夹到工作区。
- 顶栏置顶按钮 → `window.toggleTopmost`；按钮用 `aria-pressed` + `data-active` 表示状态，点击期间禁用防重复触发。
- `Esc` 只关闭最上层浮层/抽屉，不隐藏主窗口；快捷键 `Ctrl+Alt+Space` 由宿主切换窗口显隐。

## 11. Mock 模式（前端独立开发/验收）

- 页面检测 `typeof window.invokeCSharpAction !== 'function'` 或 URL `?mock=1` 时启用 mock host。
- mock 实现同一套方法与事件，覆盖：
  - 空会话欢迎页；
  - 富消息（Markdown/表格/代码/KaTeX/思考/工具/审批/提醒/附件/用量）；
  - `?scenario=long` 500 条消息；
  - 模拟流式（40 ms 一个 chunk）；
  - 全部设置面板 fixture。
- `dev/widths.html` 用 iframe 同时渲染 1416/1024/800/652/420 五档，供截图验收。
- mock host 只存在于 `src/bridge/mock-host.ts`，生产构建也会打入（体积小），但只有无宿主时才启用。

## 12. 版本与兼容

| 项 | 值 |
| --- | --- |
| `protocolVersion` | 1 |
| 最低 WebView2 | Chromium 156（Avalonia.Controls.WebView 12.1.2 自带；该包尚无 12.2.0，Avalonia 主包已升到 12.2.0） |
| 页面 base | `/app/` |
| 事件 rev | 宿主全局单调递增；页面按 session 缓存 |
| 后端 Core | `SoufflePet.Core` net10.0，无 Avalonia 引用 |

## 13. 与 v4 方案的差异记录

1. 视觉基线 `docs/prototype/chat-mock.html` 不存在 → 用 SPA mock + `dev/widths.html` 代替。
2. 窗口几何从 `window.json` 改为 `ui-window.json`（会话目录的历史窗口轮数等状态存 `state.json`）。
3. 不新增 `LegacyChatViewModel`：旧 `ChatViewModel` 原样保留到 P4，避免双状态源；M7 已随旧窗口一起删除。
4. 系统强调色用 DWM/注册表读取，不引入 WinRT `UISettings`。
5. Mermaid 不纳入 v1；KaTeX 纳入。
6. 定时任务沿用 Once/Daily/Weekly/Interval，不新增 Cron 表达式。
7. 侧栏底部不虚构账号，改为宠物名 + 运行统计 + 设置。
8. 拖放附件 v1 仍不做（`AllowExternalDrop` 在当前 WebView 包没有公开 API）。
9. M2 启动期实现 `BootstrapRpc`：`chat.send` 只回 toast，真实对话在 M4 接入；M4 已用 `ChatRpc` 取代它，`session.*`/`chat.*` 全部走 Core 的 `ChatSession`/`ChatSessionManager`。
10. 启动开关：M6 起**默认 React**；M7 删除 `--react-ui`、`--legacy-ui`、`UiRenderer` 与旧 Avalonia UI，只保留 `--web-dev`（Vite dev server）与 `--open-ui`（启动即呼出，验收用）。
11. `/state` 分片只存 payload / snapshot 本体（不存 envelope）；M2 曾登记整个 envelope，超过 256 KB 的快照会丢字段，M4 已修正。
12. `/local-file` token 有效期 12 小时（`/state` 仍 5 分钟且一次性），避免聊天记录滚动重渲染后图片 404。
13. 应用数据根目录可用环境变量 `SOUFFLEPET_DATA_DIR` 覆盖（自动化验收隔离用户数据）；默认仍是 `%AppData%\SoufflePet`。
14. M5 设置页需要重命名提供商/MCP 服务器：`ProviderDto` 与 `McpServerDto` 增加可选 `previousName`（仅 save 入参，响应不返回），不改变既有字段语义。
15. 插件配置保存只提交 configSchema 表单字段并保留 `config` 中未展示的键；字段值由宿主按 `configSchema.type` 转换，`list` 接受数组或换行/逗号分隔文本。
16. CSP 的 `font-src` 必须包含 `data:`：KaTeX 的字体在打包后有 data URI 回退，否则 Chromium 会在控制台报 CSP 错误。
17. M7 清理：删除旧 Avalonia 对话/设置窗口、六个设置面板 VM、`MarkdownTextBlock`/`MarkdownParser`、`WebViewPetWindow`、旧样式与 `ViewLocator`；`ChatWindowService` 由 `AppWindowService` 取代，`ChatTriggerRouter` 去掉 `Enabled/Disable`（不再有旧窗口消费者）；桌宠与 WebView2 主窗口各一个。WebView2 初始化失败只记录错误并弹一次系统提示，不再回退旧 UI。
18. M8 安全/性能：`AppWebWindow` 只允许 SPA 同源顶层导航，跨源 http(s) 交给系统浏览器、其它 scheme 直接取消；`NewWindowRequested` 不在应用内开新窗口；页面默认右键菜单按输入/选区放行，其余禁用。Windows 11 应用 DWM 圆角；RPC 耗时 ≥16 ms 打 Debug 日志。
19. 桥并发/取消：写请求串行化，只读与窗口命令不占写锁；请求使用窗口生命周期 token。`event` envelope 增加顶层 `rev` 以支持非对象 payload；`payload` 不再被强制转成空对象。
20. 设置落盘改为锁内序列化 + 临时文件原子替换；`/local-file` 按路径缓存 token 并每分钟清理过期项；`chat.file.open` 收窄到会话附件/工作区并拒绝可执行扩展名。
21. 新建会话延迟落盘：`session.new` 先只在内存里开草稿（不写 `sessions.json`、不建会话目录、不进侧栏与搜索），首条用户消息发出后由宿主转正；连点「新会话」复用/收敛草稿。删除最后一个会话时同样只补草稿，不再立刻造出空的已保存会话。
22. 会话存储迁到 `%USERPROFILE%\.souffle\sessions`：按工作区分组为 `<workspace-group>/<id>/`，索引改为根目录 `index.json`；不做旧 `%AppData%\SoufflePet` 会话与旧 `conversations.jsonl` 的自动迁移。其余数据（`memory.json`、统计、调度日志、窗口几何、附件）也统一在 `~/.souffle`。
23. 输入卡底部工具条：附件 → 审批模式（都在输入框内左侧），模型选择靠右、紧邻发送按钮；工作区选择仍留在输入卡上方的上下文行。
24. 消息元信息（时间、复制按钮、本轮用量）放在气泡外、气泡下方，跟随气泡左右对齐；复制按钮在整行 hover/focus 时显示。
25. 工具气泡标题改为可定制的 `tool.label`：内置工具按「动词 · 参数」生成（如 `运行命令 · npm test`、`读取 · a.txt`），插件可用 `AIFunction.AdditionalProperties["display"]` 模板覆盖，MCP 工具使用服务端 `title`；`label` 随工具记录落盘，刷新/重启后仍保留，缺失时界面回退到「调用工具：名称」。
26. 新增 `write_file` / `edit_file` 工具与 diff 显示：写入前按 `ToolApproval` 审批（审批详情带 diff 摘要），写入后用 Myers 行级 diff 把结构化 `FileDiffDto[]` 挂到 `tool.diffs`；完整 hunk 存在会话目录 `diffs/<id>.json`，`conversation.jsonl` 只存 `DiffFile` 引用，恢复会话时按需加载，避免会话文件膨胀。文件超过 200 KB / 3000 行或差异超过展示上限时只给截断提示；`run_shell_command` 改文件无法可靠还原 diff，不做推断。
27. 编辑工具保留原文件编码：读取时记录 BOM 与实际编码（UTF-8 / UTF-16 / UTF-32），写回沿用；无 BOM 只接受 UTF-8。Diff 卡片默认收起，只显示文件头与 `+N −M`，点击后才渲染 hunk 行，避免长会话里堆出大量 DOM。
28. 写文件改为「同目录临时文件 + `File.Replace`」原子替换；不再单独维护 `backups/`。检查点改为统一会话检查点（`checkpoints/`，保留最近 50 个）：每个用户轮次按用户消息时间生成检查点，支持对话 + 文件一起回滚（回滚无法撤销），不再作为模型工具暴露。
29. 上下文压缩成功后会话自己再插一条 `summary` 气泡：`text` 是模型写出的摘要正文（Markdown，界面按正文渲染，不是对话正文），`expanded` 默认 true 可折叠，标题固定为「上下文摘要」。它与通知气泡一样只进内存、不落盘（摘要本体另外写进 `summary.md`，重启后挂回请求历史）。顺序为「正在压缩上下文…」→ `summary` → 命令结果气泡；命令结果气泡里的 `已压缩上下文：保留最近 N 轮原文…` 仍由 `/compact` 自己给。
30. 文件搜索拆成 `grep`（.NET 正则搜内容）与 `glob`（按 glob 找文件）两个工具：`grep` 跳过隐藏项与 `.git` / `node_modules` 等目录，`glob` 包含隐藏文件但默认跳过同样的目录（`includeIgnored` 可打开），两者都支持 `{a,b}` 花括号；都不设扫描文件数上限、但响应取消（`/stop` 能中断扫描）；命中超出返回上限时把完整结果写到会话目录 `tool-results/`（不设体积上限）并回报路径，切换工作区时随之搬迁。
