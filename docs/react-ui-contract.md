# React UI 桥接契约（v1，冻结）

> 状态：**已冻结**，实现以本文件为准。
> 上游方案：[react-ui-refactor-plan.md](react-ui-refactor-plan.md) v4；窗口/WebView 前置结论见历史存档 [webview-chat.md](webview-chat.md)。
> TypeScript 类型镜像：`SoufflePet/web/src/bridge/contracts.ts`；宿主实现：`SoufflePet/Services/Web/`。
> 变更规则：任何字段/方法/事件的新增都必须升 `protocolVersion`；v1 内只允许**新增可选字段**与**新增方法**，不允许改语义或删除。

## 1. 为什么有这一层

- 一个 WebView2 窗口承载全部业务界面（侧栏 + 对话 + 设置），宿主只保留一个原生桌宠窗口。
- 页面不直接读本地文件、不进 SQLite、不发网络请求；所有状态读写都经宿主白名单方法。
- 页面崩溃/刷新后可以只靠 `hello → snapshot` 恢复；增量事件带 `rev`，跳号即重同步。

## 2. 传输

### 2.1 页面 → 宿主

NativeWebView 注入全局函数 `invokeCSharpAction(string)`。页面发送：

```json
{ "v": 1, "id": 42, "type": "req", "method": "chat.send", "params": { "text": "你好" } }
```

- `id`：页面内单调递增整数；响应必须带回同 id。
- `method`：见 §5 白名单；未知方法返回 `unknown_method`。
- `params`：对象；无参数时省略或 `{}`。

### 2.2 宿主 → 页面

宿主调用：

```js
window.__bridge && window.__bridge.receive(<object>)
```

`<object>` 是以下三种之一：

```json
{ "v": 1, "id": 42, "ok": true, "result": null }
{ "v": 1, "id": 42, "ok": false, "error": { "code": "io_error", "message": "保存失败", "details": null } }
{ "v": 1, "type": "event", "name": "chat.ops", "rev": 1024, "payload": { "sessionId": "s1", "rev": 1024, "ops": [] } }
{ "v": 1, "type": "snapshot", "rev": 1024, "data": { "..." : "..." } }
```

- `event.rev` 是 v1 新增的顶层字段；`payload` 可以是对象/数组/标量/null，非对象 payload 也能排序。对象 payload 内仍保留 `rev` 以兼容 M0–M7 页面。
- `event-file` 的 `/state` 文件只装 `payload` 本体；页面用 envelope 上的 `rev` 分发。

### 2.3 握手与重同步

1. 页面加载完成 → `hello { protocolVersion: 1, route: "#/chat/s1" }`。
2. 宿主回 `snapshot`（含会话列表、活动会话、主题、全局用量）。`snapshot.rev` 是宿主当前全局 rev。
3. 之后宿主推 `event`；页面按 `name` 分发。
4. 页面发现 `event.rev`（兼容对象 payload 内的 `payload.rev`）不等于 `lastRev + 1`（允许同 rev 重发）→ 调 `app.resync`，宿主回新的 `snapshot`；期间事件继续排队。
5. 窗口隐藏时事件仍入队；显示时若积压超过 2 MB 或 rev 跨度 > 512，宿主直接发 `snapshot`。

### 2.4 合帧、分片与超大载荷

- 宿主对 `chat.ops` 做 40 ms 合帧（不是为省 IPC，而是少触发页面 Markdown 重解析）。
- 单条 `receive` 脚本超过 256 KB 时，宿主把 JSON 写入临时文件，经 `LocalFileServer /state?token=` 提供：
  - 先发 `{ "type": "snapshot-file", "rev": 1024, "url": "/state?token=..." }` 或 `{ "type": "event-file", "name": "chat.ops", "rev": 1024, "url": "..." }`；
  - 页面 `fetch(url)` 后按正常结构应用；
  - token 一次性、5 分钟过期、只允许本机同源读取。

## 3. 错误码

| code | 含义 | 页面建议 |
| --- | --- | --- |
| `invalid_argument` | 参数缺失/类型错误/校验失败 | 表单内联提示 |
| `not_found` | 会话/提供商/任务/文件不存在 | 刷新列表并 toast |
| `forbidden` | 路径不在允许范围，或拒绝打开可执行/脚本文件 | 说明性提示 |
| `conflict` | 同名、重复、正在生成等 | 内联提示 |
| `io_error` | 落盘/读文件失败 | toast + 保留表单 |
| `timeout` | 第三方请求超时（模型列表/MCP/导入） | 可重试 |
| `unsupported` | 当前环境不支持（如 WebView2 缺失） | 说明性提示 |
| `internal` | 未预期异常（宿主已记日志） | 通用错误 toast |

