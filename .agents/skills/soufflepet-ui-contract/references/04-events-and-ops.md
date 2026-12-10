# 事件与 ChatOp

> 本文件是 SoufflePet React UI 桥接契约 v1 的一个分册；入口与索引见 [../SKILL.md](../SKILL.md)。
> 章节编号沿用原契约（§1–§13），跨分册引用保持稳定。

### 5.2 事件

| 事件 | payload | 说明 |
| --- | --- | --- |
| `chat.ops` | `{sessionId,rev,ops:ChatOp[]}` | 当前会话增量；页面按 sessionId 存放 |
| `session.updated` | `{sessions:SessionSummaryDto[],activeId:string|null,rev}` | 新建/重命名/删除/排序/标题生成 |
| `host.theme` | `ThemeDto & {rev}` | 强调色/跟随系统变化 |
| `host.log` | `{level:'debug'|'info'|'warn'|'error',msg}` | `?debug=1` 浮层 |
| `window.state` | `{visible:boolean,maximized:boolean,alwaysOnTop:boolean,rev}` | 最大化/还原/显示、置顶切换 |
| `nav.goto` | `{route}` | 宿主让页面跳转（如旧菜单打开设置） |
| `toast` | `{level,text}` | 宿主主动提示 |

### 5.3 `ChatOp`

```ts
type ChatOp =
  | { op: 'msg:add'; msg: ChatMessageDto }
  | { op: 'msg:insert'; index: number; msg: ChatMessageDto; beforeId?: string | null }
  | { op: 'msg:remove'; id: string }
  | { op: 'msg:text'; id: string; mode: 'append' | 'set'; text: string }
  | { op: 'msg:patch'; id: string; patch: Partial<ChatMessageDto> }
  | { op: 'turn'; generating: boolean }
  | { op: 'attachments'; attachments: AttachmentDto[] }
  | { op: 'approval'; mode: ApprovalMode }
  | { op: 'workspace'; workspace: WorkspaceDto | null; workspaces: WorkspaceDto[] }
  | { op: 'models'; models: ChatModelDto[]; selectedModelKey: string | null }
  | { op: 'ask'; ask: AskStateDto | null }
  | { op: 'usage'; usage: UsageDto | null }
  | { op: 'context'; contextUsage: { inputTokens?: number | null; windowTokens: number; triggerTokens: number } | null }
  | { op: 'session:reset'; draft: string; messages: ChatMessageDto[]; usage: UsageDto | null; contextUsage: object | null }
```

约束：
- `msg:add` 永远追加到末尾；需要插到中间（审批/工具/文件卡片）用 `msg:insert`。
- `msg:insert` 的 `index` 是宿主完整消息列表的绝对下标。历史分页后前端只持有最新一页，必须优先按 `beforeId`（插入到该消息之前）定位；`beforeId` 缺失或不在本地时才回退到 `index`。
- `msg:text` 纯追加用 `append`，占位替换/中断/错误追加用 `set`。
- `msg:patch` 只允许 `expanded/pending/reasoningDone/tool/approval/usage/text?`；`text` 用 `msg:text` 更省。
- 同一 session 的 op 顺序即消息顺序；页面不得按索引定位消息，索引用 `id`。
- `session:reset` 表示整段会话被替换（回滚）：界面直接覆盖 `messages`、`draft`、`usage`、`contextUsage`，并清空本地分页状态（`hasMoreMessages=false`），不要再逐条增删。
- 事件按 sessionId 过滤；切会话时不丢其他会话已缓存的 op（页面按会话存）。
