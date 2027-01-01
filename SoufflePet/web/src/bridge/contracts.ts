// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

/**
 * React SPA 与宿主之间的 v2 契约：字段以此文件与宿主 Presentation/Web/Dto/Dto.cs 为准，
 * 方法 / 事件 / ChatOp 白名单由 scripts/check-contract.mjs（pnpm check:contract）校验。
 * 任何新增都必须是可选字段/新方法；语义变更必须升 protocolVersion。
 */

export type ChatMessageKind =
  | 'user'
  | 'assistant'
  | 'reasoning'
  | 'tool'
  | 'notice'
  | 'progress'
  | 'summary'
  | 'attachment'
  | 'plugin-ui'

export interface AttachmentDto {
  id: string
  name: string
  path: string
  isImage: boolean
  url?: string
  size?: number
}

export interface UsageDto {
  inputTokens: number
  outputTokens: number
  cachedInputTokens: number
  model?: string
  time?: string
}

export interface ChatModelDto {
  key: string
  provider: string
  name: string
  modelId: string
  /** 是否已在提供商模型清单中勾选支持推理强度；未勾选时请求不携带 reasoning_effort。 */
  supportsReasoning: boolean
}

export interface WorkspaceDto {
  path: string
  name: string
}

export type DiffLineKind = 'add' | 'del' | 'ctx'

export interface DiffLineDto {
  kind: DiffLineKind
  text: string
}

export interface DiffHunkDto {
  oldStart: number
  oldLines: number
  newStart: number
  newLines: number
  lines: DiffLineDto[]
}

export interface FileDiffDto {
  path: string
  added: number
  removed: number
  truncated?: boolean
  hunks: DiffHunkDto[]
}

/** 工具结果的引用（read_file）：气泡渲染成文件链接，点击用 chat.file.open 交给系统默认程序打开。 */
export interface ToolRefDto {
  path: string
  offset: number
  limit: number
  size: number
  contentHash: string
}

export interface ToolDetailDto {
  name: string
  args: string
  /** 工具结果正文；有 ref 时为空字符串（正文不进快照，气泡只渲染文件链接）。 */
  result: string
  /** 气泡标题的展示文案，如「运行命令 · npm test」；无时界面回退到工具名。 */
  label?: string
  /** 编辑工具产生的文件差异；有值时显示 diff 卡片。 */
  diffs?: FileDiffDto[]
  /** 结果正文的文件引用；有值时气泡作为文件链接打开原文件，不再回传正文。 */
  ref?: ToolRefDto
}

/** 插件 UI 组件树节点：宿主按 type 白名单渲染，只负责样式与回传操作结果。 */
export interface PluginUiNode {
  type: string
  text?: string
  tone?: string
  weight?: string
  field?: string
  value?: string
  placeholder?: string
  checked?: boolean
  options?: string[]
  actionId?: string
  disabled?: boolean
  gap?: number
  children?: PluginUiNode[]
  description?: string
  selected?: boolean
  icon?: string
}

export interface PluginUiView {
  title?: string | null
  description?: string | null
  content: PluginUiNode
  dismissible?: boolean
  /** 可选图标名；目前用于左侧导航栏页面插槽。 */
  icon?: string | null
  /** 可选宿主插槽：`composer.panel` 表示内联在输入卡上方，省略时作为消息流卡片展示。 */
  slot?: string | null
}

export interface PluginUiStateDto {
  uiId: string
  pluginId: string
  view: PluginUiView
}

/** 注册在宿主界面插槽里的常驻插件 UI 项。 */
export interface PluginUiSlotDto {
  entryId: string
  pluginId: string
  slot: string
  view: PluginUiView
  /** 插件内稳定的插槽项 id（sidebar.page 用它作为页面路由 id）。 */
  id?: string
  /** 会话级插槽所属会话 id；缺失表示全局插槽。 */
  sessionId?: string | null
}

export interface ChatMessageDto {
  id: string
  kind: ChatMessageKind
  text: string
  time: string
  expanded?: boolean
  pending?: boolean
  reasoningDone?: boolean
  tool?: ToolDetailDto
  usage?: UsageDto
  attachment?: AttachmentDto
  pluginUi?: PluginUiStateDto
  /** 展示文本背后的原始内容（系统/平台提醒）；与 text 不同时气泡可展开查看。 */
  rawText?: string
}

/** 推理强度三档：low=低、high=高、max=最高。 */
export type ReasoningEffortDto = 'low' | 'high' | 'max'