所有错误都不包含堆栈；`details` 只放可展示的附加信息。

## 4. 核心 DTO

字段名即 JSON 名；时间一律 ISO 8601（含偏移），页面负责本地化。

```ts
type ApprovalMode = 'manual' | 'full'
type ChatMessageKind =
  | 'user' | 'assistant' | 'reasoning' | 'tool'
  | 'notice' | 'summary' | 'attachment' | 'approval'

interface AttachmentDto {
  id: string            // 会话内稳定；拖放/粘贴/选择共用
  name: string
  path: string          // 绝对路径；空串表示尚未落盘的粘贴图片
  isImage: boolean
  url?: string          // /local-file?token=…；仅图片
  size?: number
}

interface UsageDto {
  inputTokens: number
  outputTokens: number
  cachedInputTokens: number
  model?: string        // provider/modelId
  time?: string         // ISO
}

interface ChatModelDto {
  key: string           // provider/modelId
  provider: string
  name: string
  modelId: string
}

interface WorkspaceDto { path: string; name: string }

interface AskOptionDto { text: string; description?: string }
interface AskQuestionDto { text: string; options: AskOptionDto[] }
interface AskStateDto { requestId: string; questions: AskQuestionDto[] }

interface DiffLineDto { kind: 'add' | 'del' | 'ctx'; text: string }
interface DiffHunkDto {
  oldStart: number
  oldLines: number
  newStart: number
  newLines: number
  lines: DiffLineDto[]
}
interface FileDiffDto {
  path: string
  added: number
  removed: number
  truncated?: boolean            // 文件过大或差异过长，只展示了一部分
  hunks: DiffHunkDto[]
}

interface ChatMessageDto {
  id: string
  kind: ChatMessageKind
  text: string
  time: string                  // ISO
  expanded?: boolean            // 思考/工具折叠态
  pending?: boolean             // 审批等待中
  reasoningDone?: boolean
  tool?: {
    name: string
    args: string
    result: string
    label?: string               // 气泡标题，如「运行命令 · npm test」；无时回退到「调用工具：name」
    diffs?: FileDiffDto[]        // 编辑工具产生的文件差异；有值时气泡内显示 diff 卡片
  }
  usage?: UsageDto
  attachment?: AttachmentDto
  approval?: {
    toolName: string
    detail: string
    pending: boolean
    outcome?: 'approved' | 'rejected' | 'cancelled'
  }
  rawText?: string               // display 文本背后的原始内容；与 text 不同时气泡可展开查看
}

interface ChatSnapshotDto {
  sessionId: string
  messages: ChatMessageDto[]
  draft: string
  attachments: AttachmentDto[]
  generating: boolean
  models: ChatModelDto[]
  selectedModelKey: string | null
  approvalMode: ApprovalMode
  workspace: WorkspaceDto | null
  workspaces: WorkspaceDto[]
  usage: UsageDto | null        // 本会话累计
  ask: AskStateDto | null
  // 上下文占用（服务端报告的实际输入 token 与模型窗口）；没有可用模型时省略
  contextUsage?: { inputTokens?: number | null; windowTokens: number; triggerTokens: number } | null
}

interface SessionSummaryDto {
  id: string
  title: string
  workspacePath?: string
  workspaceName?: string
  createdAt: string
  updatedAt: string
  messageCount: number
  lastUserText?: string
  modelKey?: string
  generating?: boolean
  parentSessionId?: string   // 非空表示子代理会话：侧栏不列出，从父会话子代理气泡进入
  scheduledTaskId?: string   // 非空表示定时任务的独立会话：侧栏标题前显示任务图标
  platformInbox?: boolean    // 平台消息专用会话（宿主按固定标题识别）：侧栏标题前显示平台图标
}

interface ThemeDto {
  mode: 'dark' | 'light'       // 解析后的实际外观；modePreference 为 system 时由宿主换算
  modePreference: 'dark' | 'light' | 'system'  // 用户选择的外观偏好
  accent: string                // #RRGGBB
  accentL: number
  accentC: number
  accentH: number
  followSystem: boolean
}

interface GlobalUsageDto {
  inputTokens: number
  outputTokens: number
  cachedInputTokens: number
  conversationCount: number
  pokeCount: number
  headPatCount: number
  runSeconds: number
}

interface AppSnapshotDto {
  protocolVersion: 1
  window: 'app'
  route?: string
  pet: { name: string; initial: string }
  theme: ThemeDto
  usage: GlobalUsageDto
  sessions: SessionSummaryDto[]
  activeSessionId: string | null
  chat: ChatSnapshotDto | null
  workspaces: WorkspaceDto[]
}
```

