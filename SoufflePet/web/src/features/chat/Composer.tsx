// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { FileText, Image as ImageIcon, Paperclip, Send, Square, Terminal, X } from 'lucide-react'
import { useEffect, useId, useMemo, useRef, useState } from 'react'
import { invoke } from '@/bridge/client'
import type {
  AttachmentDto,
  ChatSnapshotDto,
  SlashArgumentDto,
  SlashCommandDto,
  SlashCommandResultDto,
} from '@/bridge/contracts'
import { useAppStore } from '@/stores/appStore'
import { useChatStore } from '@/stores/chatStore'
import { useSlashPaletteStore } from '@/stores/slashPaletteStore'
import { useToastStore } from '@/stores/toastStore'
import { MentionPicker, mentionOptionId, type MentionEntry } from './MentionPicker'
import { ModelPicker } from './ModelPicker'
import { PluginUi, PluginUiSlot } from './PluginUi'
import { ReasoningPicker } from './ReasoningPicker'
import { slashOptionId, SlashCommandMenu } from './SlashCommandMenu'
import {
  argumentView,
  commandListView,
  commandText,
  defaultSuggestionIndex,
  draftAfterPick,
  findCommand,
  findSkill,
  handleSlashKey,
  hostArgumentSuggestions,
  parseSlashInput,
  resolveSlashView,
  skillInvocationText,
  SLASH_TRIGGER,
  startsWithSlashTrigger,
  useSlashCommands,
  useSlashSkills,
  type SlashSuggestion,
  type SlashView,
} from './slashCommands'
import { WorkspacePicker } from './WorkspacePicker'

interface ComposerProps {
  chat: ChatSnapshotDto
  hero?: boolean
}

/** 正在输入的 @ 引用片段：query 是 @ 之后、光标之前的文本。 */
interface MentionToken {
  query: string
  start: number
  end: number
}

/** 找出光标前正在输入的 @ 引用；@ 必须在行首或空白之后，且之后不能有空白。 */
function findMentionToken(value: string, caret: number): MentionToken | null {
  const before = value.slice(0, caret)
  const at = before.lastIndexOf('@')
  if (at < 0) return null
  if (at > 0 && !/\s/.test(before[at - 1])) return null
  const query = before.slice(at + 1)
  if (/\s/.test(query)) return null
  return { query, start: at, end: caret }
}

/** 把字节数格式化成附件副标题里的可读大小。 */
function formatSize(bytes?: number): string {
  if (bytes === undefined || !Number.isFinite(bytes) || bytes < 0) return ''
  if (bytes < 1024) return `${Math.round(bytes)} B`
  const units = ['KB', 'MB', 'GB']
  let value = bytes / 1024
  let index = 0
  while (value >= 1024 && index < units.length - 1) {
    value /= 1024
    index += 1
  }
  return `${value < 10 ? value.toFixed(1) : Math.round(value)} ${units[index]}`
}

/** 文件胶囊第二行：扩展名 · 大小，例如「LOG · 33.9 KB」。 */
function attachmentMeta(name: string, size?: number): string {
  const dot = name.lastIndexOf('.')
  const extension = dot > 0 && dot < name.length - 1 ? name.slice(dot + 1).toUpperCase() : 'FILE'
  const readable = formatSize(size)
  return readable ? `${extension} · ${readable}` : extension
}

/** 从按钮 / 消息操作菜单唤起的命令面板状态：null 表示没打开，command 为空表示在选命令。 */
interface DetachedPalette {
  command: SlashCommandDto | null
}

