// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

/**
 * 前端独立开发用的 mock 宿主：实现 .agents/skills/soufflepet-ui-contract 的 v1 方法与事件。
 * 只在页面里运行，不写入任何宿主持久化数据；生产包体积很小，只有无宿主时才启用。
 */

import type {
  AppSnapshotDto,
  BackgroundEntryDto,
  ChatModelDto,
  ChatOp,
  ChatSnapshotDto,
  ConfigFieldDto,
  ContextPartDto,
  GeneralSettingsPayload,
  Live2DModelDto,
  McpServerDto,
  McpToolDto,
  MemoryDto,
  MemoryEntryDto,
  PersonaDto,
  PluginDto,
  PluginUiSlotDto,
  ProviderDto,
  ReasoningEffortDto,
  ScheduledTaskLogDto,
  SessionSummaryDto,
  SkillDto,
  SlashCommandDto,
  TaskDto,
  TaskInputDto,
  ThemeDto,
  UsageDto,
  WindowStateDto,
  WorkspaceDto,
} from './contracts'
import type { IncomingEnvelope, RequestEnvelope } from './protocol'
import { DEFAULT_ACCENT } from '@/theme/presets'
import { oklchToHex } from '@/theme/oklch'

type Emit = (envelope: IncomingEnvelope) => void

function iso(minutesAgo = 0): string {
  return new Date(Date.now() - minutesAgo * 60_000).toISOString()
}

function timeLabel(minutesAgo = 0): string {
  return iso(minutesAgo)
}

/** mock 宿主的上下文分项：按固定比例拆开，让水位弹层有内容可看（真实分项由宿主组装请求时统计）。 */
function contextParts(total: number): ContextPartDto[] {
  const share = (ratio: number) => Math.round(total * ratio)
  return [
    {
      kind: 'system',
      tokens: share(0.46),
      items: [
        { name: '人设', tokens: share(0.24) },
        { name: '技能清单', tokens: share(0.1) },
        { name: 'AGENTS.md', tokens: share(0.06) },
        { name: '工作区', tokens: share(0.06) },
      ],
    },
    {
      kind: 'tools',
      tokens: share(0.24),
      items: [
        { name: 'read_file', tokens: share(0.08) },
        { name: 'pwsh', tokens: share(0.06) },
      ],
    },
    {
      kind: 'chat',
      tokens: share(0.3),
      items: [
        { name: 'turn 1', tokens: share(0.2) },
        { name: 'turn 2', tokens: share(0.1) },
      ],
    },
  ]
}

const WORKSPACE: WorkspaceDto = { path: 'D:/20114/CSharp/SoufflePet', name: 'SoufflePet' }
const NOTES_WORKSPACE: WorkspaceDto = { path: 'D:/notes', name: 'notes' }

const MODELS: ChatModelDto[] = [
  {
    key: 'deepseek/deepseek-chat',
    provider: 'deepseek',
    name: 'DeepSeek Chat',
    modelId: 'deepseek-chat',
    supportsReasoning: false,
  },
  {
    key: 'deepseek/deepseek-reasoner',
    provider: 'deepseek',
    name: 'DeepSeek Reasoner',
    modelId: 'deepseek-reasoner',
    supportsReasoning: true,
  },
  {
    key: 'openai/gpt-4.1',
    provider: 'openai',
    name: 'GPT-4.1',
    modelId: 'gpt-4.1',
    supportsReasoning: false,
  },
]

const SLASH_COMMANDS: SlashCommandDto[] = [
  {
    name: 'model',
    usage: '/model [模型名称/模型ID]',
    summary: '切换当前会话使用的对话模型',
    description: '切换当前会话使用的对话模型：可以填模型名称、模型标识或序号；不带参数时列出全部可用模型。',
    argumentKind: 'model',
    argumentLabel: '模型名称/模型ID',
    aliases: ['m', 'models'],
  },
  {
    name: 'compact',
    usage: '/compact',
    summary: '压缩当前会话的上下文',
    description:
      '把较早的对话总结成摘要、只保留窗口预算内的最近原文，释放上下文窗口；接近窗口上限时会自动压缩。',
    argumentKind: 'none',
    aliases: ['compress'],
  },
  {
    name: 'stop',
    usage: '/stop',
    summary: '停止当前正在生成的回复',
    description: '停止当前会话正在生成的回复，已输出的内容会保留。',
    argumentKind: 'none',
    aliases: ['cancel'],
  },
  {
    name: 'clear',
    usage: '/clear',
    summary: '清空当前会话的上下文',
    description:
      '清空当前会话的模型上下文与压缩摘要，让后续对话从空白开始；聊天记录、会话、工作区与文件都保留。',
    argumentKind: 'none',
    aliases: [],
  },
  {
    name: 'rewind',
    usage: '/rewind [序号/检查点ID]',
    summary: '回滚对话与文件到某一轮之前',
    description:
      '把对话与工作区文件一起回滚到某一轮提问之前；不带参数时列出带编号的检查点。',
    argumentKind: 'text',
    argumentLabel: '序号/检查点ID',
    aliases: ['rollback', 'checkpoint'],
  },
  {
    name: 'help',
    usage: '/help',
    summary: '列出全部命令',
    description: '列出全部命令与用法。',
    argumentKind: 'none',
    aliases: ['?'],
  },
]

interface MockCommandResult {
  ok: boolean
  message: string
  modelKey?: string
  skipped?: boolean
  /** 命令自己插的气泡（目前只有 /compact 的摘要气泡）：排在命令结果气泡之前，与宿主顺序一致。 */
  summaryText?: string
  ops?: ChatOp[]
}

/** mock 宿主里的命令执行：语义与宿主一致，错误信息可直接展示。 */
function executeMockCommand(
  command: SlashCommandDto,
  argument: string,
  chat: ChatSnapshotDto,
): MockCommandResult {
  if (command.name === 'help') {
    return {
      ok: true,
      message: SLASH_COMMANDS.map((item) => `${item.usage} · ${item.summary}`).join('\n'),
    }
  }

  if (command.name === 'model') {
    if (!argument) {
      const listing = MODELS.map(
        (model, index) => `  ${index + 1}. ${model.name}（${model.provider} · ${model.modelId}）`,
      ).join('\n')
      return {
        ok: false,
        skipped: true,
        message: `当前模型：${chat.selectedModelKey ?? '未选择'}。\n可用模型：\n${listing}`,
      }
    }

    const query = argument.toLowerCase()
    const model =
      MODELS.find((item) => item.name.toLowerCase() === query) ??
      MODELS.find((item) => item.modelId.toLowerCase() === query) ??
      MODELS.find((item) => `${item.provider}/${item.modelId}`.toLowerCase() === query) ??
      MODELS.find(
        (item) => item.name.toLowerCase().includes(query) || item.modelId.toLowerCase().includes(query),
      )
    if (!model) {
      return { ok: false, message: `没有匹配「${argument}」的模型，输入 /model 查看当前可用模型。` }
    }

    chat.selectedModelKey = model.key
    return {
      ok: true,
      message: `已切换模型：${model.name}，本会话立即生效，并记为默认模型（新会话沿用）。`,
      modelKey: model.key,
      ops: [{ op: 'models', models: MODELS, selectedModelKey: model.key }],
    }
  }

  if (command.name === 'compact') {
    const windowTokens = chat.contextUsage?.windowTokens ?? 128 * 1024
    const triggerTokens = chat.contextUsage?.triggerTokens ?? Math.ceil(windowTokens * 0.9) - 4096
    const contextUsage = {
      inputTokens: null,
      windowTokens,
      triggerTokens,
      tokens: 2400,
      counted: false,
      parts: contextParts(2400),
    }
    chat.contextUsage = contextUsage
    return {
      ok: true,
      message: '已压缩上下文：保留最近 3 轮原文（约 1.2K token），摘要 96 字。',
      // 与宿主一致：压缩成功后会话自己再插一条摘要气泡（正文是 Markdown，默认展开）
      summaryText: [
        '## 已折叠的对话',
        '',
        '- 用户在确认上下文压缩的保留预算与触发线',
        '- 已确认默认窗口 128K、保留预算取窗口的 10%',
        '',
        '**下一步**：继续打磨压缩后的界面提示。',
      ].join('\n'),
      ops: [{ op: 'context', contextUsage }],
    }
  }

  if (command.name === 'clear') {
    // 与宿主一致：消息、会话、文件都保留，只把模型上下文与摘要清空（这里体现为水位复位）
    const contextUsage = chat.contextUsage
      ? { ...chat.contextUsage, inputTokens: null, tokens: 0, counted: false, parts: [] }
      : null
    chat.contextUsage = contextUsage
    return {
      ok: true,
      message: '已清空当前会话上下文：模型不再记得此前对话，聊天记录与文件保持不变。',
      ops: [{ op: 'context', contextUsage }],
    }
  }

  if (command.name === 'rewind') {
    // mock 宿主没有真实文件系统与检查点：命令面板里只给出可用入口与用法
    return argument
      ? { ok: false, message: `没有「${argument}」这个检查点，输入 /rewind 查看可用编号。` }
      : { ok: false, skipped: true, message: '当前会话还没有检查点（mock 宿主支持消息气泡上的回滚）。' }
  }

  return { ok: true, message: `${command.summary}。` }
}

const USAGE_SESSION: UsageDto = {
  inputTokens: 12_480,
  outputTokens: 620,
  cachedInputTokens: 12_300,
  model: 'deepseek/deepseek-chat',
  time: iso(8),
}

const RICH_TEXT = [
  '### 整理结果',
  '',
  '| 日期 | 输入 | 缓存命中 | 输出 |',
  '| --- | ---: | ---: | ---: |',
  '| 11-03 | 12,480 | 12,300 | 640 |',
  '| 11-04 | 15,020 | 14,880 | 720 |',
  '',
  '缓存命中率 = 缓存读取 / 输入 token：',
  '',
  '$$\\text{hit} = \\frac{12{,}300}{12{,}480} \\approx 98.6\\%$$',
  '',
  '> 命中率只统计输入侧；输出 token 不计入分母。',
  '',
  '```ts',
  'const hit = cachedInput / inputTokens',
  'const percent = `${(hit * 100).toFixed(1)}%`',
  '```',
  '',
  '- 输入包含缓存读取与未缓存两部分',
  '- 表格列宽可以横向滚动',
  '- 代码块会按需加载高亮',
  '',
  '需要的话我也可以把它导出成 CSV。',
].join('\n')