## 5. 方法与事件

### 5.1 方法白名单

#### 应用 / 导航

| 方法 | 参数 | 返回 |
| --- | --- | --- |
| `hello` | `{protocolVersion,route?}` | `snapshot`（宿主主动推送，不按 req 回包） |
| `app.resync` | `{}` | `snapshot`（宿主主动推送） |
| `nav.goto` | `{route}` | `null`（宿主也可主动推 `nav.goto` 事件） |

#### 会话

| 方法 | 参数 | 返回 |
| --- | --- | --- |
| `session.list` | `{}` | `SessionSummaryDto[]` |
| `session.new` | `{workspacePath?}` | `SessionSummaryDto`（草稿：不落盘、不进列表，首条消息后才出现在 `session.list`） |
| `session.open` | `{sessionId}` | `ChatSnapshotDto`（切换会话时页面应调用它来同步宿主活动会话；已打开的会话不会重新读盘） |
| `session.close` | `{sessionId}` | `null`（释放非活动会话的内存；历史留在磁盘，下次打开时重新加载。活动/生成中/有草稿的会话会返回 `conflict`） |
| `session.rename` | `{sessionId,title}` | `SessionSummaryDto` |
| `session.delete` | `{sessionId}` | `{sessions:SessionSummaryDto[],activeId:string|null}` |
| `session.search` | `{query}` | `SessionSummaryDto[]` |

#### 对话

除 `chat.workspace.pick` / `chat.workspace.rename` / `chat.link.open` 外，对话方法都接受可选 `sessionId`：**显式 `sessionId` 决定操作对象，省略时回退宿主活动会话（v1 向后兼容）**。多个会话可以同时生成，`chat.ops` 按 `sessionId` 分发。