export interface ChatSnapshotDto {
  sessionId: string
  messages: ChatMessageDto[]
  draft: string
  attachments: AttachmentDto[]
  generating: boolean
  models: ChatModelDto[]
  selectedModelKey: string | null
  reasoningEffort: ReasoningEffortDto
  /** 未绑定工作区时为 null；宿主省略 null 字段，运行时可能收到 undefined，store 会归一为 null。 */
  workspace: WorkspaceDto | null
  workspaces: WorkspaceDto[]
  usage: UsageDto | null
  /** 上下文占用（请求 token 数与模型窗口）；没有可用模型时省略。 */
  contextUsage?: ContextUsageDto | null
  /** 本页之前还有更早的消息：界面滚动到顶部时用 session.history 继续加载。 */
  hasMoreMessages?: boolean
}

/** session.history 返回的一页更早历史；hasMore 表示往前还有内容。 */
export interface ChatHistoryPageDto {
  messages: ChatMessageDto[]
  hasMore: boolean
}

/** 上下文占用：一次请求发送的 token 数（服务端实测，或还没实测时的本地估算）与所用量模型的窗口大小。 */
export interface ContextUsageDto {
  /** 服务端最近一次响应报告的实际输入 token；还没有实测值（新会话 / 刚启动 / 刚压缩）时为 null 或省略。 */
  inputTokens?: number | null
  windowTokens: number
  /** 触发自动压缩的 token 数；界面按它变色，与后端同一口径。 */
  triggerTokens: number
  /** 界面显示口径：与当前这版请求对得上时就是实测值，否则是估算或锚定值；省略时回退到 inputTokens。 */
  tokens?: number | null
  /** 显示值是否来自服务端实测；false 或省略时界面给数字加 ≈。 */
  counted?: boolean
  /** 来源明细；刚启动、分项还没重建时省略。 */
  parts?: ContextPartDto[] | null
}

/** 上下文分项：某个来源占了多少 token，以及占用最多的几条明细。 */
export interface ContextPartDto {
  /** system / tools / skills / memory / chat / files / results / upstream */
  kind: string
  tokens: number
  items: ContextPartItemDto[]
}

/** 分项的一条明细（工具名、文件名、对话轮等）；count 是这一条合并的同类项数。 */
export interface ContextPartItemDto {
  name: string
  tag?: string | null
  tokens: number
  count?: number
}

export interface SessionSummaryDto {
  id: string
  title: string
  workspacePath?: string
  workspaceName?: string
  createdAt: string
  updatedAt: string
  messageCount: number
  lastUserText?: string
  modelKey?: string
  /** 该会话是否正在生成回复；宿主在生成开始/结束时推送 session.updated 刷新 */
  generating?: boolean
  /** 父会话 id；非空表示这是子代理会话，侧栏不列出，由父会话的面包屑进入 */
  parentSessionId?: string
  /** 正卡在提问或插件 UI 上等用户处理：子代理会话的提示不在当前页面，据此提醒 */
  waitingForUser?: boolean
  /** 定时任务 id：非空表示这是某个定时任务的独立会话，侧栏显示任务图标 */
  scheduledTaskId?: string
  /** 平台消息专用会话（宿主按固定标题识别），侧栏显示平台图标 */
  platformInbox?: boolean
}

export type ThemeMode = 'dark' | 'light'
/** 用户选择的外观偏好；system 表示跟随 Windows 应用主题 */
export type ThemeModePreference = ThemeMode | 'system'

export interface ThemeDto {
  /** 解析后的实际外观；modePreference 为 system 时由宿主换算 */
  mode: ThemeMode
  modePreference: ThemeModePreference
  accent: string
  accentL: number
  accentC: number
  accentH: number
  followSystem: boolean
  /** 壁纸类型：none 无背景 / image 静态图片 / video 动态视频 */
  backgroundType: 'none' | 'image' | 'video'
  /** 壁纸的本地访问地址（/local-file?token=…）；未设置或文件丢失时为 null */
  backgroundUrl: string | null
  /** 壁纸不透明度（0–1）：媒体层显示强度 */
  backgroundOpacity: number
  /** 壁纸背景模糊半径（px，0–40）：0 表示不模糊 */
  backgroundBlur: number
}

/** 壁纸库中的一张壁纸（backgrounds/ 下的文件）。 */
export interface BackgroundEntryDto {
  fileName: string
  type: 'image' | 'video'
  /** 可直接用于 <img>/<video> 的本地地址（/local-file?token=…） */
  url: string
  /** 是否为当前选用的壁纸 */
  active: boolean
}

