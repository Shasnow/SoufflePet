// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { Paperclip } from 'lucide-react'
import { useEffect, useRef, useState, type DragEvent } from 'react'
import { invoke } from '@/bridge/client'
import type {
  AttachmentDto,
  ChatHistoryPageDto,
  ChatMessageDto,
  ChatSnapshotDto,
  ContextUsageDto,
  SessionRewindDto,
} from '@/bridge/contracts'
import { useAppStore } from '@/stores/appStore'
import { useChatStore } from '@/stores/chatStore'
import { useSessionStore } from '@/stores/sessionStore'
import { useToastStore } from '@/stores/toastStore'
import { GlobalUsageButton } from '@/ui/Usage'
import { Popover } from '@/ui/Popover'
import { formatCompactTokens } from '@/ui/format'
import { chatRoute, navigate } from '@/app/router'
import { Composer } from './Composer'
import { MessageList } from './MessageList'
import { WelcomeHero } from './WelcomeHero'

/** 拖拽附件上限：与宿主 ChatRpc 的校验保持一致。 */
const MaxDropFiles = 20
const MaxDropFileBytes = 20 * 1024 * 1024
const MaxDropTotalBytes = 40 * 1024 * 1024
/** 分块大小：base64 后约 171 KB，仍在桥接 256 KB 载荷契约内。 */
const UploadChunkBytes = 128 * 1024

function hasFilePayload(event: DragEvent): boolean {
  return Array.from(event.dataTransfer.types).includes('Files')
}

/** 页面拿不到本地路径，只能把字节转成 base64 交给宿主落盘。 */
async function toBase64(blob: Blob): Promise<string> {
  const bytes = new Uint8Array(await blob.arrayBuffer())
  let binary = ''
  const chunk = 0x8000
  for (let offset = 0; offset < bytes.length; offset += chunk) {
    binary += String.fromCharCode(...bytes.subarray(offset, offset + chunk))
  }
  return btoa(binary)
}

/** 分块上传一个文件，返回宿主侧的上传 id。 */
async function uploadFile(sessionId: string, file: File): Promise<string> {
  const { uploadId } = await invoke<{ uploadId: string }>('chat.attach.begin', {
    sessionId,
    name: file.name,
    size: file.size,
  })
  for (let offset = 0; offset < file.size; offset += UploadChunkBytes) {
    await invoke('chat.attach.chunk', {
      uploadId,
      data: await toBase64(file.slice(offset, offset + UploadChunkBytes)),
    })
  }
  return uploadId
}

/**
 * 上下文占用：显示口径由宿主给出（服务端实测，或还没实测时的估算/锚定值），分母是模型窗口。
 * 数据由宿主在请求组装后、每轮响应结束后、压缩后与切换模型时推送；
 * 未实测的值前面加 ≈，点击水位条可展开来源明细。
 */
const PART_LABELS: Record<string, string> = {
  system: '系统提示词',
  tools: '工具定义',
  chat: '对话历史',
  files: '读取的文件',
  results: '工具结果',
  upstream: '服务端额外开销',
}