| 方法 | 参数 | 返回 / 副作用 |
| --- | --- | --- |
| `chat.send` | `{sessionId?,text,attachmentIds?:string[]}` | `null`；事件 `chat.ops` |
| `chat.stop` | `{sessionId?}` | `null` |
| `chat.draft` | `{sessionId?,text}` | `null`（100 ms 防抖） |
| `chat.mention.search` | `{sessionId?,query}` | `{entries:{name,path,isDirectory}[]}`；`query` 形如 `tools/re` 先进入 `tools` 再按 `re` 过滤，文件夹优先、最多 50 条，`path` 相对工作区 |
| `chat.attach.pick` | `{sessionId?}` | `{attachments:AttachmentDto[]}` |
| `chat.attach.paste` | `{sessionId?}` | `{attachments:AttachmentDto[]}` |
| `chat.attach.begin` | `{sessionId?,name,size}` | `{uploadId}`；拖拽上传按 128 KB 分块，单文件 ≤20MB、总计 ≤40MB、单次 ≤20 个 |
| `chat.attach.chunk` | `{uploadId,data}` | `{size}`；`data` 为 base64，解码后 ≤128 KB（适配 256 KB 载荷上限） |
| `chat.attach.finish` | `{sessionId?,uploads:string[]}` | `{attachments:AttachmentDto[],added:number}`；宿主落盘到 `~/.souffle/attachments/<sessionId>` 后按普通附件登记 |
| `chat.attach.remove` | `{sessionId?,id}` | `{attachments:AttachmentDto[]}` |
| `chat.model.select` | `{sessionId?,key}` | `null` |
| `chat.command.list` | `{}` | `{commands:SlashCommandDto[]}`；命令目录（`{name,usage,summary,description,argumentKind:'none'\|'model'\|'approval',argumentLabel?,aliases:string[]}`），命令定义由 Core 的 `SlashCommandCatalog` 提供 |
| `chat.skill.list` | `{sessionId?}` | `{skills:SlashSkillDto[]}`；目标会话工作区里**已启用**的技能（`{name,description}`），按 `WorkspaceContext` 扫描，供斜杠面板的「技能」分组使用 |
| `chat.command.execute` | `{sessionId?,text}` | `SlashCommandResultDto`：`{ok,command,message,modelKey?,skipped?}`；`ok` 为 false 时 `message` 是可展示的原因；`skipped` 表示命令没做任何改动但也不是错误（列出模型、无需压缩、用户取消），界面按提示呈现而不是报错。命令结果会写进会话的通知气泡。**调用一律不设超时**（`/compact` 可能要跑几分钟）。**宿主不碰草稿**：界面在**提交命令的那一刻**就把输入框清空并同步 `chat.draft`（面板选中的候选与输入框草稿并不相等，例如草稿 `/hel` → 执行 `/help`，必须两端一致清空）；命令失败时界面若发现输入框还是空的就把命令文本填回去，方便改一下重试。长命令期间宿主不再清空草稿，用户输入的新内容不会被冲掉；从消息操作菜单 / 工具栏按钮执行（草稿是别的文字）时界面不清输入框 |
| `chat.approval.mode` | `{sessionId?,mode:'manual'|'full'}` | `null` |
| `chat.approval.decide` | `{sessionId?,messageId,approve:boolean}` | `null` |
| `chat.workspace.switch` | `{sessionId?,path}` | `{workspace:WorkspaceDto|null,workspaces:WorkspaceDto[]}`；仅草稿会话（`messages` 为空）允许，否则 `forbidden` |
| `chat.workspace.pick` | `{}` | `WorkspaceDto|null` |
| `chat.workspace.delete` | `{sessionId?,path,deleteSessions?:boolean}` | `{workspaces:WorkspaceDto[]}` 或 `{sessions:SessionSummaryDto[],activeId:string\|null}`（`deleteSessions` 为 true 时组内会话一并移入回收站） |
| `chat.workspace.rename` | `{path,name}` | `{workspaces:WorkspaceDto[]}`（仅改展示名，不改磁盘目录；`name` 为空则恢复目录名） |
| `chat.ask` | `{sessionId?,requestId,action:'prev'|'next'|'select'|'custom'|'submit'|'cancel',payload?}` | `null` |
| `chat.file.open` | `{sessionId?,path}` | `null`（仅存在文件；系统默认程序） |
| `chat.link.open` | `{url}` | `null`（仅 http/https） |
| `chat.workspace.open` | `{path}` | `null`（仅已登记工作区；资源管理器打开） |
| `chat.msg.expand` | `{sessionId?,messageId,expanded:boolean}` | `null` |

#### 命令