const STREAM_REPLY = [
  '收到，我先给你一个可以直接用的版本：',
  '',
  '1. 把表格按日期排序；',
  '2. 用 `cached / input` 计算命中率；',
  '3. 输出前保留一位小数。',
  '',
  '```ts',
  'const rate = cached / Math.max(input, 1)',
  '```',
  '',
  '如果你希望我把结果也写进 `notes.md`，告诉我路径即可。',
].join('\n')

interface MockSessionData {
  summary: SessionSummaryDto
  chat: ChatSnapshotDto
}

export interface MockHost {
  send: (envelope: RequestEnvelope, emit: Emit) => void
  dispose: () => void
}

type MockSlotMode = 'fast' | 'safe'

function mockPluginSlot(mode: MockSlotMode): PluginUiSlotDto {
  const fast = mode === 'fast'
  return {
    entryId: 'demo:composer.leading:mode',
    pluginId: 'demo',
    slot: 'composer.leading',
    view: {
      title: null,
      dismissible: false,
      content: {
        type: 'popover',
        text: fast ? '快速模式' : '安全模式',
        icon: fast ? 'zap' : 'shield-check',
        children: [
          { type: 'text', text: '示例模式', tone: 'muted', weight: 'semibold' },
          {
            type: 'button',
            actionId: 'fast',
            text: '快速模式',
            description: '直接执行，不弹出确认',
            selected: fast,
            icon: 'zap',
          },
          {
            type: 'button',
            actionId: 'safe',
            text: '安全模式',
            description: '执行前展示插件确认界面',
            selected: !fast,
            icon: 'shield-check',
          },
        ],
      },
    },
  }
}

function mockPageSlot(pings = 0): PluginUiSlotDto {
  return {
    entryId: 'demo:sidebar.page:overview',
    pluginId: 'demo',
    slot: 'sidebar.page',
    id: 'overview',
    view: {
      title: '示例页面',
      description: '插件通过 sidebar.page 插槽注册的页面，操作结果走通用 plugin.ui.action。',
      icon: 'zap',
      dismissible: false,
      content: {
        type: 'stack',
        gap: 8,
        children: [
          {
            type: 'text',
            text: pings > 0 ? `已触发 ${pings} 次刷新` : '这是一个插件提供的示例页面。',
            weight: 'semibold',
          },
          { type: 'text', text: '页面主体与对话卡片共用同一套声明式组件。', tone: 'muted' },
          { type: 'button', actionId: 'refresh', text: '刷新内容', tone: 'primary' },
        ],
      },
    },
  }
}

export interface MockHostOptions {
  scenario?: string | null
  /** 初始外观；截图/调试时可通过 ?mode=light 打开浅色 */
  mode?: 'dark' | 'light'
  modePreference?: 'dark' | 'light' | 'system'
}

/** 通用设置页的 mock 字段（值与宿主默认一致），供 ?mock=1 预览。 */
type GeneralFieldSpec = Omit<ConfigFieldDto, 'value'>

const GENERAL_FIELDS: GeneralFieldSpec[] = [
  { key: 'TimeAwarenessEnabled', label: '时间感知', description: '每轮把当前本地时间附加到用户消息末尾。', kind: 'boolean' },
  { key: 'DefaultContextWindowTokens', label: '默认上下文窗口 (token)', description: '模型未单独设置时使用；范围 65536–2000000。', kind: 'number' },
  { key: 'ContextCompactionTriggerPercent', label: '上下文压缩触发阈值 (%)', description: '上下文占用达到窗口的该百分比时自动压缩历史；范围 10–95。', kind: 'number' },
  { key: 'MaxToolRounds', label: '最大工具调用轮数', description: '单轮对话里模型最多连续调用工具的轮数；范围 1–1000。', kind: 'number' },
  { key: 'MaxSubagentDepth', label: '子代理最大嵌套深度', description: '超过此深度将拒绝创建子代理。', kind: 'number' },
  { key: 'HistoryKeepTurns', label: '历史保留轮数', description: '压缩失败时最多保留的最近轮数。', kind: 'number' },
]

const GENERAL_GROUPS: { title: string; keys: string[] }[] = [
  {
    title: '对话与 AI',
    keys: ['TimeAwarenessEnabled', 'MaxToolRounds', 'DefaultContextWindowTokens', 'ContextCompactionTriggerPercent', 'MaxSubagentDepth', 'HistoryKeepTurns'],
  },
]