/** 分项明细弹层：按 token 从大到小列出来源，每条给总量、占比条与最大的几条明细。 */
function ContextUsageParts({ usage, used }: { usage: ContextUsageDto; used: number }) {
  const parts = [...(usage.parts ?? [])].sort((left, right) => right.tokens - left.tokens)
  return (
    <div className="flex w-64 flex-col gap-2">
      <div className="flex items-center justify-between text-[11px] text-text-3">
        <span>上下文构成</span>
        <span>{usage.counted ? '服务端实测' : '估算，响应后校准'}</span>
      </div>
      {parts.map((part) => {
        const ratio = used > 0 ? part.tokens / used : 0
        return (
          <div key={part.kind} className="context-part">
            <div className="flex items-center justify-between gap-2 text-[11px]">
              <span className="truncate text-text-2">{PART_LABELS[part.kind] ?? part.kind}</span>
              <span className="flex-none tabular-nums text-text-3">
                {formatCompactTokens(part.tokens)} · {Math.round(ratio * 100)}%
              </span>
            </div>
            <span className="mt-1 block h-1 overflow-hidden rounded-full bg-surface-3" aria-hidden="true">
              <span className="block h-full rounded-[inherit] bg-accent" style={{ width: `${ratio * 100}%` }} />
            </span>
            {part.items.length > 0 && (
              <div className="mt-1 flex flex-col gap-0.5">
                {part.items.slice(0, 4).map((item) => (
                  <div
                    key={`${item.name}-${item.tokens}`}
                    className="flex items-center justify-between gap-2 text-[11px] text-text-3"
                  >
                    <span className="truncate">
                      {item.count && item.count > 1 ? `${item.name} ×${item.count}` : item.name}
                    </span>
                    <span className="flex-none tabular-nums">{formatCompactTokens(item.tokens)}</span>
                  </div>
                ))}
              </div>
            )}
          </div>
        )
      })}
    </div>
  )
}

function ContextUsageMeter({ usage }: { usage?: ContextUsageDto | null }) {
  if (!usage) return null
  // 显示口径：宿主给的 tokens（实测或估算），没有时退回实测字段
  const used = usage.tokens ?? usage.inputTokens ?? null
  const counted = usage.counted === true
  const ratio = used != null && usage.windowTokens > 0 ? Math.min(1, used / usage.windowTokens) : 0
  const percent = used != null ? `${Math.round(ratio * 100)}%` : '—'
  // 变色与自动压缩同一口径：由宿主给出触发线（窗口 90% 减去为输出预留的 token），
  // 前端不再自己算 90%，否则压缩实际先于变色发生、黄条永远看不到
  const hot = used != null && usage.triggerTokens > 0 && used >= usage.triggerTokens
  const meter = (
    <div
      className={`context-usage inline-flex min-w-0 items-center gap-1.5 text-[11px] tabular-nums whitespace-nowrap ${
        hot ? 'text-warning' : 'text-text-3'
      }`}
      title={
        counted
          ? '上下文占用 = 系统提示词 + 工具定义 + 历史；取服务端报告的实际输入 token；达到触发线时自动压缩'
          : '上下文占用 = 系统提示词 + 工具定义 + 历史；当前是估算值（≈），服务端返回用量后自动校准；达到触发线时自动压缩'
      }
      aria-label={`上下文占用 ${percent}`}
    >
      <span>上下文</span>
      <span className="h-1 w-14 flex-none overflow-hidden rounded-full bg-surface-3" aria-hidden="true">
        <span
          className={`block h-full max-w-full rounded-[inherit] transition-[width] duration-200 ease-[ease] ${
            hot ? 'bg-warning' : 'bg-accent'
          }`}
          style={{ width: `${ratio * 100}%` }}
        />
      </span>
      <span className="context-usage-text">
        {used != null ? `${counted ? '' : '≈'}${formatCompactTokens(used)} / ` : '— / '}
        {formatCompactTokens(usage.windowTokens)} · {percent}
      </span>
    </div>
  )

  // 没有分项（刚启动、还没组装过请求）时不弹空浮层
  if (!usage.parts?.length) return meter
  return (
    <Popover side="top" align="end" trigger={meter}>
      <ContextUsageParts usage={usage} used={used ?? 0} />
    </Popover>
  )
}