- 触发：输入框内容以 `/` 开头即弹出命令面板（`/` 本身列出全部命令与技能，`/model ` 列出该会话可用的模型）；输入框工具栏的「命令」按钮与消息气泡上的命令按钮（含平台消息通知气泡）可以**不经过输入框**直接唤起面板，执行时默认作用于该消息所属会话。
- 分组：面板顶部是内置命令，下面是技能；两组各自有「命令」「技能」标题与分隔线。技能来自 `chat.skill.list`（跟随会话工作区），按名称与描述模糊匹配；与内置命令/别名重名的技能不参与候选，避免斜杠入口无法区分。
- 匹配：命令名按「精确 > 前缀 > 包含 > 子序列」评分（`SlashCommandFuzzy`），参数按同样规则过滤，`↑↓` 移动、`Tab`/`Enter` 确认、`Esc` 关闭；面板顶部固定显示当前命令的用法与说明预览。命令名与参数的分界按 **Unicode 空白**（`char.IsWhiteSpace` 的字符集，含全角空格 U+3000 与 NBSP U+00A0）判定，宿主 `SlashCommandParser` 与界面 `parseSlashInput` 逐字同规则；参数阶段的初始高亮落在「当前值」（当前模型 / 当前审批模式）上，直接回车只会重新确认它。
- 技能：选中技能写入 `/技能名 ` 进入任务输入阶段（无参数候选，面板提示输入任务后回车）。回车时界面把「/技能名 任务」转成 `使用技能「技能名」：任务` 经 `chat.send` 发给模型，由模型按系统提示词调用 `read_skill` 读取正文后执行；技能正文不进入面板预览、也不由宿主提前注入。
- 执行：已知命令走 `chat.command.execute`（不进模型上下文，结果以通知气泡 + toast 呈现）。通知气泡只进会话内存、**不落盘**：页面刷新后仍在，会话关闭 / 空闲卸载或应用重启后不再出现。未知的 `/xxx` 仍然作为普通文本经 `chat.send` 发给模型。
- 副作用：`/model` 在切换当前会话模型的同时把 `ChatModelKey` 记为默认模型（新会话沿用）；`/approval` 写入全局 `ToolApproval`（不是会话局部状态），切换后当前及之后新开的会话都生效。
- 平台入口：插件上报的 `PlatformIncomingMessage.Content` 是**纯正文**（不含「[会话 id] 发送者：」这类前缀，也不含「@你」「引用消息」这类装饰——「@ 了你」与「引用」分别用 `MentionsSelf` / `Quote` 表达，宿主拼进 `<platform_message>` 的属性与通知气泡的展示行），所以正文以 `/` 开头的已知命令会走平台命令分支，不再转给模型。是否允许该发送者执行由平台插件决定（`IMessagePlatform.AllowsPlatformCommands(senderId)`，接口默认返回 false），管理员名单属于**插件自己的配置**，不在 `SoufflePet.json` 里；`/approval` 属于整机安全策略，平台侧一律拒绝；执行结果通过 `send_platform_message` 同款通道回执到原会话，被拒绝时也会在「平台消息」会话里留下通知气泡。
- 现有命令：`/model [模型名称/模型ID]`（支持模型名称、模型标识、`提供商/标识`、列表序号与模糊匹配，执行后立即作用于该会话后续对话）、`/approval [manual|full]`（仅桌面端）、`/stop`、`/compact`（把较早历史压缩成摘要、按窗口预算保留最近原文；接近上下文窗口触发线时也会自动触发，可用 `/stop` 中断）、`/help`。新增命令只需在 `SoufflePet.Core/Chat/SlashCommands.cs` 的目录里追加一条定义与执行分支，界面与平台入口自动跟上；平台可用性由定义的 `AllowFromPlatform` 控制。

#### 窗口

| 方法 | 参数 | 返回 |
| --- | --- | --- |
| `window.drag` | `{}` | `null` |
| `window.resize` | `{edge:'l'|'r'|'t'|'b'|'lt'|'rt'|'lb'|'rb'}` | `null` |
| `window.minimize` | `{}` | `null` |
| `window.maximize` | `{}` | `null`（切换最大化/还原） |
| `window.toggleTopmost` | `{}` | `WindowStateDto`（切换置顶，落盘并广播 `window.state`） |
| `window.close` | `{}` | `null`（隐藏，不退出） |
| `window.state` | `{}` | `{visible,maximized,alwaysOnTop}`；事件同名 |

#### 设置