export interface GlobalUsageDto {
  inputTokens: number
  outputTokens: number
  cachedInputTokens: number
  conversationCount: number
  pokeCount: number
  headPatCount: number
  runSeconds: number
}

export interface AppSnapshotDto {
  protocolVersion: 2
  window: 'app'
  route?: string
  pet: { name: string; initial: string }
  theme: ThemeDto
  usage: GlobalUsageDto
  sessions: SessionSummaryDto[]
  activeSessionId: string | null
  chat: ChatSnapshotDto | null
  /** 全部已知工作区（含没有会话的）；同样会被 WhenWritingNull 省略，读取时按空数组兜底 */
  workspaces: WorkspaceDto[]
  /** 插件注册到宿主界面插槽的常驻 UI 列表 */
  pluginUiSlots?: PluginUiSlotDto[]
}

/* ============================== 设置 DTO ============================== */

/** 人设面板：default* 由宿主按当前称呼生成，前端用来「恢复默认」。 */
export interface PersonaDto {
  petName: string
  systemPrompt: string
  defaultPetName: string
  defaultSystemPrompt: string
}

/** 长期记忆面板：条目按更新时间倒序；enabled=false 时只停止注入，不删除内容。 */
export interface MemoryDto {
  enabled: boolean
  path: string
  entries: MemoryEntryDto[]
}

export interface MemoryEntryDto {
  key: string
  value: string
  /** ISO 8601 时间戳。 */
  updatedAt: string
}

export interface ChatProviderModelDto {
  modelId: string
  name?: string
  isActive: boolean
  /** 上下文窗口长度（token）；0 或省略表示未设置，使用全局默认值。 */
  contextWindowTokens?: number
  /** 是否支持推理强度；勾选后对话请求才会发送 reasoning_effort。 */
  supportsReasoning?: boolean
}

export interface ProviderDto {
  name: string
  baseUrl: string
  apiKey: string
  models: ChatProviderModelDto[]
  /** 是否启用该提供商；禁用后其模型不会出现在模型选择器，也不会被会话使用。 */
  enabled: boolean
  /** 可选：重命名提供商时的旧名称（仅 saveProvider 入参）。 */
  previousName?: string
}

export interface McpServerDto {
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
  /** 认证方式：none=静态请求头/无认证，oauth=授权码 + PKCE（仅 http）。 */
  auth: 'none' | 'oauth'
  /** OAuth 客户端 id，留空则服务端动态注册。 */
  oauthClientId: string
  /** OAuth scope，空格分隔，留空按服务端下发。 */
  oauthScopes: string
  /** 可选：重命名服务器时的旧名称（仅 save 入参）。 */
  previousName?: string
}

export interface McpToolDto {
  name: string
  description: string
}

export interface SkillDto {
  name: string
  description: string
  source: string
  filePath: string
  enabled: boolean
  content?: string
}

export type ConfigFieldKind = 'text' | 'password' | 'multiline' | 'number' | 'boolean' | 'select' | 'list'

export interface ConfigFieldDto {
  key: string
  label: string
  description?: string
  kind: ConfigFieldKind
  options?: string[]
  /** select 选项的展示文案（值 → 显示文本）；省略时直接显示选项值。 */
  optionLabels?: Record<string, string>
  value: unknown
}

/** 通用设置页：字段列表 + 分组（分组只决定展示顺序，字段值在 fields[].value 里）。 */
export interface GeneralSettingsPayload {
  fields: ConfigFieldDto[]
  groups: { title: string; keys: string[] }[]
}

export interface DataExportResultDto {
  cancelled: boolean
  fileName?: string
}

export interface DataImportResultDto {
  cancelled: boolean
  restarting: boolean
}

export type PluginState = 'enabled' | 'disabled' | 'loading' | 'discovered' | 'failed'

export interface PluginDto {
  id: string
  name: string
  version: string
  author: string
  description: string
  builtIn: boolean
  directory: string
  state: PluginState
  error?: string
  toolNames: string[]
  failureCount: number
  hasConfig: boolean
}

export type TaskKind = 'once' | 'daily' | 'weekly' | 'monthly' | 'interval'

