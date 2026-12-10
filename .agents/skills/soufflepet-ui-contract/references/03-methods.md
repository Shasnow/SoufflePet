# 方法白名单

> 本文件是 SoufflePet React UI 桥接契约 v1 的一个分册；入口与索引见 [../SKILL.md](../SKILL.md)。
> 章节编号沿用原契约（§1–§13），跨分册引用保持稳定。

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
| `session.open` | `{sessionId}` | `ChatSnapshotDto`（切换会话时页面应调用它来同步宿主活动会话；已打开的会话不会重新读盘。**消息只下发最新一页（50 条）**，`hasMoreMessages` 为 true 时用 `session.history` 向前翻页） |
| `session.history` | `{sessionId,before?:string,limit?:number}` | `{messages:ChatMessageDto[],hasMore:boolean}`（`before` 是当前已加载的第一条消息 id，缺省取最新一页；`limit` 默认 50、范围 1–200；游标已不在内存时返回空页且 `hasMore=false`） |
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
| `chat.rollback` | `{sessionId?,checkpointId?,turnTime?}` | `SessionRollbackDto`：`{draft,removedMessages,removedTurns,restoredFiles,deletedFiles,noFileChanges,failures,message}`；按 `turnTime`（用户消息气泡菜单，ISO 8601）或 `checkpointId` 回滚，删对话与还原文件一起执行，回滚后的状态通过 `chat.ops` 的 `session:reset` 整体下发。回滚无法撤销。生成/压缩/排队中返回 `conflict`，找不到目标轮次返回 `not_found` |
| `chat.command.arguments` | `{sessionId?,command}` | `{suggestions:{value,label,detail,selected?}[]}`；参数阶段由宿主按命令名统一给出的候选（`/rollback` 为可回滚检查点，最近在前、最多 20 条），命令目录里任何 `argumentKind:'text'` 的命令都走这条链路，界面不写命令特例 |
| `chat.draft` | `{sessionId?,text}` | `null`（100 ms 防抖） |
| `chat.mention.search` | `{sessionId?,query}` | `{entries:{name,path,isDirectory}[]}`；`query` 形如 `tools/re` 先进入 `tools` 再按 `re` 过滤，文件夹优先、最多 50 条，`path` 相对工作区 |
| `chat.attach.pick` | `{sessionId?}` | `{attachments:AttachmentDto[]}` |
| `chat.attach.paste` | `{sessionId?}` | `{attachments:AttachmentDto[]}` |
| `chat.attach.begin` | `{sessionId?,name,size}` | `{uploadId}`；拖拽上传按 128 KB 分块，单文件 ≤20MB、总计 ≤40MB、单次 ≤20 个 |
| `chat.attach.chunk` | `{uploadId,data}` | `{size}`；`data` 为 base64，解码后 ≤128 KB（适配 256 KB 载荷上限） |
| `chat.attach.finish` | `{sessionId?,uploads:string[]}` | `{attachments:AttachmentDto[],added:number}`；宿主落盘到 `~/.souffle/attachments/<sessionId>` 后按普通附件登记 |
| `chat.attach.remove` | `{sessionId?,id}` | `{attachments:AttachmentDto[]}` |
| `chat.model.select` | `{sessionId?,key}` | `null` |
| `chat.command.list` | `{}` | `{commands:SlashCommandDto[]}`；命令目录（`{name,usage,summary,description,argumentKind:'none'\|'model'\|'approval'\|'text',argumentLabel?,aliases:string[]}`）。`text` 表示可选自由文本参数：界面选中该命令只补全到「/命令 」而不立即执行；命令定义由 Core 的 `SlashCommandCatalog` 提供 |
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
- 现有命令：`/model [模型名称/模型ID]`（支持模型名称、模型标识、`提供商/标识`、列表序号与模糊匹配，执行后立即作用于该会话后续对话）、`/approval [manual|full]`（仅桌面端）、`/stop`、`/compact`（把较早历史压缩成摘要、按窗口预算保留最近原文；接近上下文窗口触发线时也会自动触发，可用 `/stop` 中断）、`/rollback [序号/检查点ID]`（`argumentKind: 'text'`：Tab/回车先把命令补全为 `/rollback `，参数面板立即通过 `chat.command.arguments` 列出可回滚检查点；选中候选项只补全、再回车才执行，留空回车列出检查点。任何 `text` 命令都复用同一套宿主候选链路。把对话与文件一起回滚到某一轮提问之前，`rewind` / `checkpoint` 为别名，仅桌面端）、`/help`。新增命令只需在 `SoufflePet.Core/Chat/SlashCommands.cs` 的目录里追加一条定义与执行分支，界面与平台入口自动跟上；平台可用性由定义的 `AllowFromPlatform` 控制。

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
  sessionId?: string       // 投递目标会话；为空表示任务独立会话
  workspacePath?: string; modelKey?: string
}
interface TaskInputDto {
  id?: string; name: string; content: string; enabled: boolean
  kind: TaskDto['kind']; onceDate?: string
  timeOfDay?: string; weekdays: number[]; dayOfMonth: number
  intervalMinutes: number; sessionId?: string; workspacePath?: string; modelKey?: string
}
interface ScheduledTaskLogDto { text: string; isError: boolean }

interface Live2DModelDto {
  name: string; directory: string; active: boolean
  gameExpression?: string; musicExpression?: string; valid: boolean
  error?: string
}
```