| 方法 | 参数 | 返回 |
| --- | --- | --- |
| `settings.persona.get` | `{}` | `PersonaDto` |
| `settings.persona.save` | `{petName,systemPrompt}` | `PersonaDto`（落盘并刷新主窗口标题） |
| `settings.memory.get` | `{}` | `MemoryDto` |
| `settings.memory.setEnabled` | `{enabled}` | `MemoryDto` |
| `settings.memory.save` | `{key,value,previousKey?}` | `MemoryDto`（按 key 覆盖；带 previousKey 时改名并删除旧键） |
| `settings.memory.delete` | `{key}` | `MemoryDto`（幂等） |
| `settings.memory.clear` | `{}` | `MemoryDto` |
| `settings.llm.list` | `{}` | `{providers:ProviderDto[],enabledModels:ChatModelDto[],defaultKey:string|null}` |
| `settings.llm.saveProvider` | `{name,baseUrl,apiKey,models,previousName?}` | `ProviderDto` |
| `settings.llm.deleteProvider` | `{name}` | `{providers:ProviderDto[]}` |
| `settings.llm.fetchModels` | `{name,baseUrl,apiKey}` | `{modelIds:string[]}` |
| `settings.llm.setEnabled` | `{provider,modelId,enabled}` | `ProviderDto` |
| `settings.llm.setDefault` | `{key}` | `null` |
| `settings.mcp.list` | `{}` | `{servers:McpServerDto[],path:string,error?:string}` |
| `settings.mcp.save` | `McpServerDto`（可带 `previousName?`） | `{servers:McpServerDto[]}` |
| `settings.mcp.delete` | `{name}` | `{servers:McpServerDto[]}` |
| `settings.mcp.test` | `{server:McpServerDto}` | `{tools:McpToolDto[]}` |
| `settings.mcp.refreshTools` | `{name}` | `{tools:McpToolDto[]}` |
| `settings.skills.list` | `{}` | `{skills:SkillDto[],directories:string[]}` |
| `settings.skills.setEnabled` | `{name,enabled}` | `SkillDto` |
| `settings.skills.openFolder` | `{path}` | `null` |
| `settings.skills.detail` | `{name}` | `SkillDto`（含 `content`） |
| `settings.skills.delete` | `{name}` | `null`（仅允许删除扫描目录内的技能） |
| `settings.plugins.list` | `{}` | `{plugins:PluginDto[],installDir:string}` |
| `settings.plugins.setEnabled` | `{id,enabled}` | `PluginDto` |
| `settings.plugins.getConfigSchema` | `{id}` | `{fields:ConfigFieldDto[],config:object}` |
| `settings.plugins.saveConfig` | `{id,config:object}` | `PluginDto` |
| `settings.plugins.import` | `{}`（宿主开文件选择器） | `{success,message,pluginId?}` |
| `settings.tasks.list` | `{}` | `{tasks:TaskDto[],logs:ScheduledTaskLogDto[]}` |
| `settings.tasks.save` | `TaskInputDto` | `TaskDto` |
| `settings.tasks.delete` | `{id}` | `{tasks:TaskDto[]}` |
| `settings.tasks.setEnabled` | `{id,enabled}` | `TaskDto` |
| `settings.tasks.runNow` | `{id}` | `null` |
| `settings.tasks.nextRun` | `{id}` | `{nextRunAt:string|null}` |
| `settings.tasks.clearLogs` | `{}` | `null` |
| `settings.models.list` | `{}` | `{models:Live2DModelDto[],activeIndex:number}` |
| `settings.models.importFolder` | `{}`（宿主开目录选择器） | `{models:Live2DModelDto[],message:string}` |
| `settings.models.importArchive` | `{}`（宿主开文件选择器） | `{models:Live2DModelDto[],message:string}` |
| `settings.models.update` | `{index,watermarkPartId,gameExpression,musicExpression}` | `{models:Live2DModelDto[],activeIndex:number,message:string}` |
| `settings.models.remove` | `{index}` | `{models:Live2DModelDto[],activeIndex:number}` |
| `settings.models.setActive` | `{index}` | `null`（触发桌宠重载） |
| `settings.models.validate` | `{index}` | `{ok:boolean,message:string}` |
| `settings.appearance.get` | `{}` | `ThemeDto` |
| `settings.appearance.setAccent` | `{accent:'#RRGGBB'}` | `ThemeDto` |
| `settings.appearance.setFollowSystem` | `{enabled:boolean}` | `ThemeDto` |
| `settings.appearance.setMode` | `{mode:'dark'\|'light'\|'system'}` | `ThemeDto`；system 读取 Windows 应用主题 |
| `settings.appearance.reset` | `{}` | `ThemeDto` |
| `settings.appearance.preview` | `{accent}` | `ThemeDto`（不落盘，仅宿主广播） |
| `settings.appearance.setSidebarCollapsed` | `{collapsed:boolean}` | `null` |

设置 DTO（字段与现有模型一致）：