export interface TaskDto {
  id: string
  name: string
  content: string
  enabled: boolean
  kind: TaskKind
  onceDate?: string
  timeOfDay?: string
  weekdays: number[]
  dayOfMonth: number
  intervalMinutes: number
  completed: boolean
  nextRunAt?: string
  lastRunAt?: string
  /** 投递目标会话 id；为空表示使用任务独立会话 */
  sessionId?: string
  workspacePath?: string
  modelKey?: string
}

export interface TaskInputDto {
  id?: string
  name: string
  content: string
  enabled: boolean
  kind: TaskKind
  onceDate?: string
  timeOfDay?: string
  weekdays: number[]
  dayOfMonth: number
  intervalMinutes: number
  /** 投递目标会话 id；不传或空表示使用任务独立会话 */
  sessionId?: string
  workspacePath?: string
  modelKey?: string
}

export interface ScheduledTaskLogDto {
  text: string
  isError: boolean
}

export interface Live2DModelDto {
  name: string
  directory: string
  active: boolean
  gameExpression?: string
  musicExpression?: string
  watermarkPartId?: string
  valid: boolean
  error?: string
  iconUrl?: string
}

export interface WindowStateDto {
  visible: boolean
  maximized: boolean
  /** 窗口是否置顶（始终位于其他窗口之上）；由宿主持久化到 ui-window.json */
  alwaysOnTop: boolean
}

/** 命令的参数类型：none 无参数，model 由界面给出候选，text 为可选自由文本。 */
export type SlashCommandArgumentKind = 'none' | 'model' | 'text'

/** 一条命令的定义（由宿主 chat.command.list 提供，界面据此渲染菜单与预览）。 */
export interface SlashCommandDto {
  name: string
  /** 完整用法，含参数占位，例如「/model [模型名称/模型ID]」。 */
  usage: string
  summary: string
  description: string
  argumentKind: SlashCommandArgumentKind
  argumentLabel?: string
  aliases: string[]
}

/** 斜杠面板里的一条技能候选（由 chat.skill.list 提供，只含名称与描述）。 */
export interface SlashSkillDto {
  name: string
  description: string
}

/** 命令的执行结果；ok 为 false 时 message 是可直接展示的原因。 */
export interface SlashCommandResultDto {
  ok: boolean
  command: string
  message: string
  modelKey?: string
  /** 命令没做任何改动但不是错误（列出模型、无需压缩、用户取消）：按提示呈现，不按失败报错。 */
  skipped?: boolean
}

export interface ToastDto {
  level: 'info' | 'success' | 'error'
  text: string
}

/* ============================== 事件 / ops ============================== */

export type ChatOp =
  | { op: 'msg:add'; msg: ChatMessageDto }
  | {
      op: 'msg:insert'
      index: number
      msg: ChatMessageDto
      /** 插入后其前一条消息的 id；历史分页时用它定位插入点，找不到再回退到 index。 */
      beforeId?: string | null
    }
  | { op: 'msg:remove'; id: string }
  | { op: 'msg:text'; id: string; mode: 'append' | 'set'; text: string }
  | { op: 'msg:patch'; id: string; patch: Partial<ChatMessageDto> }
  | { op: 'turn'; generating: boolean }
  | { op: 'attachments'; attachments: AttachmentDto[] }
  | { op: 'workspace'; workspace: WorkspaceDto | null; workspaces: WorkspaceDto[] }
  | { op: 'models'; models: ChatModelDto[]; selectedModelKey: string | null }
  | { op: 'reasoning'; effort: ReasoningEffortDto }
  | { op: 'usage'; usage: UsageDto | null }
  | { op: 'context'; contextUsage: ContextUsageDto | null }
  | {
      op: 'session:reset'
      draft: string
      messages: ChatMessageDto[]
      usage: UsageDto | null
      contextUsage: ContextUsageDto | null
    }

/** chat.rewind 的结果：draft 回填输入框。 */
export interface SessionRewindDto {
  draft: string
  removedMessages: number
  removedTurns: number
  restoredFiles: number
  deletedFiles: number
  noFileChanges: boolean
  failures: string[]
  message: string
}

/** chat.command.arguments 的一条参数候选；由宿主按命令名统一给出。 */
export interface SlashArgumentDto {
  value: string
  label: string
  detail: string
  selected?: boolean
}

export type HostEventName =
  | 'chat.ops'
  | 'session.updated'
  | 'host.theme'
  | 'host.log'
  | 'window.state'
  | 'nav.goto'
  | 'toast'
  | 'plugin.ui'

export type WindowResizeEdge = 'l' | 'r' | 't' | 'b' | 'lt' | 'rt' | 'lb' | 'rb'