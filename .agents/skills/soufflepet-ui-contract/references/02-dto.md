# 核心 DTO

> 本文件是 SoufflePet React UI 桥接契约 v1 的一个分册；入口与索引见 [../SKILL.md](../SKILL.md)。
> 章节编号沿用原契约（§1–§13），跨分册引用保持稳定。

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
    result: string               // 工具结果正文；有 ref 时为空字符串（正文不进快照，气泡只渲染文件链接）
    label?: string               // 气泡标题，如「运行命令 · npm test」；无时回退到「调用工具：name」
    diffs?: FileDiffDto[]        // 编辑工具产生的文件差异；有值时气泡内显示 diff 卡片
    ref?: {                      // 结果正文所在文件的引用（read_file）：气泡渲染成文件链接
      path: string               //   点击用 chat.file.open 交给系统默认程序打开原生文件
      offset: number
      limit: number
      size: number
      contentHash: string        // 读取正文的 SHA-256 摘要，重读时据此判断内容是否被改动
    }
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
  // 回滚以消息 time 为边界：用户消息气泡直接传该时间，不再有 turnId 字段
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
  // 本页之前还有更早的消息：界面滚动到顶部时用 session.history 继续加载
  hasMoreMessages?: boolean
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