```ts
interface PersonaDto {
  petName: string
  systemPrompt: string
  /** 宿主默认称呼，前端用于恢复默认。 */
  defaultPetName: string
  /** 按当前称呼生成的默认人设提示词。 */
  defaultSystemPrompt: string
}

interface MemoryDto {
  enabled: boolean
  /** memory.json 的绝对路径，仅用于界面展示。 */
  path: string
  entries: MemoryEntryDto[]
}

interface MemoryEntryDto {
  key: string
  value: string
  /** ISO 8601 时间戳；列表按它倒序。 */
  updatedAt: string
}

interface ChatProviderModelDto { modelId: string; name?: string; isActive: boolean; contextWindowTokens?: number }
interface ProviderDto { name: string; baseUrl: string; apiKey: string; models: ChatProviderModelDto[] }

interface McpServerDto {
  name: string
  enabled: boolean
  transport: 'stdio' | 'http'
  command: string
  arguments: string[]
  workingDirectory: string
  environment: Record<string, string>
  url: string
  headers: Record<string, string>
  timeoutSeconds: number
}
interface McpToolDto { name: string; description: string }

interface SkillDto {
  name: string; description: string; source: string; filePath: string
  enabled: boolean; content?: string
}

interface ConfigFieldDto {
  key: string; label: string; description?: string
  kind: 'text' | 'multiline' | 'number' | 'boolean' | 'select' | 'list'
  options?: string[]; value: unknown
}
interface PluginDto {
  id: string; name: string; version: string; author: string
  description: string; builtIn: boolean; directory: string
  state: 'enabled' | 'disabled' | 'loading' | 'discovered' | 'failed'
  error?: string; toolNames: string[]; failureCount: number
  hasConfig: boolean
}

interface TaskDto {
  id: string; name: string; content: string; enabled: boolean
  kind: 'once' | 'daily' | 'weekly' | 'monthly' | 'interval'
  onceDate?: string; timeOfDay?: string   // timeOfDay 由单次 / 每日 / 每周 / 每月共用
  weekdays: number[]      // 0=Sunday … 6=Saturday
  dayOfMonth: number      // 1-31，仅 monthly 使用
  intervalMinutes: number
  completed: boolean; nextRunAt?: string; lastRunAt?: string
  workspacePath?: string; modelKey?: string
}
interface TaskInputDto {
  id?: string; name: string; content: string; enabled: boolean
  kind: TaskDto['kind']; onceDate?: string
  timeOfDay?: string; weekdays: number[]; dayOfMonth: number
  intervalMinutes: number; workspacePath?: string; modelKey?: string
}
interface ScheduledTaskLogDto { text: string; isError: boolean }

interface Live2DModelDto {
  name: string; directory: string; active: boolean
  gameExpression?: string; musicExpression?: string; valid: boolean
  error?: string
}
```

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
  | { op: 'msg:insert'; index: number; msg: ChatMessageDto }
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
```

约束：
- `msg:add` 永远追加到末尾；需要插到中间（审批/工具/文件卡片）用 `msg:insert`。
- `msg:text` 纯追加用 `append`，占位替换/中断/错误追加用 `set`。
- `msg:patch` 只允许 `expanded/pending/reasoningDone/tool/approval/usage/text?`；`text` 用 `msg:text` 更省。
- 同一 session 的 op 顺序即消息顺序；页面不得按索引定位消息，索引用 `id`。
- 事件按 sessionId 过滤；切会话时不丢其他会话已缓存的 op（页面按会话存）。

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
    <workspace-group>\<id>\state.json        # 父会话 / 窗口轮数 / 上下文水位
    <workspace-group>\<id>\summary.md
    <workspace-group>\<id>\diffs\<id>.json
    <workspace-group>\<id>\checkpoints\<id>\manifest.json  # 每轮改动文件前的快照清单（原始字节在 files/）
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
   - `chat.file.open` 只允许当前会话已登记的附件或会话工作区内的文件，并拒绝 `.exe/.bat/.ps1/.dll/.lnk` 等可执行/脚本扩展名；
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
28. 写文件改为「同目录临时文件 + `File.Replace`」原子替换；不再单独维护 `backups/`，改由每轮对话的检查点（`checkpoints/`，保留最近 50 个）支持整轮或单文件回滚。
29. 上下文压缩成功后会话自己再插一条 `summary` 气泡：`text` 是模型写出的摘要正文（Markdown，界面按正文渲染，不是对话正文），`expanded` 默认 true 可折叠，标题固定为「上下文摘要」。它与通知气泡一样只进内存、不落盘（摘要本体另外写进 `summary.md`，重启后挂回请求历史）。顺序为「正在压缩上下文…」→ `summary` → 命令结果气泡；命令结果气泡里的 `已压缩上下文：保留最近 N 轮原文…` 仍由 `/compact` 自己给。
30. 文件搜索拆成 `grep`（.NET 正则搜内容）与 `glob`（按 glob 找文件）两个工具：`grep` 跳过隐藏项与 `.git` / `node_modules` 等目录，`glob` 包含隐藏文件但默认跳过同样的目录（`includeIgnored` 可打开），两者都支持 `{a,b}` 花括号；都不设扫描文件数上限、但响应取消（`/stop` 能中断扫描）；命中超出返回上限时把完整结果写到会话目录 `tool-results/`（不设体积上限）并回报路径，切换工作区时随之搬迁。