export function ChatPage({ sessionId }: { sessionId?: string }) {
  const activeId = useSessionStore((state) => state.activeId)
  const setActive = useSessionStore((state) => state.setActive)
  const setChatActive = useChatStore((state) => state.setActive)
  const upsertSnapshot = useChatStore((state) => state.upsertSnapshot)
  const applyOps = useChatStore((state) => state.applyOps)
  const prependMessages = useChatStore((state) => state.prependMessages)
  const setDraft = useChatStore((state) => state.setDraft)
  const usage = useAppStore((state) => state.usage)
  const pushToast = useToastStore((state) => state.push)
  const [loading, setLoading] = useState(false)
  const [missing, setMissing] = useState(false)
  const [loadingOlder, setLoadingOlder] = useState(false)
  const loadingOlderRef = useRef(false)
  // 当前翻页请求所属的会话：切换会话后旧请求的 finally 不能清掉新会话的加载态
  const loadingOlderSessionRef = useRef<string | null>(null)
  const [dragging, setDragging] = useState(false)
  const dragDepth = useRef(0)
  /** 等待确认回滚的用户消息；null 表示没有弹窗。 */
  const [rewindTarget, setRewindTarget] = useState<ChatMessageDto | null>(null)
  const [rollingBack, setRollingBack] = useState(false)
  // 已经向宿主确认过的会话：切换会话必须重新 open 一次，让宿主的活动会话与路由一致；
  // 用 ref 去重，避免 upsertSnapshot 引起的重渲染再次触发 open。
  const openedRef = useRef<string | null>(null)
  // 响应归属判断用 ref 而不是单次 effect 的闭包标记：开发模式 StrictMode 会执行
  // 挂载 → 清理 → 再挂载，闭包标记会被清理置为失效，而第二次 effect 又因 openedRef 去重不再
  // 发请求，导致 session.open 的响应被丢弃、页面永远停在骨架屏。
  const mountedRef = useRef(true)
  const targetRef = useRef<string | null>(null)

  const targetId = sessionId ?? activeId ?? null
  const storedChat = useChatStore((state) =>
    targetId ? state.bySession[targetId] ?? null : null,
  )
  // 切走的会话只留轻量壳（消息已释放）：按未加载处理，等 session.open 的快照回来再渲染，
  // 避免闪出空对话或把上一份消息当成本次的
  const evicted = useChatStore((state) => (targetId ? Boolean(state.evicted[targetId]) : false))
  const chat = evicted ? null : storedChat

  useEffect(() => {
    mountedRef.current = true
    return () => {
      mountedRef.current = false
    }
  }, [])

  useEffect(() => {
    targetRef.current = targetId
    if (!targetId) return
    setActive(targetId)
    setChatActive(targetId)
    // 切换会话时丢弃上一页的加载态；已发出的请求只影响它自己的会话
    setLoadingOlder(false)
    loadingOlderRef.current = false
    loadingOlderSessionRef.current = null
    if (openedRef.current === targetId) return
    openedRef.current = targetId

    setLoading(true)
    setMissing(false)
    invoke<ChatSnapshotDto>('session.open', { sessionId: targetId })
      .then((snapshot) => {
        if (!mountedRef.current || targetRef.current !== targetId) return
        upsertSnapshot(snapshot)
        setLoading(false)
        if (!sessionId) navigate(chatRoute(targetId), true)
      })
      .catch((error) => {
        if (!mountedRef.current || targetRef.current !== targetId) return
        // 允许下次重试同一个会话
        openedRef.current = null
        setLoading(false)
        setMissing(true)
        pushToast({ level: 'error', text: `打开会话失败：${error instanceof Error ? error.message : String(error)}` })
      })
  }, [targetId, sessionId, setActive, setChatActive, upsertSnapshot, pushToast])

  if (!targetId) {
    return (
      <div className="flex h-full flex-col items-center justify-center gap-2 bg-surface-1 p-6 text-center text-text-2">
        <div className="text-[16px] font-[650] text-text-1">还没有会话</div>
        <div>在侧栏点「新会话」开始。</div>
      </div>
    )
  }

  if (!chat && loading) {
    return (
      <div className="relative flex min-h-0 flex-1 flex-col" aria-busy="true" data-chat-root>
        <div className="message-list p-6">
          <div className="mx-auto flex max-w-190 flex-col gap-3.5">
            <div className="skeleton h-12 w-[62%]" />
            <div className="skeleton h-24 w-[86%]" />
            <div className="skeleton h-16 w-[54%] self-end" />
          </div>
        </div>
      </div>
    )
  }

  if (!chat) {
    return (
      <div className="flex h-full flex-col items-center justify-center gap-2 bg-surface-1 p-6 text-center text-text-2">
        <div className="text-[16px] font-[650] text-text-1">{missing ? '会话不存在' : '正在加载会话…'}</div>
        {missing ? (
          <button
            type="button"
            className="btn btn-sm"
            onClick={() => navigate(chatRoute(activeId ?? undefined), true)}
          >
            返回当前会话
          </button>
        ) : null}
      </div>
    )
  }

  const empty = chat.messages.length === 0

  /** 向前翻页：带上当前第一条消息作为游标，每次取 50 条追加到列表最前。 */
  const loadOlder = () => {
    const first = chat.messages[0]
    if (!first || !chat.hasMoreMessages || loadingOlderRef.current) return

    const requestSessionId = chat.sessionId
    loadingOlderRef.current = true
    loadingOlderSessionRef.current = requestSessionId
    setLoadingOlder(true)
    invoke<ChatHistoryPageDto>('session.history', {
      sessionId: requestSessionId,
      before: first.id,
      limit: 50,
    })
      .then((page) => prependMessages(requestSessionId, page.messages, page.hasMore))
      .catch((error) => {
        pushToast({
          level: 'error',
          text: `加载更早的消息失败：${error instanceof Error ? error.message : String(error)}`,
        })
      })
      .finally(() => {
        // 期间切到别的会话时，这个请求的完成不能改动当前会话的守卫与提示
        if (loadingOlderSessionRef.current !== requestSessionId) return
        loadingOlderRef.current = false
        loadingOlderSessionRef.current = null
        setLoadingOlder(false)
      })
  }

  const addDroppedFiles = async (files: File[]) => {
    if (files.length === 0) return
    if (files.length > MaxDropFiles) {
      pushToast({ level: 'error', text: `一次最多添加 ${MaxDropFiles} 个文件。` })
      return
    }
    if (files.some((file) => file.size === 0 && file.type === '')) {
      pushToast({ level: 'error', text: '暂不支持拖拽文件夹，请拖入文件。' })
      return
    }
    if (files.some((file) => file.size > MaxDropFileBytes)) {
      pushToast({ level: 'error', text: '单个文件不能超过 20 MB。' })
      return
    }
    if (files.reduce((sum, file) => sum + file.size, 0) > MaxDropTotalBytes) {
      pushToast({ level: 'error', text: '一次拖入的文件总大小不能超过 40 MB。' })
      return
    }

    try {
      // 桥梁单条载荷 256 KB：整文件一次性 base64 传不过去，按 128 KB 分块
      const uploads: string[] = []
      for (const file of files) uploads.push(await uploadFile(chat.sessionId, file))

      const result = await invoke<{ attachments: AttachmentDto[]; added: number }>('chat.attach.finish', {
        sessionId: chat.sessionId,
        uploads,
      })
      applyOps(chat.sessionId, [{ op: 'attachments', attachments: result.attachments }])
      pushToast({ level: 'success', text: `已添加 ${result.added} 个附件` })
    } catch (error) {
      pushToast({
        level: 'error',
        text: `添加附件失败：${error instanceof Error ? error.message : String(error)}`,
      })
    }
  }

  const handleDragEnter = (event: DragEvent<HTMLDivElement>) => {
    if (!hasFilePayload(event)) return
    event.preventDefault()
    dragDepth.current += 1
    setDragging(true)
  }

  const handleDragOver = (event: DragEvent<HTMLDivElement>) => {
    if (!hasFilePayload(event)) return
    event.preventDefault()
    event.dataTransfer.dropEffect = 'copy'
  }

  const handleDragLeave = (event: DragEvent<HTMLDivElement>) => {
    if (!hasFilePayload(event)) return
    dragDepth.current = Math.max(0, dragDepth.current - 1)
    if (dragDepth.current === 0) setDragging(false)
  }

  const handleDrop = (event: DragEvent<HTMLDivElement>) => {
    if (!hasFilePayload(event)) return
    event.preventDefault()
    dragDepth.current = 0
    setDragging(false)
    void addDroppedFiles(Array.from(event.dataTransfer.files))
  }

  const confirmRewind = async () => {
    const target = rewindTarget
    if (!target) return

    setRollingBack(true)
    try {
      const result = await invoke<SessionRewindDto>('chat.rewind', {
        sessionId: chat.sessionId,
        turnTime: target.time,
      })
      setRewindTarget(null)
      setDraft(chat.sessionId, result.draft)
      pushToast({ level: 'success', text: result.message })
    } catch (error) {
      pushToast({
        level: 'error',
        text: `回滚失败：${error instanceof Error ? error.message : String(error)}`,
      })
    } finally {
      setRollingBack(false)
    }
  }

  return (
    <div
      className="relative flex min-h-0 flex-1 animate-[fade-in_160ms_ease] flex-col"
      data-chat-root
      onDragEnter={handleDragEnter}
      onDragOver={handleDragOver}
      onDragLeave={handleDragLeave}
      onDrop={handleDrop}
    >
      {dragging ? (
        <div
          className="pointer-events-none absolute inset-0 z-40 flex animate-[fade-in_120ms_ease] items-center justify-center rounded-md border-2 border-dashed border-accent bg-[color-mix(in_oklch,var(--surface-0)_55%,transparent)] backdrop-blur-[2px]"
          aria-hidden="true"
        >
          <div className="flex animate-[pop-in_140ms_ease] flex-col items-center gap-1.5 rounded-md border border-line bg-surface-2 px-7.5 py-5.5 text-text-2 shadow-2">
            <Paperclip size={22} />
            <strong className="text-[14px] font-semibold text-text-1">松开以添加附件</strong>
            <span className="text-[12px] text-text-3">图片、文本与常见文档，单个不超过 20 MB</span>
          </div>
        </div>
      ) : null}
      {empty ? (
        <WelcomeHero chat={chat} />
      ) : (
        <>
          <MessageList
            key={`messages-${chat.sessionId}`}
            sessionId={chat.sessionId}
            messages={chat.messages}
            generating={chat.generating}
            hasMore={chat.hasMoreMessages ?? false}
            loadingOlder={loadingOlder}
            onLoadOlder={loadOlder}
            onRewind={setRewindTarget}
          />
          <Composer key={`composer-${chat.sessionId}`} chat={chat} />
          <div className="mx-auto flex w-full max-w-(--composer-max) items-center justify-center gap-3 px-6 pt-1.5 pb-2.5 text-[11px] text-text-3">
            <ContextUsageMeter usage={chat.contextUsage} />
            <GlobalUsageButton usage={usage} />
          </div>
        </>
      )}
      {rewindTarget ? (
        <div className="fixed inset-0 z-[80] flex animate-[fade-in_120ms_ease] items-center justify-center bg-[color-mix(in_oklch,var(--surface-0)_60%,transparent)] p-6 backdrop-blur-[2px]">
          <div
            className="dialog w-full max-w-[380px] animate-[pop-in_140ms_ease] rounded-lg border border-line p-4 text-text-1 shadow-2"
            role="dialog"
            aria-modal="true"
            aria-labelledby="rewind-title"
          >
            <div id="rewind-title" className="text-[14px] font-semibold">
              回滚到此处？
            </div>
            <div className="mt-1.5 text-[12.5px] leading-relaxed text-text-2">
              会删除这条消息及其之后的所有对话，并把工作区文件还原到该轮提问之前；
              这条提问的文本会回填到输入框。回滚无法撤销。
            </div>
            <div className="mt-4 flex justify-end gap-2">
              <button
                type="button"
                className="btn btn-sm"
                disabled={rollingBack}
                onClick={() => setRewindTarget(null)}
              >
                取消
              </button>
              <button
                type="button"
                className="btn btn-primary btn-sm"
                disabled={rollingBack}
                onClick={() => void confirmRewind()}
              >
                {rollingBack ? '回滚中…' : '回滚'}
              </button>
            </div>
          </div>
        </div>
      ) : null}
    </div>
  )
}