export function createMockHost(options: MockHostOptions = {}): MockHost {
  const scenario = options.scenario ?? ''
  let emit: Emit = () => undefined
  let rev = 1024
  let activeId: string | null = 's-welcome'
  let maximized = false
  let alwaysOnTop = false
  const initialMode = options.mode ?? 'dark'
  let theme: ThemeDto = {
    mode: initialMode,
    modePreference: options.modePreference ?? initialMode,
    accent: oklchToHex(DEFAULT_ACCENT),
    accentL: DEFAULT_ACCENT.l,
    accentC: DEFAULT_ACCENT.c,
    accentH: DEFAULT_ACCENT.h,
    followSystem: false,
    backgroundType: 'none',
    backgroundUrl: null,
    backgroundOpacity: 0.55,
    backgroundBlur: 0,
  }
  // mock 的壁纸库：只存占位地址，够验证外观面板的列表/切换/删除分支
  const backgroundLibrary: BackgroundEntryDto[] = []
  let backgroundSeq = 1
  const DEFAULT_PERSONA_PROMPT =
    '你是「舒芙蕾」，一个性格活泼、温柔、有点黏人的女孩，住在用户的电脑桌面上。' +
    '请用简短、口语化的中文回复，一般不超过三句话。不要使用颜文字或emoji。'
  let persona: PersonaDto = {
    petName: '舒芙蕾',
    systemPrompt: DEFAULT_PERSONA_PROMPT,
    defaultPetName: '舒芙蕾',
    defaultSystemPrompt: DEFAULT_PERSONA_PROMPT,
  }
  let memoryEnabled = true
  let memoryEntries: MemoryEntryDto[] = [
    { key: '用户称呼', value: '老板', updatedAt: iso(60 * 24 * 3) },
    { key: '常用工作区', value: 'D:/20114/CSharp/SoufflePet', updatedAt: iso(60 * 5) },
  ]

  function memoryDto(): MemoryDto {
    return {
      enabled: memoryEnabled,
      path: 'C:/Users/20114/.souffle/memory.json',
      entries: [...memoryEntries].sort((a, b) => b.updatedAt.localeCompare(a.updatedAt)),
    }
  }

  let generalValues: Record<string, unknown> = {
    TimeAwarenessEnabled: true,
    MaxToolRounds: 100,
    DefaultContextWindowTokens: 131072,
    ContextCompactionTriggerPercent: 80,
    MaxSubagentDepth: 2,
    HistoryKeepTurns: 30,
  }

  let mockSlotMode: MockSlotMode = 'fast'
  let mockPagePings = 0
  let pluginUiSlots: PluginUiSlotDto[] = [mockPluginSlot(mockSlotMode), mockPageSlot()]

  function generalPayload(): GeneralSettingsPayload {
    return {
      fields: GENERAL_FIELDS.map((field) => ({ ...field, value: generalValues[field.key] })),
      groups: GENERAL_GROUPS.map((group) => ({ title: group.title, keys: [...group.keys] })),
    }
  }

  const providers: ProviderDto[] = [
    {
      name: 'deepseek',
      baseUrl: 'https://api.deepseek.com',
      apiKey: 'sk-mock',
      enabled: true,
      models: [
        { modelId: 'deepseek-chat', name: 'DeepSeek Chat', isActive: true, contextWindowTokens: 0, supportsReasoning: false },
        { modelId: 'deepseek-reasoner', name: 'DeepSeek Reasoner', isActive: true, contextWindowTokens: 0, supportsReasoning: true },
        // 长标识用于验证设置页模型清单的换行显示
        { modelId: 'deepseek-ai/DeepSeek-V3.2-Exp', isActive: false, contextWindowTokens: 0, supportsReasoning: false },
      ],
    },
    {
      name: 'openai',
      baseUrl: 'https://api.openai.com/v1',
      apiKey: 'sk-mock',
      enabled: true,
      models: [{ modelId: 'gpt-4.1', name: 'GPT-4.1', isActive: true, contextWindowTokens: 0, supportsReasoning: false }],
    },
  ]

  let mcpServers: McpServerDto[] = [
    {
      name: 'filesystem',
      enabled: true,
      transport: 'stdio',
      command: 'npx',
      arguments: ['-y', '@modelcontextprotocol/server-filesystem', 'D:/20114'],
      workingDirectory: '',
      environment: {},
      url: '',
      headers: {},
      timeoutSeconds: 30,
      auth: 'none',
      oauthClientId: '',
      oauthScopes: '',
    },
  ]

  const skills: SkillDto[] = [
    {
      name: 'code-review',
      description: '按清单审查改动，优先看边界与失败路径',
      source: '家目录',
      filePath: 'C:/Users/20114/.souffle/skills/code-review/SKILL.md',
      enabled: true,
    },
    {
      name: 'table-export',
      description: '把对话里的表格导出为 Markdown / CSV',
      source: '工作区',
      filePath: 'D:/20114/CSharp/SoufflePet/.agents/skills/table-export/SKILL.md',
      enabled: true,
    },
  ]

  const plugins: PluginDto[] = [
    {
      id: 'computer-use',
      name: '电脑操作工具',
      version: '2.0.0',
      author: 'Shasnow',
      description: '向模型提供窗口列表、截屏与键鼠输入工具',
      builtIn: true,
      directory: 'plugins/computer-use',
      state: 'enabled',
      toolNames: ['list_windows', 'take_screenshot', 'mouse_click', 'keyboard_type'],
      failureCount: 0,
      hasConfig: true,
    },
    {
      id: 'browser-use',
      name: '浏览器操作工具',
      version: '1.0.0',
      author: 'Shasnow',
      description: '向模型提供自带浏览器窗口的打开、读取与交互工具',
      builtIn: true,
      directory: 'plugins/browser-use',
      state: 'enabled',
      toolNames: ['browser_open', 'browser_snapshot', 'browser_click', 'browser_screenshot'],
      failureCount: 0,
      hasConfig: false,
    },
    {
      id: 'dsml-cleaner',
      name: 'DSML Cleaner',
      version: '1.0.4',
      author: 'Shasnow',
      description: '清理模型回复里的 DSML 标记',
      builtIn: true,
      directory: 'plugins/dsml-cleaner',
      state: 'disabled',
      toolNames: [],
      failureCount: 0,
      hasConfig: false,
    },
  ]

  let tasks: TaskDto[] = [
    {
      id: 'task-daily',
      name: '每日整理',
      content: '把昨天的表格整理成 Markdown，并总结缓存命中率。',
      enabled: true,
      kind: 'daily',
      timeOfDay: '09:00',
      weekdays: [],
      dayOfMonth: 1,
      intervalMinutes: 60,
      completed: false,
      nextRunAt: iso(-60 * 22),
      lastRunAt: iso(60 * 2),
    },
    {
      id: 'task-weekly',
      name: '周末回顾',
      content: '回顾本周的对话主题，列出三件值得继续推进的事。',
      enabled: true,
      kind: 'weekly',
      timeOfDay: '20:30',
      weekdays: [5, 6],
      dayOfMonth: 1,
      intervalMinutes: 60,
      completed: false,
      nextRunAt: iso(-60 * 48),
      workspacePath: NOTES_WORKSPACE.path,
      modelKey: 'deepseek/deepseek-reasoner',
    },
    {
      id: 'task-interval',
      name: '喝水提醒',
      content: '提醒我起来喝口水，顺便活动一下肩颈。',
      enabled: false,
      kind: 'interval',
      weekdays: [],
      dayOfMonth: 1,
      intervalMinutes: 45,
      completed: false,
    },
  ]

  let taskLogs: ScheduledTaskLogDto[] = [
    { text: `${new Date().toLocaleString()} 任务「每日整理」已触发，交给桌宠执行（下次 11-06 09:00）`, isError: false },
    { text: `${new Date().toLocaleString()} 任务「周末回顾」已停用`, isError: false },
  ]

  const live2dModels: Live2DModelDto[] = [
    {
      name: '舒芙蕾',
      directory: 'models/shufulei',
      active: true,
      gameExpression: 'game',
      musicExpression: 'music',
      watermarkPartId: 'PartWatermark',
      valid: true,
    },
    {
      name: 'Haru',
      directory: 'models/haru',
      active: false,
      valid: true,
    },
  ]

  const sessions: MockSessionData[] = []
  let reasoningEffort: ReasoningEffortDto = 'high'
  // 草稿会话：真实宿主在发出第一条消息前不落盘、不进侧栏列表，mock 保持一致
  let draft: MockSessionData | null = null
  const streamTimers = new Map<string, number>()
  const titleOverride = new Map<string, string>()

  function summary(
    id: string,
    title: string,
    workspace: WorkspaceDto,
    messageCount: number,
    updatedAt: string,
    lastUserText?: string,
    scheduledTaskId?: string,
  ): SessionSummaryDto {
    return {
      id,
      title,
      workspacePath: workspace.path,
      workspaceName: workspace.name,
      createdAt: iso(60 * 24 * 3),
      updatedAt,
      messageCount,
      lastUserText,
      modelKey: MODELS[0].key,
      generating: false,
      scheduledTaskId,
    }
  }

  function emptyChat(id: string, workspace: WorkspaceDto | null = WORKSPACE): ChatSnapshotDto {
    return {
      sessionId: id,
      messages: [],
      draft: '',
      attachments: [],
      generating: false,
      models: MODELS,
      selectedModelKey: MODELS[0].key,
      reasoningEffort,
      workspace,
      workspaces: [WORKSPACE, NOTES_WORKSPACE],
      usage: null,
      hasMoreMessages: false,
      contextUsage: {
        inputTokens: null,
        windowTokens: 128 * 1024,
        triggerTokens: Math.ceil(128 * 1024 * 0.9) - 4096,
        tokens: 2400,
        counted: false,
        parts: contextParts(2400),
      },
    }
  }

  function pushRichSession(): void {
    const id = 's-rich'
    const chat = emptyChat(id)
    chat.messages = [
      {
        id: 'm-notice',
        kind: 'notice',
        text: '⏰ 定时任务「每日整理」：把昨天的表格整理成 Markdown，并总结缓存命中率。',
        time: timeLabel(24),
      },
      {
        id: 'm-user-1',
        kind: 'user',
        text: '帮我把这个表格整理成 Markdown，并解释一下缓存命中率怎么算。',
        time: timeLabel(23),
      },
      {
        id: 'm-reasoning',
        kind: 'reasoning',
        text: '先确认表格的列，再按 Markdown 语法重排；缓存命中率要区分输入 token 与缓存读取 token。',
        time: timeLabel(23),
        expanded: false,
        reasoningDone: true,
      },
      {
        id: 'm-tool',
        kind: 'tool',
        text: '调用工具 read_file',
        time: timeLabel(22),
        expanded: false,
        tool: {
          name: 'read_file',
          args: '{"path":"D:/notes/table.csv"}',
          result: '日期,输入,缓存命中,输出\n11-03,12480,12300,640\n11-04,15020,14880,720',
          label: '读取 · table.csv',
          // 文件内容的工具结果只下发预览，展开时按 ref 重读；mock 直接用同一段文本
          ref: { path: 'D:/notes/table.csv', offset: 1, limit: 2000, size: 96, contentHash: 'mock' },
        },
      },
      {
        id: 'm-tool-edit',
        kind: 'tool',
        text: '调用工具 edit_file',
        time: timeLabel(22),
        expanded: false,
        tool: {
          name: 'edit_file',
          args: '{"path":"D:/notes/table.md"}',
          result: '已编辑 D:/notes/table.md（+2 −1）。',
          label: '编辑 · table.md',
          diffs: [
            {
              path: 'D:/notes/table.md',
              added: 2,
              removed: 1,
              hunks: [
                {
                  oldStart: 1,
                  oldLines: 3,
                  newStart: 1,
                  newLines: 4,
                  lines: [
                    { kind: 'ctx', text: '# 整理结果' },
                    { kind: 'del', text: '缓存命中率 = 缓存读取 / 输入 token' },
                    { kind: 'add', text: '缓存命中率 = 缓存读取 / 输入 token（含缓存写入）' },
                    { kind: 'add', text: '示例：12300 / 12480 = 98.6%' },
                  ],
                },
              ],
            },
          ],
        },
      },
      {
        id: 'm-assistant-1',
        kind: 'assistant',
        text: RICH_TEXT,
        time: timeLabel(22),
        usage: USAGE_SESSION,
      },
      {
        id: 'm-user-2',
        kind: 'user',
        text: '顺便提醒我今晚 9 点继续整理。',
        time: timeLabel(15),
      },
      {
        id: 'm-assistant-2',
        kind: 'assistant',
        text: '已经帮你加了一条「今晚整理表格」的提醒，计划在 21:00 触发；到点后我会在这个会话里继续。',
        time: timeLabel(14),
        usage: { inputTokens: 8_240, outputTokens: 310, cachedInputTokens: 8_100, model: 'deepseek/deepseek-chat', time: timeLabel(14) },
      },
      {
        id: 'm-attachment',
        kind: 'attachment',
        text: '',
        time: timeLabel(14),
        attachment: {
          id: 'att-1',
          name: 'table.csv',
          path: 'D:/notes/table.csv',
          isImage: false,
          size: 2384,
        },
      },
      {
        id: 'm-plugin-ui',
        kind: 'plugin-ui',
        text: '',
        time: timeLabel(13),
        pluginUi: {
          uiId: 'ui-demo',
          pluginId: 'demo',
          view: {
            title: '示例插件界面',
            description: '由插件提交的声明式组件树，宿主只负责通用渲染',
            dismissible: true,
            content: {
              type: 'stack',
              gap: 8,
              children: [
                { type: 'text', text: '模型请求执行操作：', weight: 'semibold' },
                { type: 'code', text: '{"command":"node scripts/export.mjs"}' },
                { type: 'divider' },
                {
                  type: 'row',
                  gap: 8,
                  children: [
                    { type: 'button', actionId: 'allow', text: '允许执行', tone: 'primary' },
                    { type: 'button', actionId: 'deny', text: '拒绝', tone: 'danger' },
                  ],
                },
              ],
            },
          },
        },
      },
    ]
    chat.usage = { inputTokens: 20_720, outputTokens: 930, cachedInputTokens: 20_400, model: 'deepseek/deepseek-chat' }
    sessions.push({
      summary: summary(id, '整理表格与缓存说明', WORKSPACE, chat.messages.length, iso(14), '顺便提醒我今晚 9 点继续整理。', 'task-daily'),
      chat,
    })
  }

  function pushSecondSession(): void {
    const id = 's-live2d'
    const chat = emptyChat(id)
    chat.workspace = NOTES_WORKSPACE
    chat.messages = [
      {
        id: 'm-live-user',
        kind: 'user',
        text: '桌宠切到 Haru 之后动作不动了，帮我看看。',
        time: timeLabel(60 * 30),
      },
      {
        id: 'm-live-assistant',
        kind: 'assistant',
        text: '先确认模型目录里的 `.model3.json` 是否包含动作组；如果动作名与配置里的 `GameExpression` 对不上，切换后就不会触发联动。',
        time: timeLabel(60 * 29),
        usage: { inputTokens: 6_100, outputTokens: 260, cachedInputTokens: 5_900, model: 'deepseek/deepseek-chat' },
      },
      {
        id: 'm-live-user-2',
        kind: 'user',
        text: '我把配置发你看看。',
        time: timeLabel(60 * 28),
      },
      {
        id: 'm-live-assistant-2',
        kind: 'assistant',
        text: '看到了，`Motions` 里只有 `Idle`，没有 `TapBody`；补一个动作映射再重启模型即可。',
        time: timeLabel(60 * 28),
        usage: { inputTokens: 6_400, outputTokens: 220, cachedInputTokens: 6_100, model: 'deepseek/deepseek-chat' },
      },
    ]
    chat.usage = { inputTokens: 12_500, outputTokens: 480, cachedInputTokens: 12_000, model: 'deepseek/deepseek-chat' }
    sessions.push({
      summary: summary(id, 'Live2D 模型动效排查', NOTES_WORKSPACE, chat.messages.length, iso(60 * 28), '我把配置发你看看。'),
      chat,
    })
  }

  function pushPlatformSession(): void {
    const id = 's-platform'
    const chat = emptyChat(id)
    chat.messages = [
      {
        id: 'm-platform-1',
        kind: 'notice',
        text: 'QQ 机器人 · 群「SoufflePet 测试」有 3 条 @ 你的消息，已收进这个会话。',
        time: timeLabel(60 * 2),
      },
      {
        id: 'm-platform-2',
        kind: 'assistant',
        text: '收到，三条消息分别是：今晚的联调时间、文档链接和一条待办。需要我逐条回复吗？',
        time: timeLabel(60 * 2 - 3),
      },
    ]
    sessions.push({
      summary: {
        ...summary(id, '平台消息', WORKSPACE, chat.messages.length, iso(60 * 2)),
        platformInbox: true,
      },
      chat,
    })
  }

  function pushLongSession(): void {
    const id = 's-long'
    const chat = emptyChat(id)
    chat.messages = Array.from({ length: 500 }, (_, index) => {
      const isUser = index % 2 === 0
      return {
        id: `m-long-${index}`,
        kind: isUser ? ('user' as const) : ('assistant' as const),
        text: isUser
          ? `第 ${index / 2 + 1} 个问题：帮我把这一轮的要点列成三条，并给一个下一步建议。`
          : `第 ${index / 2 + 0.5} 轮回答：\n\n1. 先确认输入；\n2. 再确认缓存命中；\n3. 最后检查输出格式。\n\n> 这是第 ${index + 1} 条消息，用于验证长列表滚动。`,
        time: timeLabel(60 * 24 - index),
        usage: isUser
          ? undefined
          : { inputTokens: 4_000 + index, outputTokens: 120, cachedInputTokens: 3_800 + index, model: 'deepseek/deepseek-chat' },
      }
    })
    sessions.push({
      summary: summary(id, '500 条长会话压测', WORKSPACE, 500, iso(1), '第 250 个问题：帮我把这一轮的要点列成三条。'),
      chat,
    })
  }

  /// 子代理场景：父会话只有 subagent / wait_agent 两个工具气泡，完整过程在子会话里。
  function pushSubagentSession(): void {
    const childId = 's-subagent-child'
    const child = emptyChat(childId)
    child.messages = [
      {
        id: 'm-child-user',
        kind: 'user',
        text: '调研项目里缓存命中率是怎么统计的：找到计算代码，说明公式与统计点。',
        time: timeLabel(60 * 9),
      },
      {
        id: 'm-child-reasoning',
        kind: 'reasoning',
        text: '先定位 token 统计相关代码，再看命中率的分母是输入 token 还是总 token。',
        time: timeLabel(60 * 9),
        expanded: false,
        reasoningDone: true,
      },
      {
        id: 'm-child-tool',
        kind: 'tool',
        text: '调用工具 grep',
        time: timeLabel(60 * 9),
        expanded: false,
        tool: {
          name: 'grep',
          label: 'grep · CachedInputTokens',
          args: '{\n  "pattern": "CachedInputTokens|缓存" \n}',
          result: 'LlmChatService.cs:412: CachedInputTokens = usage.CachedInputTokens\nStatisticsService.cs:88: 命中率 = cached / input',
        },
      },
      {
        id: 'm-child-answer',
        kind: 'assistant',
        text: '结论：命中率 = 缓存读取 token ÷ 输入 token，统计点在 `UsageCapsule` 与 `StatisticsService`；分母只算输入，不含输出与思考 token。',
        time: timeLabel(60 * 8),
      },
    ]
    sessions.push({
      summary: {
        ...summary(childId, '调研缓存口径', WORKSPACE, child.messages.length, iso(60 * 8), '调研项目里缓存命中率是怎么统计的'),
        parentSessionId: 's-subagent',
      },
      chat: child,
    })

    const id = 's-subagent'
    const chat = emptyChat(id)
    chat.messages = [
      {
        id: 'm-sub-user',
        kind: 'user',
        text: '帮我调研项目里缓存命中率的统计口径，并给一个简短结论。',
        time: timeLabel(60 * 10),
      },
      {
        id: 'm-sub-spawn',
        kind: 'tool',
        text: '调用工具 subagent',
        time: timeLabel(60 * 10),
        expanded: true,
        tool: {
          name: 'subagent',
          label: '子代理 · 调研缓存口径',
          args: '{\n  "prompt": "调研项目里缓存命中率的统计口径，找到计算代码并给出公式",\n  "description": "调研缓存口径"\n}',
          result: JSON.stringify({
            status: 'started',
            sessionId: childId,
            name: '调研缓存口径',
            hint: '用 wait_agent 等待结果，或 send_message 继续给它发消息',
          }),
        },
      },
      {
        id: 'm-sub-wait',
        kind: 'tool',
        text: '调用工具 wait_agent',
        time: timeLabel(60 * 8),
        expanded: false,
        tool: {
          name: 'wait_agent',
          label: '等待子代理 · 调研缓存口径',
          args: '{\n  "timeout_ms": 30000\n}',
          result: '子代理已完成：\n- 调研缓存口径：命中率 = 缓存读取 token ÷ 输入 token，统计点在 StatisticsService。',
        },
      },
      {
        id: 'm-sub-answer',
        kind: 'assistant',
        text: '结论：项目里的缓存命中率 = 缓存读取 token ÷ 输入 token，只统计输入侧；完整调研过程在子会话「调研缓存口径」里。',
        time: timeLabel(60 * 8),
      },
    ]
    sessions.push({
      summary: summary(id, '调研缓存命中口径', WORKSPACE, chat.messages.length, iso(60 * 8), '帮我调研缓存命中率的统计口径'),
      chat,
    })
  }

  // 默认活动会话是空的「新会话」，让首屏显示欢迎页；历史会话可在侧栏切换。
  sessions.push({
    summary: summary('s-welcome', '新会话', WORKSPACE, 0, iso(1)),
    chat: emptyChat('s-welcome'),
  })
  pushRichSession()
  pushSecondSession()
  pushPlatformSession()
  if (scenario === 'long') pushLongSession()
  if (scenario === 'subagent') pushSubagentSession()

  if (scenario === 'empty') {
    sessions.splice(1)
    titleOverride.clear()
    activeId = 's-welcome'
  } else if (scenario === 'rich') {
    activeId = 's-rich'
  } else if (scenario === 'long') {
    activeId = 's-long'
  } else if (scenario === 'subagent') {
    activeId = 's-subagent'
  } else if (scenario === 'ask') {
    activeId = 's-rich'
    const chat = getSessionChat('s-rich')
    if (chat) {
      chat.messages = [
        ...chat.messages,
        {
          id: 'm-ask-panel',
          kind: 'plugin-ui',
          text: '',
          time: timeLabel(1),
          pluginUi: {
            uiId: 'ui-ask-mock',
            pluginId: 'ask-user',
            view: {
              title: '需要你的确认',
              description: '1 / 2',
              dismissible: true,
              slot: 'composer.panel',
              content: {
                type: 'stack',
                gap: 8,
                children: [
                  { type: 'text', text: '今晚整理表格时，你希望先做哪一步？', weight: 'semibold' },
                  {
                    type: 'button',
                    actionId: 'opt:0',
                    text: '先补全缺失的日期',
                    description: '把 11-01、11-02 的空行补上',
                  },
                  {
                    type: 'button',
                    actionId: 'opt:1',
                    text: '先检查缓存列',
                    description: '确认命中率统计口径',
                  },
                  { type: 'textarea', field: 'answer', placeholder: '或者自由输入答案…' },
                  {
                    type: 'row',
                    gap: 8,
                    children: [
                      { type: 'button', actionId: 'cancel', text: '取消' },
                      { type: 'button', actionId: 'submit', text: '提交', tone: 'primary' },
                    ],
                  },
                ],
              },
            },
          },
        },
      ]
    }
  }

  function getSessionData(id: string): MockSessionData | undefined {
    return sessions.find((session) => session.summary.id === id)
      ?? (draft?.summary.id === id ? draft : undefined)
  }

  function getSessionChat(id: string): ChatSnapshotDto | undefined {
    return getSessionData(id)?.chat
  }

  function getSessionSummary(id: string): SessionSummaryDto | undefined {
    return getSessionData(id)?.summary
  }

  /// 草稿在第一条消息发出时转正：进列表、参与搜索与持久化
  function promoteDraft(sessionId: string): void {
    if (!draft || draft.summary.id !== sessionId) return
    sessions.push(draft)
    draft = null
  }

  // 与宿主一致：显式 sessionId 优先，缺省回退活动会话
  function targetSessionId(payload: Record<string, unknown>): string | undefined {
    const explicit = payload.sessionId
    return typeof explicit === 'string' && explicit.length > 0 ? explicit : activeId ?? undefined
  }

  function emitEvent(name: string, payload: Record<string, unknown>): void {
    rev += 1
    emit({ v: 1, type: 'event', name, payload: { ...payload, rev } })
  }

  function emitOps(sessionId: string, ops: ChatOp[]): void {
    rev += 1
    emit({
      v: 1,
      type: 'event',
      name: 'chat.ops',
      payload: { sessionId, rev, ops },
    })
  }

  function emitSessions(): void {
    emitEvent('session.updated', {
      sessions: sessions.map((session) => session.summary),
      activeId,
    })
  }

  // 与宿主一致：工作区列表是全宿主共享的，包含当前没有任何会话的工作区
  function collectWorkspaces(): WorkspaceDto[] {
    const map = new Map<string, WorkspaceDto>()
    for (const workspace of [WORKSPACE, NOTES_WORKSPACE]) map.set(workspace.path, workspace)
    for (const session of sessions) {
      for (const workspace of session.chat.workspaces) map.set(workspace.path, workspace)
    }
    if (draft) {
      for (const workspace of draft.chat.workspaces) map.set(workspace.path, workspace)
    }
    return [...map.values()]
  }

  /** 与真实宿主一致：快照与 session.open 只下发最新一页消息，更早内容由 session.history 翻页。 */
  function pageChat(chat: ChatSnapshotDto): ChatSnapshotDto {
    return {
      ...chat,
      messages: chat.messages.slice(-50),
      hasMoreMessages: chat.messages.length > 50,
    }
  }

  function emitSnapshot(): void {
    rev += 1
    const chat = activeId ? getSessionChat(activeId) ?? null : null
    const snapshot: AppSnapshotDto = {
      protocolVersion: 2,
      window: 'app',
      route: activeId ? `#/chat/${activeId}` : '#/chat',
      pet: { name: persona.petName, initial: persona.petName.slice(0, 1) || '舒' },
      theme,
      usage: {
        inputTokens: 128_400,
        outputTokens: 23_800,
        cachedInputTokens: 126_000,
        conversationCount: 42,
        pokeCount: 7,
        headPatCount: 3,
        runSeconds: 93_784,
      },
      sessions: sessions.map((session) => session.summary),
      activeSessionId: activeId,
      chat: chat ? pageChat(chat) : null,
      workspaces: collectWorkspaces(),
      pluginUiSlots,
    }
    emit({ v: 1, type: 'snapshot', rev, data: snapshot })
  }

  /** mock 回滚后的界面重建：与宿主一致，用 session:reset 整体覆盖消息、草稿与用量。 */
  function applyMockReset(sessionId: string, chat: ChatSnapshotDto): void {
    emitOps(sessionId, [{
      op: 'session:reset',
      draft: chat.draft,
      messages: chat.messages,
      usage: chat.usage,
      contextUsage: chat.contextUsage ?? null,
    }])
    const summary = getSessionSummary(sessionId)
    if (summary) {
      summary.messageCount = chat.messages.length
      summary.updatedAt = iso()
      emitSessions()
    }
  }

  function performMockRewind(sessionId: string, chat: ChatSnapshotDto, turnTime: string): boolean {
    const index = chat.messages.findIndex((message) => message.kind === 'user' && message.time === turnTime)
    if (index < 0) return false

    const userText = chat.messages[index].text
    chat.messages = chat.messages.slice(0, index)
    chat.draft = userText
    chat.generating = false
    applyMockReset(sessionId, chat)
    return true
  }

  function response(id: number, result: unknown): void {
    emit({ v: 1, id, ok: true, result })
  }

  function fail(id: number, code: string, message: string): void {
    emit({ v: 1, id, ok: false, error: { code, message } })
  }

  function newId(prefix: string): string {
    return `${prefix}-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 6)}`
  }

  function titleFromText(text: string): string {
    const single = text.replace(/\s+/g, ' ').trim()
    return single.length > 30 ? `${single.slice(0, 30)}…` : single || '新会话'
  }

  function stream(sessionId: string, text: string, attachmentNames: string[]): void {
    const chat = getSessionChat(sessionId)
    if (!chat || chat.generating) return

    const userText = text.trim() || (attachmentNames.length ? attachmentNames.map((name) => `[附件] ${name}`).join('\n') : '')
    if (!userText) return

    const userId = newId('m-user')
    const assistantId = newId('m-assistant')
    const now = timeLabel()
    const userMessage = {
      id: userId,
      kind: 'user' as const,
      text: userText,
      time: now,
    }
    const assistantMessage = {
      id: assistantId,
      kind: 'assistant' as const,
      text: '',
      time: now,
    }
    chat.messages = [...chat.messages, userMessage, assistantMessage]
    chat.generating = true
    chat.draft = ''
    chat.attachments = []
    emitOps(sessionId, [
      { op: 'msg:add', msg: userMessage },
      { op: 'msg:add', msg: assistantMessage },
      { op: 'turn', generating: true },
      { op: 'attachments', attachments: [] },
    ])
    const streamingSummary = getSessionSummary(sessionId)
    // 与宿主一致：生成状态走 chat.ops 的 turn 增量，不额外推送整张会话列表
    if (streamingSummary) streamingSummary.generating = true
    if (!titleOverride.has(sessionId)) {
      titleOverride.set(sessionId, titleFromText(userText))
      const summary = getSessionSummary(sessionId)
      if (summary) {
        summary.title = titleOverride.get(sessionId)!
        summary.lastUserText = userText
        summary.updatedAt = iso()
        summary.messageCount = chat.messages.length
        emitSessions()
      }
    }

    let cursor = 0
    const timer = window.setInterval(() => {
      const current = getSessionChat(sessionId)
      if (!current?.generating) {
        window.clearInterval(timer)
        return
      }
      const chunk = STREAM_REPLY.slice(cursor, cursor + 12)
      cursor += 12
      if (chunk) {
        const message = current.messages.find((item) => item.id === assistantId)
        if (message) message.text += chunk
        emitOps(sessionId, [{ op: 'msg:text', id: assistantId, mode: 'append', text: chunk }])
      }
      if (cursor >= STREAM_REPLY.length) {
        window.clearInterval(timer)
        streamTimers.delete(sessionId)
        const usage: UsageDto = {
          inputTokens: 9_820,
          outputTokens: 420,
          cachedInputTokens: 9_500,
          model: chat.selectedModelKey ?? MODELS[0].key,
          time: timeLabel(),
        }
        current.generating = false
        const message = current.messages.find((item) => item.id === assistantId)
        if (message) {
          message.usage = usage
          message.time = timeLabel()
        }
        current.usage = usage
        // 模拟宿主：每轮结束后推送上下文占用，底部水位条随之增长
        const windowTokens = current.contextUsage?.windowTokens ?? 128 * 1024
        const usedTokens = 1200 + current.messages.length * 260
        const contextUsage = {
          inputTokens: usedTokens,
          windowTokens,
          triggerTokens: current.contextUsage?.triggerTokens ?? Math.ceil(windowTokens * 0.9) - 4096,
          tokens: usedTokens,
          counted: true,
          parts: contextParts(usedTokens),
        }
        current.contextUsage = contextUsage
        const summary = getSessionSummary(sessionId)
        if (summary) {
          summary.updatedAt = iso()
          summary.messageCount = current.messages.length
          summary.generating = false
        }
        emitOps(sessionId, [
          { op: 'msg:patch', id: assistantId, patch: { usage, time: timeLabel() } },
          { op: 'turn', generating: false },
          { op: 'usage', usage },
          { op: 'context', contextUsage },
        ])
        emitSessions()
      }
    }, 40)
    streamTimers.set(sessionId, timer)
  }

  const host: MockHost = {
    send(envelope, emitter) {
      emit = emitter
      const { id, method, params } = envelope
      const payload = (params ?? {}) as Record<string, unknown>

      window.setTimeout(() => {
        switch (method) {
          case 'hello': {
            emitSnapshot()
            return
          }
          case 'app.resync': {
            emitSnapshot()
            return
          }
          case 'session.list': {
            response(id, sessions.map((session) => session.summary))
            return
          }
          case 'session.search': {
            const query = String(payload.query ?? '').toLowerCase()
            response(
              id,
              sessions
                .map((session) => session.summary)
                .filter((session) =>
                  [session.title, session.lastUserText, session.workspaceName]
                    .filter(Boolean)
                    .some((value) => String(value).toLowerCase().includes(query)),
                ),
            )
            return
          }
          case 'session.new': {
            // 和真实宿主一致：新建只产生一个内存草稿，发出第一条消息后才进列表
            if (draft) {
              activeId = draft.summary.id
              emitSessions()
              response(id, draft.summary)
              return
            }
            const sessionId = newId('s')
            // 从侧栏某个工作区新建时沿用该工作区，未指定则落在默认分组
            const requestedPath = String(payload.workspacePath ?? '')
            const workspace =
              [WORKSPACE, NOTES_WORKSPACE].find((item) => item.path === requestedPath) ?? null
            const chat = emptyChat(sessionId, workspace)
            draft = { summary: summaryOf(sessionId, '新会话', workspace), chat }
            activeId = sessionId
            emitSessions()
            response(id, draft.summary)
            return
          }
          case 'session.open': {
            const sessionId = String(payload.sessionId ?? '')
            const chat = getSessionChat(sessionId)
            if (!chat) {
              fail(id, 'not_found', '会话不存在')
              return
            }
            activeId = sessionId
            emitSessions()
            // 与宿主一致：打开会话只下发最新一页消息
            response(id, pageChat(chat))
            return
          }
          case 'session.history': {
            const sessionId = String(payload.sessionId ?? '')
            const chat = getSessionChat(sessionId)
            if (!chat) {
              fail(id, 'not_found', '会话不存在')
              return
            }
            const limit = Number(payload.limit ?? 50)
            const before = String(payload.before ?? '')
            const end = before
              ? chat.messages.findIndex((message) => message.id === before)
              : chat.messages.length
            if (end < 0) {
              response(id, { messages: [], hasMore: false })
              return
            }
            const start = Math.max(0, end - limit)
            response(id, { messages: chat.messages.slice(start, end), hasMore: start > 0 })
            return
          }
          case 'session.close': {
            const sessionId = String(payload.sessionId ?? '')
            if (!getSessionSummary(sessionId)) {
              fail(id, 'not_found', '会话不存在')
              return
            }
            if (sessionId === activeId) {
              fail(id, 'conflict', '不能关闭当前活动会话')
              return
            }
            // mock 宿主不做真正的卸载：会话数据本来就都在内存里
            response(id, null)
            return
          }
          case 'session.rename': {
            const sessionId = String(payload.sessionId ?? '')
            const title = String(payload.title ?? '').trim()
            const summary = getSessionSummary(sessionId)
            if (!summary) {
              fail(id, 'not_found', '会话不存在')
              return
            }
            if (!title) {
              fail(id, 'invalid_argument', '标题不能为空')
              return
            }
            summary.title = title
            summary.updatedAt = iso()
            emitSessions()
            response(id, summary)
            return
          }
          case 'session.delete': {
            const sessionId = String(payload.sessionId ?? '')
            const index = sessions.findIndex((session) => session.summary.id === sessionId)
            if (index < 0) {
              fail(id, 'not_found', '会话不存在')
              return
            }
            sessions.splice(index, 1)
            if (sessions.length === 0) {
              // 删掉最后一个会话后补草稿，而不是立刻造出一个已保存的空会话
              const draftId = newId('s')
              draft = { summary: summaryOf(draftId, '新会话', WORKSPACE), chat: emptyChat(draftId) }
              activeId = draftId
            } else if (activeId === sessionId) {
              activeId = sessions[0].summary.id
            }
            emitSessions()
            response(id, {
              sessions: sessions.map((session) => session.summary),
              activeId,
            })
            return
          }
          case 'chat.send': {
            const sessionId = targetSessionId(payload)
            if (!sessionId) {
              fail(id, 'conflict', '没有活动会话')
              return
            }
            promoteDraft(sessionId)
            stream(
              sessionId,
              String(payload.text ?? ''),
              (payload.attachmentNames as string[] | undefined) ?? [],
            )
            emitSessions()
            response(id, null)
            return
          }
          case 'chat.stop': {
            const sessionId = targetSessionId(payload)
            if (!sessionId) {
              response(id, null)
              return
            }
            const timer = streamTimers.get(sessionId)
            if (timer) window.clearInterval(timer)
            streamTimers.delete(sessionId)
            const chat = getSessionChat(sessionId)
            if (chat) {
              chat.generating = false
              const summary = getSessionSummary(sessionId)
              if (summary) summary.generating = false
              const last = [...chat.messages].reverse().find((message) => message.kind === 'assistant')
              if (last && !last.text.includes('（已停止）')) {
                last.text += '（已停止）'
                emitOps(sessionId, [
                  { op: 'msg:text', id: last.id, mode: 'set', text: last.text },
                  { op: 'turn', generating: false },
                ])
              }
              // 侧栏加载图标由 turn 增量清除，先刷新摘要以同步停止后的文本长度
              emitSessions()
            }
            response(id, null)
            return
          }
          case 'chat.draft': {
            const chat = activeId ? getSessionChat(activeId) : undefined
            if (chat) chat.draft = String(payload.text ?? '')
            response(id, null)
            return
          }
          case 'chat.command.arguments': {
            const sessionId = targetSessionId(payload)
            const chat = sessionId ? getSessionChat(sessionId) : undefined
            const command = String(payload.command ?? '').replace(/^\//, '').toLowerCase()
            const isRewind = command === 'rewind' || command === 'rollback' || command === 'checkpoint'
            const suggestions = chat && isRewind
              ? chat.messages
                  .filter((message) => message.kind === 'user')
                  .slice()
                  .reverse()
                  .map((message, index) => {
                    const preview = message.text.replace(/\s+/g, ' ').trim()
                    const label = preview.length > 28 ? `${preview.slice(0, 28)}…` : preview
                    return {
                      value: message.time,
                      label: `${index + 1}. ${label || '（该轮提问已不可用）'}`,
                      detail: `${message.time} · 0 个文件（mock）`,
                    }
                  })
              : []
            response(id, { suggestions })
            return
          }
          case 'chat.rewind': {
            const sessionId = targetSessionId(payload)
            const chat = sessionId ? getSessionChat(sessionId) : undefined
            if (!sessionId || !chat) {
              fail(id, 'not_found', '会话不存在')
              return
            }

            const turnTime = typeof payload.turnTime === 'string' ? payload.turnTime : ''
            const before = chat.messages.length
            if (!turnTime || !performMockRewind(sessionId, chat, turnTime)) {
              fail(id, 'not_found', '没有找到该轮的用户消息，无法回滚。')
              return
            }

            const removed = before - chat.messages.length
            response(id, {
              draft: chat.draft,
              removedMessages: removed,
              removedTurns: removed,
              restoredFiles: 0,
              deletedFiles: 0,
              noFileChanges: true,
              failures: [],
              message: `已回滚到该轮提问之前（mock）：删除 ${removed} 条消息。`,
            })
            return
          }
          case 'chat.attach.pick':
          case 'chat.attach.paste': {
            const sessionId = targetSessionId(payload)
            const chat = sessionId ? getSessionChat(sessionId) : undefined
            if (!chat) {
              fail(id, 'not_found', '会话不存在')
              return
            }
            const attachment = {
              id: newId('att'),
              name: 'notes.md',
              path: 'D:/notes/notes.md',
              isImage: false,
              size: 1820,
            }
            chat.attachments = [...chat.attachments, attachment]
            emitOps(sessionId!, [{ op: 'attachments', attachments: chat.attachments }])
            response(id, { attachments: chat.attachments })
            return
          }
          case 'chat.mention.search':
            response(id, {
              entries: [
                { name: 'docs', path: 'docs', isDirectory: true },
                { name: 'README.md', path: 'README.md', isDirectory: false },
                { name: 'src', path: 'src', isDirectory: true },
              ],
            })
            return
          case 'chat.attach.begin':
            response(id, { uploadId: newId('upload') })
            return
          case 'chat.attach.chunk':
            response(id, { size: 0 })
            return
          case 'chat.attach.finish': {
            const sessionId = targetSessionId(payload)
            const chat = sessionId ? getSessionChat(sessionId) : undefined
            if (!chat) {
              fail(id, 'not_found', '会话不存在')
              return
            }
            const uploads = Array.isArray(payload.uploads) ? payload.uploads.length : 0
            if (uploads === 0) {
              fail(id, 'invalid_argument', '没有可添加的文件')
              return
            }
            const added = Array.from({ length: uploads }, (_, index) => ({
              id: newId('att'),
              name: `附件 ${index + 1}`,
              path: `D:/mock/attachment-${index + 1}`,
              isImage: false,
              size: 0,
            }))
            chat.attachments = [...chat.attachments, ...added]
            emitOps(sessionId!, [{ op: 'attachments', attachments: chat.attachments }])
            response(id, { attachments: chat.attachments, added: added.length })
            return
          }
          case 'chat.attach.remove': {
            const sessionId = targetSessionId(payload)
            const chat = sessionId ? getSessionChat(sessionId) : undefined
            if (!chat) {
              fail(id, 'not_found', '会话不存在')
              return
            }
            chat.attachments = chat.attachments.filter((attachment) => attachment.id !== payload.id)
            emitOps(sessionId!, [{ op: 'attachments', attachments: chat.attachments }])
            response(id, { attachments: chat.attachments })
            return
          }
          case 'chat.model.select': {
            const sessionId = targetSessionId(payload)
            const chat = sessionId ? getSessionChat(sessionId) : undefined
            if (!chat) {
              fail(id, 'not_found', '会话不存在')
              return
            }
            const key = String(payload.key ?? '')
            if (!MODELS.some((model) => model.key === key)) {
              fail(id, 'invalid_argument', '模型不存在')
              return
            }
            chat.selectedModelKey = key
            emitOps(sessionId!, [{ op: 'models', models: MODELS, selectedModelKey: key }])
            response(id, null)
            return
          }
          case 'chat.reasoning.set': {
            const effort = String(payload.effort ?? '')
            if (effort !== 'low' && effort !== 'high' && effort !== 'max') {
              fail(id, 'invalid_argument', '推理强度只能是 low、high 或 max')
              return
            }
            reasoningEffort = effort
            const targets = draft ? [...sessions, draft] : sessions
            for (const session of targets) {
              session.chat.reasoningEffort = reasoningEffort
              emitOps(session.summary.id, [{ op: 'reasoning', effort: reasoningEffort }])
            }
            response(id, null)
            return
          }
          case 'chat.command.list':
            response(id, { commands: SLASH_COMMANDS })
            return
          case 'chat.skill.list':
            response(id, {
              skills: skills
                .filter((skill) => skill.enabled)
                .map((skill) => ({ name: skill.name, description: skill.description })),
            })
            return
          case 'chat.command.execute': {
            const sessionId = targetSessionId(payload)
            const chat = sessionId ? getSessionChat(sessionId) : undefined
            if (!chat) {
              fail(id, 'not_found', '会话不存在')
              return
            }

            const text = String(payload.text ?? '').trim()
            const body = text.replace(/^\//, '')
            const space = body.search(/\s/)
            const name = space < 0 ? body : body.slice(0, space)
            const argument = space < 0 ? '' : body.slice(space + 1).trim()
            const command = SLASH_COMMANDS.find(
              (item) => item.name === name || item.aliases.includes(name),
            )
            if (!command) {
              response(id, { ok: false, command: name, message: `没有 /${name} 这条命令，输入 /help 查看全部命令。` })
              return
            }

            const result = executeMockCommand(command, argument, chat)
            if (result.ok) {
              const summary = result.summaryText
                ? {
                    id: newId('m'),
                    kind: 'summary' as const,
                    text: result.summaryText,
                    time: timeLabel(),
                    expanded: true,
                  }
                : null
              const notice = {
                id: newId('m'),
                kind: 'notice' as const,
                text: `${command.usage} · ${result.message}`,
                time: timeLabel(),
              }
              chat.messages = [...chat.messages, ...(summary ? [summary] : []), notice]
              emitOps(sessionId!, [
                ...(summary ? [{ op: 'msg:add' as const, msg: summary }] : []),
                { op: 'msg:add', msg: notice },
                ...(result.ops ?? []),
              ])
            }
            response(id, {
              ok: result.ok,
              command: command.name,
              message: result.message,
              modelKey: result.modelKey,
              skipped: result.skipped,
            })
            return
          }
          case 'chat.pluginUi.submit':
          case 'chat.pluginUi.cancel': {
            const sessionId = targetSessionId(payload)
            const chat = sessionId ? getSessionChat(sessionId) : undefined
            const message = chat?.messages.find(
              (item) => item.kind === 'plugin-ui' && item.pluginUi?.uiId === payload.uiId,
            )
            if (!chat || !message) {
              fail(id, 'not_found', '插件界面不存在')
              return
            }
            chat.messages = chat.messages.filter((item) => item.id !== message.id)
            emitOps(sessionId!, [{ op: 'msg:remove', id: message.id }])
            response(id, null)
            return
          }
          case 'plugin.ui.action': {
            const entry = pluginUiSlots.find((item) => item.entryId === payload.entryId)
            if (!entry) {
              fail(id, 'not_found', '插件界面不存在')
              return
            }
            const actionId = String(payload.actionId ?? '')
            if (entry.slot === 'sidebar.page') {
              if (actionId === 'refresh') {
                mockPagePings += 1
                pluginUiSlots = pluginUiSlots.map((item) =>
                  item.entryId === entry.entryId ? mockPageSlot(mockPagePings) : item,
                )
                emitEvent('plugin.ui', { slots: pluginUiSlots })
              }
              response(id, null)
              return
            }
            if (actionId === 'fast' || actionId === 'safe') {
              mockSlotMode = actionId
              pluginUiSlots = [mockPluginSlot(mockSlotMode), mockPageSlot(mockPagePings)]
              emitEvent('plugin.ui', { slots: pluginUiSlots })
            }
            response(id, null)
            return
          }
          case 'chat.workspace.switch': {
            const sessionId = targetSessionId(payload)
            const chat = sessionId ? getSessionChat(sessionId) : undefined
            if (!chat) {
              fail(id, 'not_found', '会话不存在')
              return
            }
            const path = String(payload.path ?? '')
            const workspace = chat.workspaces.find((item) => item.path === path) ?? null
            chat.workspace = workspace
            // 与宿主一致：切换后会话归入新的工作区分组
            for (const session of sessions) {
              if (session.summary.id !== sessionId) continue
              session.summary.workspacePath = workspace?.path
              session.summary.workspaceName = workspace?.name
            }
            emitSessions()
            emitOps(sessionId!, [{ op: 'workspace', workspace, workspaces: chat.workspaces }])
            response(id, { workspace, workspaces: chat.workspaces })
            return
          }
          case 'chat.workspace.pick': {
            response(id, NOTES_WORKSPACE)
            return
          }
          case 'chat.workspace.rename': {
            const path = String(payload.path ?? '')
            const name = String(payload.name ?? '').trim()
            const fallback = path.split(/[\\/]/).filter(Boolean).pop() ?? path
            const label = name || fallback
            // 只改展示名：路径、会话分组与磁盘目录都不动
            const rename = (list: WorkspaceDto[]) =>
              list.map((item) => (item.path === path ? { path: item.path, name: label } : item))
            for (const session of sessions) {
              session.chat.workspaces = rename(session.chat.workspaces)
              if (session.chat.workspace?.path === path) session.chat.workspace = { path, name: label }
              if (session.summary.workspacePath === path) session.summary.workspaceName = label
            }
            if (draft) {
              draft.chat.workspaces = rename(draft.chat.workspaces)
              if (draft.chat.workspace?.path === path) draft.chat.workspace = { path, name: label }
              if (draft.summary.workspacePath === path) draft.summary.workspaceName = label
            }
            emitSessions()
            const activeChat = activeId ? getSessionChat(activeId) : undefined
            if (activeChat) {
              emitOps(activeId!, [
                {
                  op: 'workspace',
                  workspace: activeChat.workspace,
                  workspaces: activeChat.workspaces,
                },
              ])
            }
            response(id, { workspaces: activeChat?.workspaces ?? [] })
            return
          }
          case 'chat.workspace.delete': {
            const path = String(payload.path ?? '')
            if (payload.deleteSessions === true) {
              // 侧栏删除工作区：组内会话一起移出列表
              const removed = sessions.filter((session) => session.summary.workspacePath === path)
              for (const item of removed) {
                const index = sessions.indexOf(item)
                if (index >= 0) sessions.splice(index, 1)
              }
              if (sessions.length === 0) {
                const draftId = newId('s')
                draft = { summary: summaryOf(draftId, '新会话', WORKSPACE), chat: emptyChat(draftId) }
                activeId = draftId
              } else if (removed.some((item) => item.summary.id === activeId)) {
                activeId = sessions[0].summary.id
              }
              for (const session of sessions) {
                session.chat.workspaces = session.chat.workspaces.filter((item) => item.path !== path)
                if (session.chat.workspace?.path === path) session.chat.workspace = null
              }
              emitSessions()
              response(id, { sessions: sessions.map((session) => session.summary), activeId })
              return
            }

            const sessionId = targetSessionId(payload)
            const chat = sessionId ? getSessionChat(sessionId) : undefined
            if (!chat) {
              fail(id, 'not_found', '会话不存在')
              return
            }
            chat.workspaces = chat.workspaces.filter((item) => item.path !== path)
            if (chat.workspace?.path === path) chat.workspace = null
            emitOps(sessionId!, [
              { op: 'workspace', workspace: chat.workspace, workspaces: chat.workspaces },
            ])
            response(id, { workspaces: chat.workspaces })
            return
          }
          case 'chat.file.open':
          case 'chat.link.open':
          case 'chat.workspace.open': {
            response(id, null)
            return
          }
          case 'chat.msg.expand': {
            const sessionId = targetSessionId(payload)
            const chat = sessionId ? getSessionChat(sessionId) : undefined
            const message = chat?.messages.find((item) => item.id === payload.messageId)
            if (!chat || !message) {
              fail(id, 'not_found', '消息不存在')
              return
            }
            message.expanded = payload.expanded === true
            emitOps(sessionId!, [
              { op: 'msg:patch', id: message.id, patch: { expanded: message.expanded } },
            ])
            response(id, null)
            return
          }
          case 'window.drag':
          case 'window.resize':
          case 'window.minimize':
          case 'window.close': {
            response(id, null)
            return
          }
          case 'window.maximize': {
            maximized = !maximized
            emitEvent('window.state', { visible: true, maximized, alwaysOnTop })
            response(id, null)
            return
          }
          case 'window.toggleTopmost': {
            alwaysOnTop = !alwaysOnTop
            const state = { visible: true, maximized, alwaysOnTop } satisfies WindowStateDto
            emitEvent('window.state', state)
            response(id, state)
            return
          }
          case 'window.state': {
            response(id, { visible: true, maximized, alwaysOnTop } satisfies WindowStateDto)
            return
          }
          case 'settings.appearance.get': {
            response(id, theme)
            return
          }
          case 'settings.appearance.setAccent': {
            theme = { ...theme, accent: String(payload.accent ?? theme.accent), followSystem: false }
            emitEvent('host.theme', { ...theme })
            response(id, theme)
            return
          }
          case 'settings.appearance.setFollowSystem': {
            theme = { ...theme, followSystem: payload.enabled === true }
            emitEvent('host.theme', { ...theme })
            response(id, theme)
            return
          }
          case 'settings.appearance.setMode': {
            const preference =
              payload.mode === 'light' ? 'light' : payload.mode === 'system' ? 'system' : 'dark'
            // mock 没有系统主题可读，system 按深色处理
            theme = { ...theme, modePreference: preference, mode: preference === 'light' ? 'light' : 'dark' }
            emitEvent('host.theme', { ...theme })
            response(id, theme)
            return
          }
          case 'settings.appearance.reset': {
            theme = { ...theme, accent: oklchToHex(DEFAULT_ACCENT), followSystem: false }
            emitEvent('host.theme', { ...theme })
            response(id, theme)
            return
          }
          case 'settings.appearance.preview': {
            response(id, { ...theme, accent: String(payload.accent ?? theme.accent) })
            return
          }
          case 'settings.appearance.setSidebarCollapsed': {
            response(id, null)
            return
          }
          case 'settings.appearance.listBackgrounds': {
            response(id, { backgrounds: backgroundLibrary.map((entry) => ({ ...entry })) })
            return
          }
          case 'settings.appearance.pickBackground': {
            const kind = payload.kind === 'video' ? 'video' : 'image'
            const fileName = `mock-background-${backgroundSeq++}.${kind === 'video' ? 'mp4' : 'png'}`
            const url = `mock-background.${kind === 'video' ? 'mp4' : 'png'}`
            for (const entry of backgroundLibrary) entry.active = false
            backgroundLibrary.unshift({ fileName, type: kind, url, active: true })
            theme = { ...theme, backgroundType: kind, backgroundUrl: url }
            emitEvent('host.theme', { ...theme })
            response(id, theme)
            return
          }
          case 'settings.appearance.setBackground': {
            const fileName = String(payload.fileName ?? '')
            const entry = backgroundLibrary.find((item) => item.fileName === fileName)
            if (!entry) {
              fail(id, 'not_found', `背景文件不存在：${fileName}`)
              return
            }
            for (const item of backgroundLibrary) item.active = item === entry
            theme = { ...theme, backgroundType: entry.type, backgroundUrl: entry.url }
            emitEvent('host.theme', { ...theme })
            response(id, theme)
            return
          }
          case 'settings.appearance.removeBackground': {
            const fileName = String(payload.fileName ?? '')
            const index = backgroundLibrary.findIndex((item) => item.fileName === fileName)
            if (index < 0) {
              fail(id, 'not_found', `背景文件不存在：${fileName}`)
              return
            }
            const [removed] = backgroundLibrary.splice(index, 1)
            if (removed.active) {
              theme = { ...theme, backgroundType: 'none', backgroundUrl: null }
              emitEvent('host.theme', { ...theme })
            }
            response(id, theme)
            return
          }
          case 'settings.appearance.clearBackground': {
            for (const entry of backgroundLibrary) entry.active = false
            theme = { ...theme, backgroundType: 'none', backgroundUrl: null }
            emitEvent('host.theme', { ...theme })
            response(id, theme)
            return
          }
          case 'settings.appearance.setBackgroundOpacity': {
            const opacity = Number(payload.opacity)
            theme = { ...theme, backgroundOpacity: Number.isFinite(opacity) ? opacity : theme.backgroundOpacity }
            emitEvent('host.theme', { ...theme })
            response(id, theme)
            return
          }
          case 'settings.appearance.setBackgroundBlur': {
            const blur = Number(payload.blur)
            theme = {
              ...theme,
              backgroundBlur: Number.isFinite(blur) ? Math.min(40, Math.max(0, blur)) : theme.backgroundBlur,
            }
            emitEvent('host.theme', { ...theme })
            response(id, theme)
            return
          }
          case 'settings.general.get': {
            response(id, generalPayload())
            return
          }
          case 'settings.general.save': {
            const incoming = (payload.values ?? {}) as Record<string, unknown>
            generalValues = { ...generalValues, ...incoming }
            response(id, generalPayload())
            return
          }
          case 'settings.data.export': {
            response(id, {
              cancelled: false,
              fileName: 'SoufflePet-backup-demo.zip',
            })
            return
          }
          case 'settings.data.import': {
            response(id, { cancelled: false, restarting: true })
            return
          }
          case 'settings.persona.get': {
            response(id, persona)
            return
          }
          case 'settings.persona.save': {
            const name = String(payload.petName ?? '').trim()
            if (!name) {
              fail(id, 'invalid_argument', '桌宠名称不能为空')
              return
            }
            const promptInput = String(payload.systemPrompt ?? '').trim()
            // 与宿主一致：提示词仍是旧称呼的默认人设时，跟随称呼一起更新。
            const previousDefault = DEFAULT_PERSONA_PROMPT.replace('舒芙蕾', persona.petName)
            persona = {
              ...persona,
              petName: name,
              systemPrompt:
                promptInput === previousDefault ? DEFAULT_PERSONA_PROMPT.replace('舒芙蕾', name) : promptInput,
              defaultSystemPrompt: DEFAULT_PERSONA_PROMPT.replace('舒芙蕾', name),
            }
            emitSnapshot()
            response(id, persona)
            return
          }
          case 'settings.memory.get': {
            response(id, memoryDto())
            return
          }
          case 'settings.memory.setEnabled': {
            memoryEnabled = payload.enabled === true
            response(id, memoryDto())
            return
          }
          case 'settings.memory.save': {
            const entryKey = String(payload.key ?? '').trim()
            const entryValue = String(payload.value ?? '').trim()
            const previousKey = String(payload.previousKey ?? '').trim()
            if (!entryKey || !entryValue) {
              fail(id, 'invalid_argument', '记忆的键和内容不能为空。')
              return
            }
            memoryEntries = memoryEntries.filter(
              (entry) => entry.key !== entryKey && (!previousKey || entry.key !== previousKey),
            )
            memoryEntries.push({ key: entryKey, value: entryValue, updatedAt: new Date().toISOString() })
            response(id, memoryDto())
            return
          }
          case 'settings.memory.delete': {
            memoryEntries = memoryEntries.filter((entry) => entry.key !== payload.key)
            response(id, memoryDto())
            return
          }
          case 'settings.memory.clear': {
            memoryEntries = []
            response(id, memoryDto())
            return
          }
          case 'settings.llm.list': {
            response(id, {
              providers,
              enabledModels: MODELS,
              defaultKey: MODELS[0].key,
              auxiliaryModelKeys: [],
              titleGenerationEnabled: true,
            })
            return
          }
          case 'settings.llm.saveProvider': {
            const next = payload as unknown as ProviderDto
            const index = providers.findIndex((provider) => provider.name === next.name)
            if (index >= 0) providers[index] = next
            else providers.push(next)
            response(id, next)
            return
          }
          case 'settings.llm.deleteProvider': {
            const name = String(payload.name ?? '')
            const index = providers.findIndex((provider) => provider.name === name)
            if (index >= 0) providers.splice(index, 1)
            response(id, { providers })
            return
          }
          case 'settings.llm.fetchModels': {
            response(id, { modelIds: ['deepseek-chat', 'deepseek-reasoner', 'deepseek-coder'] })
            return
          }
          case 'settings.llm.setEnabled': {
            const provider = providers.find((item) => item.name === payload.provider)
            const model = provider?.models.find((item) => item.modelId === payload.modelId)
            if (model) model.isActive = payload.enabled === true
            response(id, provider ?? null)
            return
          }
          case 'settings.llm.setDefault': {
            response(id, null)
            return
          }
          case 'settings.llm.setAuxiliary': {
            response(id, { auxiliaryModelKeys: (payload.keys as string[]) ?? [] })
            return
          }
          case 'settings.llm.setTitleGeneration': {
            response(id, { titleGenerationEnabled: payload.enabled === true })
            return
          }
          case 'settings.mcp.list': {
            response(id, { servers: mcpServers, path: 'C:/Users/20114/.souffle/mcp.json' })
            return
          }
          case 'settings.mcp.save': {
            const next = payload as unknown as McpServerDto
            const index = mcpServers.findIndex((server) => server.name === next.name)
            if (index >= 0) mcpServers[index] = next
            else mcpServers = [...mcpServers, next]
            response(id, { servers: mcpServers })
            return
          }
          case 'settings.mcp.delete': {
            mcpServers = mcpServers.filter((server) => server.name !== payload.name)
            response(id, { servers: mcpServers })
            return
          }
          case 'settings.mcp.test':
          case 'settings.mcp.refreshTools': {
            const tools: McpToolDto[] = [
              { name: 'read_file', description: '读取本地文本文件' },
              { name: 'list_directory', description: '列出目录内容' },
              { name: 'search_files', description: '按关键词搜索文件' },
            ]
            response(id, { tools })
            return
          }
          case 'settings.skills.list': {
            response(id, {
              skills,
              directories: [
                'D:/20114/CSharp/SoufflePet/.agents/skills',
                'C:/Users/20114/.souffle/skills',
              ],
            })
            return
          }
          case 'settings.skills.setEnabled': {
            const skill = skills.find((item) => item.name === payload.name)
            if (skill) skill.enabled = payload.enabled === true
            response(id, skill ?? null)
            return
          }
          case 'settings.skills.openFolder': {
            response(id, null)
            return
          }
          case 'settings.skills.detail': {
            const skill = skills.find((item) => item.name === payload.name)
            response(id, skill ? { ...skill, content: `# ${skill.name}\n\n${skill.description}` } : null)
            return
          }
          case 'settings.skills.delete': {
            const index = skills.findIndex((item) => item.name === payload.name)
            if (index < 0) {
              fail(id, 'not_found', '技能不存在')
              return
            }
            skills.splice(index, 1)
            response(id, null)
            return
          }
          case 'settings.plugins.list': {
            response(id, {
              plugins,
              installDir: 'C:/Users/20114/.souffle/plugins',
            })
            return
          }
          case 'settings.plugins.setEnabled': {
            const plugin = plugins.find((item) => item.id === payload.id)
            if (plugin) plugin.state = payload.enabled === true ? 'enabled' : 'disabled'
            response(id, plugin ?? null)
            return
          }
          case 'settings.plugins.getConfigSchema': {
            response(id, {
              fields: [
                {
                  key: 'typingDelayMs',
                  label: '输入延迟（毫秒）',
                  description: '逐字输入时的间隔',
                  kind: 'number',
                  value: 18,
                },
                {
                  key: 'allowClipboard',
                  label: '允许读写剪贴板',
                  kind: 'boolean',
                  value: true,
                },
                {
                  key: 'mode',
                  label: '输入模式',
                  kind: 'select',
                  options: ['逐字', '整段粘贴'],
                  value: '逐字',
                },
              ],
              config: {},
            })
            return
          }
          case 'settings.plugins.saveConfig': {
            response(id, plugins[0] ?? null)
            return
          }
          case 'settings.plugins.import': {
            response(id, { success: true, message: '已导入示例插件（mock）', pluginId: 'mock-import' })
            return
          }
          case 'settings.tasks.list': {
            response(id, { tasks, logs: taskLogs })
            return
          }
          case 'settings.tasks.save': {
            const input = payload as unknown as TaskInputDto
            const index = tasks.findIndex((task) => task.id === input.id)
            const next: TaskDto = {
              ...input,
              id: input.id ?? newId('task'),
              weekdays: input.weekdays ?? [],
              dayOfMonth: input.dayOfMonth ?? 1,
              intervalMinutes: input.intervalMinutes ?? 60,
              completed: false,
              nextRunAt: iso(-60 * 12),
            }
            if (index >= 0) tasks[index] = next
            else tasks = [...tasks, next]
            response(id, next)
            return
          }
          case 'settings.tasks.delete': {
            tasks = tasks.filter((task) => task.id !== payload.id)
            response(id, { tasks })
            return
          }
          case 'settings.tasks.setEnabled': {
            const task = tasks.find((item) => item.id === payload.id)
            if (task) task.enabled = payload.enabled === true
            response(id, task ?? null)
            return
          }
          case 'settings.tasks.runNow': {
            response(id, null)
            return
          }
          case 'settings.tasks.nextRun': {
            response(id, { nextRunAt: iso(-60 * 12) })
            return
          }
          case 'settings.tasks.clearLogs': {
            taskLogs = []
            response(id, null)
            return
          }
          case 'settings.models.list': {
            response(id, {
              models: live2dModels,
              activeIndex: live2dModels.findIndex((model) => model.active),
            })
            return
          }
          case 'settings.models.importFolder':
          case 'settings.models.importArchive': {
            response(id, { models: live2dModels, message: '已导入示例模型（mock）' })
            return
          }
          case 'settings.models.remove': {
            const index = Number(payload.index ?? -1)
            if (index >= 0 && index < live2dModels.length) live2dModels.splice(index, 1)
            response(id, {
              models: live2dModels,
              activeIndex: Math.max(0, live2dModels.findIndex((model) => model.active)),
            })
            return
          }
          case 'settings.models.setActive': {
            const index = Number(payload.index ?? -1)
            live2dModels.forEach((model, modelIndex) => {
              model.active = modelIndex === index
            })
            response(id, null)
            return
          }
          case 'settings.models.validate': {
            response(id, { ok: true, message: '模型文件完整' })
            return
          }
          case 'settings.models.update': {
            const index = Number(payload.index ?? -1)
            const model = live2dModels[index]
            if (!model) {
              fail(id, 'not_found', '模型不存在')
              return
            }
            if (typeof payload.watermarkPartId === 'string') model.watermarkPartId = payload.watermarkPartId
            if (typeof payload.gameExpression === 'string') model.gameExpression = payload.gameExpression
            if (typeof payload.musicExpression === 'string') model.musicExpression = payload.musicExpression
            response(id, {
              models: live2dModels,
              activeIndex: live2dModels.findIndex((item) => item.active),
              message: `已保存「${model.name}」的模型参数`,
            })
            return
          }
          case 'nav.goto': {
            response(id, null)
            return
          }
          default: {
            fail(id, 'unknown_method', `mock 未实现方法：${method}`)
          }
        }
      }, 45)
    },
    dispose() {
      for (const timer of streamTimers.values()) window.clearInterval(timer)
      streamTimers.clear()
    },
  }

  function summaryOf(id: string, title: string, workspace: WorkspaceDto | null): SessionSummaryDto {
    return {
      id,
      title,
      workspacePath: workspace?.path,
      workspaceName: workspace?.name,
      createdAt: iso(),
      updatedAt: iso(),
      messageCount: 0,
      modelKey: MODELS[0].key,
    }
  }

  return host
}

export function mockScenarioFromUrl(): string | null {
  try {
    return new URLSearchParams(window.location.search).get('scenario')
  } catch {
    return null
  }
}

/** 截图/调试用：从 ?mode=light&modePreference=light 打开浅色，默认深色。 */
export function mockModeFromUrl(): Pick<MockHostOptions, 'mode' | 'modePreference'> {
  try {
    const params = new URLSearchParams(window.location.search)
    const rawMode = params.get('mode')
    const mode = rawMode === 'light' ? 'light' : rawMode === 'dark' ? 'dark' : undefined
    const rawPreference = params.get('modePreference')
    const modePreference =
      rawPreference === 'light' || rawPreference === 'dark' || rawPreference === 'system'
        ? rawPreference
        : undefined
    return { mode, modePreference }
  } catch {
    return {}
  }
}
