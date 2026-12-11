# 主题、存储与安全

> 本文件是 SoufflePet React UI 桥接契约 v1 的一个分册；入口与索引见 [../SKILL.md](../SKILL.md)。
> 章节编号沿用原契约（§1–§13），跨分册引用保持稳定。

## 6. 颜色与主题

- 页面只从 `snapshot.theme` / `host.theme` 取权威状态；URL 的 `?accent=` 只用于首帧。
- 首帧由 `src/theme/boot.ts` 在 React 挂载前执行（main 的第一个 import），不使用内联脚本，满足 CSP。
- `accent` 必须是 `#RRGGBB`，宿主保证在 sRGB gamut 内；页面用 `src/theme/oklch.ts` 复核并夹回 gamut。
- 页面不得写死色值；`src/styles/tokens.css` 是唯一来源，`scripts/check-colors.mjs` 在构建时检查。
- 跟随系统开启时宿主在系统强调色变化后广播；关闭时保留用户颜色。
- 外观模式为 `system` 时宿主读取 `AppsUseLightTheme` 并每 5 秒轮询；`mode` 是换算后的实际外观，页面据此切换 `data-mode`。

## 7. 存储与数据兼容

```
%USERPROFILE%\.souffle\
  sessions\
    index.json                       # 会话索引
    <workspace-group>\<id>\conversation.jsonl
    <workspace-group>\<id>\state.json        # 父会话 / 窗口轮数 / 上下文水位 / 摘要覆盖轮次（summaryCoveredTurns）
    <workspace-group>\<id>\summary.md
    <workspace-group>\<id>\diffs\<id>.json
    <workspace-group>\<id>\checkpoints\<id>\manifest.json  # 统一检查点：用户消息时间 + 改动前快照清单（原始字节在 files/）
    <workspace-group>\<id>\tool-results\<工具>-<时间>-<随机>.txt
    .deleted\<id>-<timestamp>\
    <workspace-group>\workspace.txt  # 分组对应的工作区全路径（重建索引用）
  memory.json                        # 全局长期记忆（所有会话共享）
  statistics.json
  scheduled-tasks.log
  ui-window.json
  attachments\                       # 聊天附件副本
```

- 会话按工作区分组存放：目录名是「可读前缀 + 路径哈希」（无工作区为 `_default`），避免同名目录冲突；会话一旦有消息，工作区固定，不会再搬动会话目录（只有还没有消息的草稿可以切换工作区，此时也尚无落盘文件）。定时任务改绑工作区时在新工作区另起会话，旧会话留在原分组转为普通会话。
- `index.json` 见方案 §5.3；字段只增不改。
- `conversation.jsonl` 行格式与旧文件相同（`Time/Role/Text/...`）。
- `SoufflePet.json` 新增 `UiAccentColor`、`UiAccentFollowSystem`、`UiSidebarCollapsed`、`UiLastSessionId`；迁移期的 `UiRenderer` 已在 M7 删除（旧配置里的该键会被忽略）。
- 不做旧数据迁移：不导入旧 `conversations.jsonl`，也不自动搬 `%AppData%\SoufflePet\sessions`；需要旧记录时手工拷贝到 `~/.souffle/sessions/<workspace-group>/<id>/`。
- 删除会话进回收站；索引损坏时按会话目录重建（工作区分组从 `workspace.txt` 还原）。
- 草稿会话只在内存里：`session.new` 不写索引、不建会话目录，首条用户消息落盘后才有目录与索引记录（见 §13-21）。
- `statistics.json`、`memory.json` 不迁移、不改字段。

## 8. 安全规则

1. 只监听 `localhost`；页面不提供任何 HTTP 读会话接口。
2. 方法白名单按域划分；未列出的方法直接 `unknown_method`。
3. 路径参数（附件/打开文件/工作区/模型/导入）在宿主 `Path.GetFullPath` 后校验：
   - 文件必须存在；
   - 目录必须存在；
   - `chat.file.open` 只允许当前会话已登记的附件、会话工作区内的文件，或本会话 `read_file` 气泡引用过的文件，并拒绝 `.exe/.bat/.ps1/.dll/.lnk` 等可执行/脚本扩展名；
   - `chat.workspace.open` 只允许打开 `WorkspacePaths` 中已登记的工作区目录或当前活动工作区（`ActiveWorkspacePath`）；
   - 模型导入只允许用户数据目录下的 `models`（`ModelsDirectory`）与用户选择的源目录；
   - 不暴露任意文件读取。
4. 本地图片只走 `/local-file?token=`；token 随机、短期、只登记已校验路径/内存字节。同一路径复用 token（12 小时），过期 token 按分钟级批量清理，避免长会话/重同步累积。
5. `chat.link.open` 只允许 `http/https`；`window.open`/外站导航由宿主 `NavigationStarted` 取消。Markdown 里的 `file:///` 链接不直接放行，页面转成本地路径后走 `chat.file.open`（同样受会话附件/工作区与扩展名限制）。
6. 生产关闭 DevTools；页面默认右键菜单在非输入框/可编辑区且无文本选区时禁用（输入框与复制选区仍可用）。CSP 由 `LocalFileServer` 对 `/app/*` 下发：
   `default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'self'; form-action 'none'`。
7. 页面不请求 CDN/网络字体/远程图片；所有依赖随包分发。
8. RPC 载荷上限 256 KB（超出走 `/state`）；单请求 30 s 超时（模型列表/MCP/导入 60 s）。**`chat.command.execute` 例外：不设超时**（`timeoutMs` 传 0）——`/compact` 要把整段历史总结一遍，宿主的摘要请求本身也不设超时，前端套 30 s 只会在压缩途中误报失败（还会因此不清空输入框，而宿主其实已经执行完）。取消交给 `/stop`，请求 token 仍绑定窗口生命周期。
9. 写请求（`session.*` 变更、`chat.*`、`settings.*` 保存）由宿主 `SemaphoreSlim(1,1)` 串行执行；只读列表/详情查询、`window.*` 与 `chat.command.execute` 即时执行（命令可能跑几分钟，占着写锁会让 `/stop`、`chat.send`、草稿同步全部排队）。请求 token 绑定主窗口生命周期，窗口关闭时取消在途 Core 操作并停止处理排队请求。