export function Composer({ chat, hero = false }: ComposerProps) {
  const petName = useAppStore((state) => state.pet.name)
  const pluginUiSlots = useAppStore((state) => state.pluginUiSlots)
  // 全局插槽在任意会话都显示；会话级插槽只在该会话显示
  const matchesSession = (slot: { sessionId?: string | null }) =>
    !slot.sessionId || slot.sessionId === chat.sessionId
  const leadingSlots = pluginUiSlots.filter(
    (slot) => slot.slot === 'composer.leading' && matchesSession(slot),
  )
  const panelSlots = pluginUiSlots.filter(
    (slot) => slot.slot === 'composer.panel' && slot.sessionId === chat.sessionId,
  )
  const setDraft = useChatStore((state) => state.setDraft)
  const applyOps = useChatStore((state) => state.applyOps)
  const pushToast = useToastStore((state) => state.push)
  const paletteRequest = useSlashPaletteStore((state) => state.request)
  const clearPaletteRequest = useSlashPaletteStore((state) => state.clear)
  const commands = useSlashCommands()
  const textareaRef = useRef<HTMLTextAreaElement>(null)
  const composerRef = useRef<HTMLDivElement>(null)
  const composing = useRef(false)
  const draftTimer = useRef<number | null>(null)
  // 等待同步给宿主的草稿：卸载（切换会话）时补发一次，避免最后 100ms 的输入丢失
  const pendingDraft = useRef<string | null>(null)
  const sessionId = chat.sessionId
  const skills = useSlashSkills(sessionId, chat.workspace?.path)
  const [mention, setMention] = useState<MentionToken | null>(null)
  const [mentionEntries, setMentionEntries] = useState<MentionEntry[]>([])
  const [mentionIndex, setMentionIndex] = useState(0)
  const [mentionLoading, setMentionLoading] = useState(false)
  const mentionRequest = useRef(0)
  // 命令面板：输入框里的「/」自动唤起；按钮 / 消息操作菜单用 detached 直接唤起
  const [detached, setDetached] = useState<DetachedPalette | null>(null)
  const [slashDismissed, setSlashDismissed] = useState(false)
  // 用户主动移动的高亮位置，连同「移动时看到的那份候选」一起记；
  // 候选一变（换命令、改过滤词、命令目录异步到达）就对不上，自动回落到默认位置。
  const [slashNav, setSlashNav] = useState<{ key: string; index: number } | null>(null)
  // 两个浮层的 id：输入框用 aria-controls 指向它们，aria-activedescendant 指到当前候选
  const slashListboxId = useId()
  const mentionListboxId = useId()

  useEffect(() => {
    const textarea = textareaRef.current
    if (!textarea) return
    textarea.style.height = 'auto'
    textarea.style.height = `${Math.min(160, Math.max(46, textarea.scrollHeight))}px`
  }, [chat.draft])

  useEffect(() => {
    return () => {
      if (draftTimer.current !== null) window.clearTimeout(draftTimer.current)
      if (pendingDraft.current !== null) {
        void invoke('chat.draft', { sessionId, text: pendingDraft.current }).catch(() => undefined)
      }
    }
  }, [sessionId])

  useEffect(() => {
    if (!mention) {
      setMentionEntries([])
      return
    }

    const seq = ++mentionRequest.current
    setMentionLoading(true)
    // 输入时逐字查询：防抖后再问宿主，避免每个字符一次 RPC
    const timer = window.setTimeout(() => {
      void invoke<{ entries: MentionEntry[] }>('chat.mention.search', { sessionId, query: mention.query })
        .then((result) => {
          if (mentionRequest.current !== seq) return
          setMentionEntries(result.entries)
          setMentionIndex(0)
        })
        .catch(() => {
          if (mentionRequest.current === seq) setMentionEntries([])
        })
        .finally(() => {
          if (mentionRequest.current === seq) setMentionLoading(false)
        })
    }, 120)

    return () => window.clearTimeout(timer)
  }, [mention, sessionId])

  // 消息操作菜单等入口请求打开命令面板：只响应本会话的请求
  useEffect(() => {
    if (!paletteRequest) return
    if (paletteRequest.sessionId !== sessionId) return
    clearPaletteRequest()
    setSlashDismissed(false)
    setDetached({ command: null })
  }, [paletteRequest, sessionId, clearPaletteRequest])

  const baseSlashView = useMemo<SlashView | null>(() => {
    if (detached) {
      return detached.command
        ? argumentView(commands, detached.command, chat)
        : commandListView(commands, skills)
    }
    if (slashDismissed) return null
    return resolveSlashView(commands, chat, chat.draft, skills)
  }, [detached, slashDismissed, commands, skills, chat])

  // 自由文本参数的命令（目前是 /rewind）：参数候选统一由宿主 `chat.command.arguments` 给出。
  // 任何命令只要声明 argumentKind = text，就自动走这条通用链路，界面不需要为某条命令写特例。
  const [hostArguments, setHostArguments] = useState<SlashArgumentDto[]>([])
  const hostArgumentCommand = baseSlashView?.command?.argumentKind === 'text'
    ? baseSlashView.command.name
    : null
  useEffect(() => {
    if (!hostArgumentCommand) return

    let cancelled = false
    void invoke<{ suggestions: SlashArgumentDto[] }>('chat.command.arguments', {
      sessionId,
      command: hostArgumentCommand,
    })
      .then((result) => {
        if (!cancelled) setHostArguments(result?.suggestions ?? [])
      })
      .catch(() => {
        if (!cancelled) setHostArguments([])
      })
    return () => {
      cancelled = true
    }
  }, [hostArgumentCommand, sessionId])

  const slashView = useMemo<SlashView | null>(() => {
    if (!baseSlashView || baseSlashView.command?.argumentKind !== 'text') return baseSlashView
    return {
      ...baseSlashView,
      suggestions: hostArgumentSuggestions(hostArguments, baseSlashView.query),
    }
  }, [baseSlashView, hostArguments])

  /**
   * @ 面板与命令面板浮在同一位置（.composer 的 left/right/bottom 完全一致），
   * 同时渲染会整块重叠，键盘又会作用在「被挡住」的那个。这里让它们互斥：
   * 命令优先——草稿以 / 开头时（如 /model @src）只显示命令面板，
   * @ 引用必须等命令面板关闭后才生效。渲染与键盘分支共用这个派生值，保证一致。
   */
  const showMention = mention !== null && slashView === null

  /**
   * 斜杠面板当前高亮项：**派生值**，不是 state。
   *
   * 参数阶段的默认高亮落在「当前值」上（已选中的模型），这样面板一打开直接按
   * Enter 只会重新确认当前状态，不会静默切到列表第一项。默认位置随候选实时算出来，
   * 用户 ↑↓ / 悬停后的位置才记进 slashNav。
   *
   * 早先这里是 `useState(0)` + `useEffect(() => setSlashIndex(defaultIndex))`：候选一变，
   * 下标要等 effect flush 才更新。命令目录是异步拉取的，首帧 commands 为空、/model 落进
   * 「没有这条命令」分支（默认 0），目录到达后的那一帧里 DOM 已经有 m2 候选，但 effect 还没跑，
   * 此时回车就会读到旧下标 0 → 执行成 models[0]，静默换掉模型。测试里表现为偶发失败
   *（连跑 5 次挂 1 次，约 1s 的 waitFor 超时），真实使用中也是同一处隐患。
   * 改成派生后不存在「DOM 已更新、下标还没同步」的窗口。
   */
  const suggestionKey = slashView?.suggestions.map((item) => `${item.kind}:${item.value}`).join('|') ?? ''
  const slashIndex = slashNav !== null && slashNav.key === suggestionKey
    ? slashNav.index
    : defaultSuggestionIndex(slashView)
  const setSlashIndex = (index: number) => setSlashNav({ key: suggestionKey, index })

  // 当前高亮候选的 id：输入框（combobox）用 aria-activedescendant 指过去，
  // 焦点始终留在输入框里，读屏据此播报「当前选中了哪一项」。
  const slashActiveOptionId = slashView && slashView.suggestions.length > 0
    ? slashOptionId(slashListboxId, Math.min(slashIndex, slashView.suggestions.length - 1))
    : undefined
  const mentionActiveOptionId = showMention && mentionEntries.length > 0
    ? mentionOptionId(mentionListboxId, Math.min(mentionIndex, mentionEntries.length - 1))
    : undefined
  // detached 时焦点在面板自身，activedescendant 由面板自己维护，输入框不再声明展开
  const popupOpen = detached === null && (slashView !== null || showMention)
  // 命令面板即使没有候选也会渲染 listbox；@ 面板在「搜索中 / 无匹配」时只有空态提示，
  // 此时不声明 aria-controls，避免指向不存在的 id。
  const popupId = slashView
    ? slashListboxId
    : showMention && mentionEntries.length > 0
      ? mentionListboxId
      : undefined
  const popupActiveId = slashView ? slashActiveOptionId : showMention ? mentionActiveOptionId : undefined

  // 点面板与输入卡以外的地方收起 detached 面板（输入框触发的面板由失焦收起）
  useEffect(() => {
    if (!detached) return
    const onPointerDown = (event: PointerEvent) => {
      const target = event.target
      if (target instanceof Node && composerRef.current?.contains(target)) return
      setDetached(null)
    }
    document.addEventListener('pointerdown', onPointerDown, true)
    return () => document.removeEventListener('pointerdown', onPointerDown, true)
  }, [detached])

  const syncDraft = (value: string) => {
    setDraft(sessionId, value)
    pendingDraft.current = value
    if (draftTimer.current !== null) window.clearTimeout(draftTimer.current)
    draftTimer.current = window.setTimeout(() => {
      draftTimer.current = null
      pendingDraft.current = null
      void invoke('chat.draft', { sessionId, text: value }).catch(() => undefined)
    }, 100)
  }

  /**
   * 执行一条命令：结果用 toast 呈现。
   * 命令来自输入框时**提交那一刻就清空输入框**（两端一起清）：命令也可能跑很久
   * （`/compact` 要把整段历史总结一遍，宿主侧不设超时），等结果回来再清等于把输入框占住，
   * 用户既没法输入下一条，看着也像命令没发出去。
   * 失败时若输入框还是空的，把命令文本填回去，方便改一下重试。
   * 来自消息操作菜单 / 工具栏按钮时不动当前草稿（那段文字跟命令无关）。
   */
  const executeCommand = async (text: string, options?: { clearDraftOnSuccess?: boolean }) => {
    const input = text.trim()
    if (!input) return

    const clearDraftOnSuccess = options?.clearDraftOnSuccess !== false
    setDetached(null)
    setSlashDismissed(true)
    // 执行命令就等于离开输入联想：清掉 @ 状态，否则草稿被清空后
    // mentionEntries 为空的浮层会残留（send() 里已有同样的清理）
    setMention(null)
    setMentionEntries([])
    // 命令来自输入框时，草稿往往就是刚敲进去的命令文本：先掐掉还没发出的草稿同步，
    // 否则它会在命令执行之后才把旧命令写回宿主，把宿主的清空覆盖掉。
    // 消息菜单 / 工具栏按钮触发的命令（clearDraftOnSuccess=false）草稿是普通文本，
    // 不能掐 timer，否则这段草稿永远同步不到宿主。
    if (clearDraftOnSuccess && draftTimer.current !== null) {
      window.clearTimeout(draftTimer.current)
      draftTimer.current = null
    }

    // 提交即清空：清页面侧的同时同步给宿主，免得命令跑到一半推快照又把旧命令带回来。
    // 宿主不再碰草稿，期间用户输入的新内容不会被命令结果冲掉。
    const submitted = input
    const restoreDraft = () => {
      const current = useChatStore.getState().bySession[sessionId]
      if (current && current.draft.length === 0) syncDraft(submitted)
    }

    if (clearDraftOnSuccess) syncDraft('')

    try {
      const result = await invoke<SlashCommandResultDto>(
        'chat.command.execute',
        {
          sessionId,
          text: input,
        },
        // 命令可能跑很久：/compact 要把整段历史总结一遍，宿主侧不设超时。
        // 用默认的 30 秒会在压缩途中误报失败。真正的取消归宿主（/stop），这里只负责等结果。
        0,
      )
      if (!result) return
      // skipped = 命令没做任何改动但也不是错误（列出模型、无需压缩、用户取消）：按提示呈现
      pushToast({
        level: result.skipped ? 'info' : result.ok ? 'success' : 'error',
        text: result.message,
      })
      if (!result.ok && !result.skipped && clearDraftOnSuccess) restoreDraft()
    } catch (error) {
      pushToast({ level: 'error', text: `命令执行失败：${error instanceof Error ? error.message : String(error)}` })
      if (clearDraftOnSuccess) restoreDraft()
    }
  }

  /**
   * 选中一条候选：命令需要参数时先写回输入框（detached 面板则留在面板里选参数），
   * 不需要参数或选中的是参数值时立即执行。
   */
  const pickSlash = (suggestion: SlashSuggestion) => {
    const command = slashView?.command ?? suggestion.command ?? null
    // 面板由按钮 / 消息菜单唤起时不碰输入框里的草稿
    const fromInput = detached === null

    // 技能不是内置命令：写回「/技能名 」进入任务输入阶段，回车时再交给模型执行。
    // 从 detached 面板（工具栏 / 消息菜单）选择时不能覆盖用户已写的草稿，把原内容当作技能任务。
    if (suggestion.kind === 'skill') {
      setDetached(null)
      const task = fromInput ? '' : chat.draft.trim()
      syncDraft(
        task.length > 0
          ? `${SLASH_TRIGGER}${suggestion.value} ${task}`
          : `${SLASH_TRIGGER}${suggestion.value} `,
      )
      // 从 detached 面板选技能时焦点原先在面板里，收起后交给输入框继续补任务
      textareaRef.current?.focus()
      return
    }

    if (suggestion.kind === 'command') {
      const target = suggestion.command ?? null
      if (!target || target.argumentKind === 'none') {
        void executeCommand(commandText(target, suggestion), { clearDraftOnSuccess: fromInput })
        return
      }

      // 自由文本参数没有候选：只补全到「/命令 」，把焦点交回输入框继续写参数
      if (target.argumentKind === 'text') {
        setDetached(null)
        syncDraft(draftAfterPick(target, suggestion))
        textareaRef.current?.focus()
        return
      }

      if (detached) {
        setDetached({ command: target })
        return
      }

      syncDraft(draftAfterPick(target, suggestion))
      return
    }

    // 自由文本命令的参数候选只负责补全：写回输入框，回车再执行，避免一步直接回滚
    if (suggestion.kind === 'argument' && command?.argumentKind === 'text') {
      setDetached(null)
      syncDraft(commandText(command, suggestion))
      textareaRef.current?.focus()
      return
    }

    void executeCommand(commandText(command, suggestion), { clearDraftOnSuccess: fromInput })
  }

  const closeSlash = () => {
    setDetached(null)
    setSlashDismissed(true)
  }

  const send = async () => {
    if (chat.generating) {
      try {
        await invoke('chat.stop', { sessionId })
      } catch (error) {
        pushToast({ level: 'error', text: `停止失败：${error instanceof Error ? error.message : String(error)}` })
      }
      return
    }

    const text = chat.draft.trim()
    if (!text && chat.attachments.length === 0) return

    // 输入框里是一条已知命令时执行命令，而不是把命令文本发给模型
    const parsed = parseSlashInput(text)
    if (parsed && findCommand(commands, parsed.name)) {
      await executeCommand(text)
      return
    }

    // 「/技能名 任务」不是宿主命令：转成一句明确的技能指令发给模型，
    // 由模型按系统提示词调用 read_skill 读取正文后执行。
    const skill = parsed ? findSkill(skills, parsed.name) : null
    const outgoing = skill ? skillInvocationText(skill.name, parsed?.argument ?? '') : text

    setMention(null)
    try {
      await invoke('chat.send', {
        sessionId,
        text: outgoing,
        attachmentIds: chat.attachments.map((attachment) => attachment.id),
      })
      // 宿主没有 draft 增量 op：发送成功后在页面侧立即清空，避免旧草稿留在输入框
      if (draftTimer.current !== null) {
        window.clearTimeout(draftTimer.current)
        draftTimer.current = null
      }
      pendingDraft.current = null
      setDraft(sessionId, '')
    } catch (error) {
      pushToast({ level: 'error', text: `发送失败：${error instanceof Error ? error.message : String(error)}` })
    }
  }

  const attach = async (mode: 'pick' | 'paste') => {
    try {
      const result = await invoke<{ attachments: AttachmentDto[] }>(
        mode === 'pick' ? 'chat.attach.pick' : 'chat.attach.paste',
        { sessionId },
      )
      applyOps(sessionId, [{ op: 'attachments', attachments: result.attachments }])
    } catch (error) {
      pushToast({ level: 'error', text: `添加附件失败：${error instanceof Error ? error.message : String(error)}` })
    }
  }

  const removeAttachment = async (id: string) => {
    try {
      const result = await invoke<{ attachments: AttachmentDto[] }>('chat.attach.remove', { sessionId, id })
      applyOps(sessionId, [{ op: 'attachments', attachments: result.attachments }])
    } catch (error) {
      pushToast({ level: 'error', text: `移除附件失败：${error instanceof Error ? error.message : String(error)}` })
    }
  }

  const removeLast = () => {
    const last = chat.attachments[chat.attachments.length - 1]
    if (last) void removeAttachment(last.id)
  }

  /** 把选中的候选替换掉 @ 片段：文件补一个空格收尾，目录保留列表继续往下钻。 */
  const pickMention = (entry: MentionEntry) => {
    if (!mention) return
    const inserted = `@${entry.path}${entry.isDirectory ? '/' : ' '}`
    const next = `${chat.draft.slice(0, mention.start)}${inserted}${chat.draft.slice(mention.end)}`
    syncDraft(next)

    const caret = mention.start + inserted.length
    setMention(entry.isDirectory ? { query: `${entry.path}/`, start: mention.start, end: caret } : null)

    const textarea = textareaRef.current
    if (!textarea) return
    window.requestAnimationFrame(() => {
      textarea.focus()
      textarea.setSelectionRange(caret, caret)
    })
  }

  const canSend = chat.draft.trim().length > 0 || chat.attachments.length > 0 || chat.generating
  // 只有草稿（还没有任何消息）的会话可以选择工作区；开聊后工作区固定，
  // 避免会话目录与工具的工作目录跟着来回搬
  const canPickWorkspace = chat.messages.length === 0
  // 声明在输入卡上方插槽（composer.panel）的插件界面：内联在输入卡上方，不占消息流位置
  const panelMessages = useMemo(
    () =>
      chat.messages.filter(
        (message) => message.kind === 'plugin-ui' && message.pluginUi?.view.slot === 'composer.panel',
      ),
    [chat.messages],
  )

  return (
    <div className="composer-wrap mx-auto w-full max-w-(--composer-max) flex-none px-6" ref={composerRef}>
      {panelSlots.map((slot) => (
        <div
          key={slot.entryId}
          className="mb-2.5 rounded-lg border border-line bg-surface-2 px-3.5 py-2.5 text-text-1 shadow-1"
        >
          <PluginUiSlot entry={slot} />
        </div>
      ))}
      {panelMessages.map((message) =>
        message.pluginUi ? (
          <PluginUi key={message.id} sessionId={sessionId} state={message.pluginUi} variant="panel" />
        ) : null,
      )}

      {canPickWorkspace ? (
        <div className="composer-context mb-2 flex flex-wrap items-center gap-1.5">
          <WorkspacePicker chat={chat} />
        </div>
      ) : null}

      {/* 输入卡：relative 是命令 / @ 浮层的定位基准，别删 */}
      <div
        className="relative rounded-lg border border-line-strong bg-surface-2 shadow-2 transition-[border-color,box-shadow] duration-120 ease-[ease] focus-within:border-accent-line focus-within:shadow-[var(--shadow-2),0_0_0_3px_var(--accent-soft)]"
        aria-busy={chat.generating}
      >
        {showMention ? (
          <MentionPicker
            listboxId={mentionListboxId}
            entries={mentionEntries}
            activeIndex={mentionIndex}
            loading={mentionLoading}
            onHover={setMentionIndex}
            onPick={pickMention}
          />
        ) : null}
        {slashView ? (
          <SlashCommandMenu
            listboxId={slashListboxId}
            view={slashView}
            activeIndex={slashIndex}
            detached={detached !== null}
            onHover={setSlashIndex}
            onMove={setSlashIndex}
            onPick={pickSlash}
            onClose={closeSlash}
          />
        ) : null}
        {chat.attachments.length > 0 ? (
          <div className="flex flex-wrap items-start gap-2 px-3 pt-2.5 pb-0.5">
            {chat.attachments.map((attachment) =>
              attachment.isImage ? (
                <span
                  key={attachment.id}
                  className="group/thumb relative h-12 w-12 flex-none overflow-hidden rounded-[10px] border border-line bg-surface-2"
                  title={attachment.name}
                >
                  {attachment.url ? (
                    <img className="block h-full w-full object-cover" src={attachment.url} alt={attachment.name} />
                  ) : (
                    <span className="grid h-full w-full place-items-center text-text-3">
                      <ImageIcon size={18} />
                    </span>
                  )}
                  <button
                    type="button"
                    className="absolute top-0.5 right-0.5 grid h-4 w-4 place-items-center rounded-full bg-surface-2 p-0 text-text-1 opacity-0 shadow-2 transition-opacity duration-120e-[ease] group-hover/thumb:opacity-100 focus-visible:opacity-100"
                    aria-label={`移除附件 ${attachment.name}`}
                    onClick={() => void removeAttachment(attachment.id)}
                  >
                    <X size={11} />
                  </button>
                </span>
              ) : (
                <span
                  key={attachment.id}
                  className="group/file inline-flex h-12 max-w-60 items-center gap-2 rounded-[10px] border border-line bg-surface-1 px-1.5"
                  title={attachment.path}
                >
                  <span className="grid h-8.5 w-8.5 flex-none place-items-center rounded-lg bg-surface-3 text-text-2">
                    <FileText size={16} />
                  </span>
                  <span className="flex min-w-0 flex-col gap-px">
                    <span className="overflow-hidden text-[12.5px] font-[550] text-ellipsis whitespace-nowrap text-text-1">
                      {attachment.name}
                    </span>
                    <span className="text-[10.5px] tracking-[0.02em] text-text-3">
                      {attachmentMeta(attachment.name, attachment.size)}
                    </span>
                  </span>
                  <button
                    type="button"
                    className="grid h-4.5 w-4.5 flex-none place-items-center rounded-full p-0 text-text-3 opacity-0 transition-opacity duration-120 ease-[ease] group-hover/file:opacity-100 hover:bg-surface-3 hover:text-text-1 focus-visible:opacity-100"
                    aria-label={`移除附件 ${attachment.name}`}
                    onClick={() => void removeAttachment(attachment.id)}
                  >
                    <X size={11} />
                  </button>
                </span>
              ),
            )}
          </div>
        ) : null}

        <textarea
          ref={textareaRef}
          className="block max-h-40 min-h-11.5 w-full resize-none bg-transparent px-3.5 pt-3.25 pb-1 text-[14px] leading-[1.6] text-text-1 outline-none placeholder:text-text-3"
          value={chat.draft}
          autoFocus={hero}
          placeholder={`和${petName}说点什么…（输入 / 唤起命令与技能）`}
          aria-label="输入消息"
          // combobox 模式：候选面板是 listbox，焦点始终留在输入框，用 aria-activedescendant 标记当前项
          role="combobox"
          aria-autocomplete="list"
          aria-haspopup="listbox"
          aria-expanded={popupOpen}
          aria-controls={popupId}
          aria-activedescendant={popupActiveId}
          onChange={(event) => {
            const value = event.target.value
            setSlashDismissed(false)
            syncDraft(value)
            // 命令输入（含 detached 面板打开）期间不点亮 @ 引用：否则草稿
            // /model @src 会留下 mention 状态，命令面板一关就突然弹出 @ 浮层，
            // 还会白跑一次 chat.mention.search。@ 与命令面板互斥，命令优先。
            if (startsWithSlashTrigger(value) || detached !== null) {
              setMention(null)
            } else {
              setMention(findMentionToken(value, event.target.selectionStart ?? value.length))
            }
          }}
          onCompositionStart={() => {
            composing.current = true
          }}
          onCompositionEnd={() => {
            composing.current = false
          }}
          onBlur={() => {
            setMention(null)
            // 只有输入框触发的面板跟着失焦关闭；按钮 / 消息菜单唤起的面板自己管理生命周期
            if (detached === null) setSlashDismissed(true)
          }}
          onKeyDown={(event) => {
            if (showMention && mentionEntries.length > 0 && !composing.current) {
              if (event.key === 'ArrowDown') {
                event.preventDefault()
                setMentionIndex((index) => (index + 1) % mentionEntries.length)
                return
              }
              if (event.key === 'ArrowUp') {
                event.preventDefault()
                setMentionIndex((index) => (index - 1 + mentionEntries.length) % mentionEntries.length)
                return
              }
              // 带修饰键的组合键不接管：Shift+Enter 换行、Shift+Tab 反向切焦点等保留原生行为
              if (
                (event.key === 'Enter' || event.key === 'Tab') &&
                !event.shiftKey &&
                !event.ctrlKey &&
                !event.altKey &&
                !event.metaKey
              ) {
                event.preventDefault()
                pickMention(mentionEntries[Math.min(mentionIndex, mentionEntries.length - 1)])
                return
              }
            }
            if (event.key === 'Escape' && showMention) {
              event.preventDefault()
              setMention(null)
              return
            }
            // 命令面板可见时（showMention=false）跳过上面的 @ 分支，键盘统一交给斜杠面板处理
            if (slashView && !composing.current) {
              // 自由文本参数的命令（目前是 /rewind）：参数面板列着候选时，回车确认高亮的那一项
              // 并直接执行——直接回滚到选中的检查点，而不是把无参命令发出去、只列出全部检查点。
              // Tab 仍只补全到输入框；没有候选（参数还没到、确实为空，或正在生成）时退回按回车发送。
              const plainEnter =
                event.key === 'Enter' && !event.shiftKey && !event.ctrlKey && !event.altKey && !event.metaKey
              if (plainEnter && slashView.command?.argumentKind === 'text') {
                event.preventDefault()
                if (!chat.generating) {
                  const suggestion = slashView.suggestions[Math.min(slashIndex, slashView.suggestions.length - 1)]
                  if (suggestion) {
                    void executeCommand(commandText(slashView.command ?? null, suggestion))
                    return
                  }
                }
                void send()
                return
              }
              const action = handleSlashKey(event, slashView, slashIndex)
              if (action) {
                event.preventDefault()
                if (action.type === 'move') setSlashIndex(action.index)
                else if (action.type === 'pick') pickSlash(action.suggestion)
                else closeSlash()
                return
              }
            }
            if (event.key === 'Enter' && !event.shiftKey && !composing.current) {
              event.preventDefault()
              void send()
              return
            }
            if (event.key === 'Backspace' && chat.draft.length === 0 && chat.attachments.length > 0) {
              event.preventDefault()
              removeLast()
            }
          }}
          onPaste={(event) => {
            const hasFile =
              Array.from(event.clipboardData.files).length > 0 ||
              Array.from(event.clipboardData.items).some((item) => item.kind === 'file')
            if (!hasFile) return
            event.preventDefault()
            void attach('paste')
          }}
        />

        <div className="composer-bar flex items-center gap-1 px-2 pt-1.5 pb-2">
          <button type="button" className="composer-tool" aria-label="添加附件" onClick={() => void attach('pick')}>
            <Paperclip size={15} />
          </button>
          {leadingSlots.map((slot) => (
            <PluginUiSlot key={slot.entryId} entry={slot} />
          ))}
          <button
            type="button"
            className="composer-tool composer-tool--compact aria-expanded:bg-surface-3 aria-expanded:text-text-1"
            aria-label="命令"
            title="命令"
            aria-haspopup="listbox"
            aria-expanded={detached !== null}
            aria-controls={detached ? slashListboxId : undefined}
            onClick={() => {
              setSlashDismissed(false)
              setDetached((current) => (current ? null : { command: null }))
            }}
          >
            <Terminal size={14} />
            <span className="tool-text">命令</span>
          </button>
          <span className="spacer" />
          {chat.generating ? (
            <span
              role="status"
              className="mr-1 hidden items-center gap-1.5 text-[11.5px] text-text-3 min-[560px]:inline-flex"
            >
              <span className="dot-pulse inline-flex gap-0.5">
                <span />
                <span />
                <span />
              </span>
              生成中
            </span>
          ) : null}
          <ModelPicker chat={chat} />
          <ReasoningPicker chat={chat} />
          <button
            type="button"
            className={`grid h-8.5 w-8.5 flex-none place-items-center rounded-[10px] text-on-accent [transition:background-color_120ms_ease,transform_80ms_ease] enabled:active:scale-[0.96] disabled:bg-surface-3 disabled:text-text-disabled ${
              chat.generating ? 'bg-danger enabled:hover:bg-danger-hover' : 'bg-accent enabled:hover:bg-accent-hover'
            }`}
            aria-label={chat.generating ? '停止生成' : '发送'}
            title={chat.generating ? '停止生成' : '发送'}
            disabled={!canSend}
            onClick={() => void send()}
          >
            {chat.generating ? <Square size={14} fill="currentColor" /> : <Send size={15} />}
          </button>
        </div>
      </div>
    </div>
  )
}
