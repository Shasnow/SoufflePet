// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { useVirtualizer } from '@tanstack/react-virtual'
import { ArrowDown } from 'lucide-react'
import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import type { ChatMessageDto } from '@/bridge/contracts'
import { ChatOutline } from './ChatOutline'
import { MessageItem } from './MessageItem'
import { ProcessGroup } from './ProcessGroup'
import { buildTimeline } from './processGroups'

interface MessageListProps {
  sessionId: string
  messages: ChatMessageDto[]
  generating: boolean
  /** 当前列表之前还有更早的消息（会话历史分页加载）。 */
  hasMore?: boolean
  loadingOlder?: boolean
  onLoadOlder?: () => void
  /** 用户消息的回滚入口（以消息时间为边界）。 */
  onRollback?: (message: ChatMessageDto) => void
}

export function MessageList({
  sessionId,
  messages,
  generating,
  hasMore = false,
  loadingOlder = false,
  onLoadOlder,
  onRollback,
}: MessageListProps) {
  const parentRef = useRef<HTMLDivElement>(null)
  const contentRef = useRef<HTMLDivElement>(null)
  // 是否跟随最新消息。用 ref 而非 state，避免测量引起的滚动事件把跟随状态误判掉。
  const followRef = useRef(true)
  // 最近一次程序化贴底的时间，用于忽略由布局变化触发的瞬时滚动事件。
  const lastPinRef = useRef(0)
  // 加载更早一页前的视口位置：新消息插到最前后按高度差还原，避免列表突然跳动。
  const prependAnchorRef = useRef<{ scrollHeight: number; scrollTop: number } | null>(null)
  const prevFirstIdRef = useRef(messages[0]?.id)
  const [atBottom, setAtBottom] = useState(true)
  // 已手动展开的过程分组：仅当前界面有效，切换会话（组件重挂载）后回到默认折叠
  const [expandedGroups, setExpandedGroups] = useState<ReadonlySet<string>>(() => new Set())
  const timeline = useMemo(() => buildTimeline(messages, generating), [messages, generating])
  const lastMessage = messages[messages.length - 1]
  const lastLength = lastMessage?.text.length ?? 0

  const virtualizer = useVirtualizer({
    count: timeline.length,
    getScrollElement: () => parentRef.current,
    estimateSize: () => 104,
    overscan: 8,
    getItemKey: (index) => timeline[index]?.key ?? index,
  })

  const setFollow = (next: boolean) => {
    followRef.current = next
    setAtBottom(next)
  }

  const pinToBottom = () => {
    const element = parentRef.current
    if (!element) return
    lastPinRef.current = performance.now()
    element.scrollTop = element.scrollHeight
  }

  const scrollToBottom = (behavior: ScrollBehavior = 'auto') => {
    const element = parentRef.current
    if (!element || messages.length === 0) return
    setFollow(true)
    if (behavior === 'smooth') {
      element.scrollTo({ top: element.scrollHeight, behavior })
      return
    }
    pinToBottom()
  }

  const toggleGroup = (key: string) => {
    setExpandedGroups((current) => {
      const next = new Set(current)
      if (next.has(key)) next.delete(key)
      else next.add(key)
      return next
    })
  }

  const expandGroup = (key: string) => {
    setExpandedGroups((current) => (current.has(key) ? current : new Set(current).add(key)))
  }

  const jumpToMessage = (index: number) => {
    setFollow(false)
    // 原始消息下标与虚拟列表下标不再一致：先找到目标所在的时间线项
    const timelineIndex = timeline.findIndex((item) =>
      item.type === 'process'
        ? index >= item.startIndex && index < item.startIndex + item.messages.length
        : item.index === index,
    )
    if (timelineIndex < 0) return

    const target = timeline[timelineIndex]
    // 跳进折叠区时先展开，否则滚动到的位置只有一条「过程」标题
    if (target.type === 'process') expandGroup(target.key)
    virtualizer.scrollToIndex(timelineIndex, { align: 'start', behavior: 'smooth' })
  }

  /**
   * 滚动到接近顶部时向前翻页。记录加载前的滚动尺寸，等新消息插入后按高度差还原视口。
   * allowFollowing 用于内容不足一屏的场景（此时跟随状态仍是 true，但需要补下一页撑出滚动条）。
   */
  const maybeLoadOlder = (allowFollowing = false) => {
    if (!hasMore || loadingOlder) return
    if (followRef.current && !allowFollowing) return
    const element = parentRef.current
    if (!element || element.scrollTop > 120) return
    prependAnchorRef.current = { scrollHeight: element.scrollHeight, scrollTop: element.scrollTop }
    onLoadOlder?.()
  }

  useLayoutEffect(() => {
    // 向前加载的一页插到最前后，用加载前的高度差还原滚动位置；
    // 跟随状态下随后的贴底逻辑会把视口重新拉回最新内容。
    const element = parentRef.current
    const anchor = prependAnchorRef.current
    const firstId = messages[0]?.id
    const prepended = anchor !== null && firstId !== prevFirstIdRef.current
    prevFirstIdRef.current = firstId
    if (!element || !anchor || !prepended) return
    prependAnchorRef.current = null
    element.scrollTop = anchor.scrollTop + (element.scrollHeight - anchor.scrollHeight)
  }, [messages])

  useEffect(() => {
    // 消息不足以撑满一屏时没有滚动事件，主动补下一页，保证能继续向前翻。
    if (!hasMore || loadingOlder) return
    const element = parentRef.current
    if (element && element.scrollHeight <= element.clientHeight) maybeLoadOlder(true)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [messages.length, hasMore, loadingOlder])

  useLayoutEffect(() => {
    // 打开会话时先跳到末项（虚拟列表按需渲染），再统一交给 ResizeObserver 贴底。
    // 会话切换由父组件 key 强制重新挂载。
    if (messages.length > 0) {
      virtualizer.scrollToIndex(messages.length - 1, { align: 'end' })
    }
    const frame = window.requestAnimationFrame(() => pinToBottom())
    return () => window.cancelAnimationFrame(frame)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  useLayoutEffect(() => {
    // 消息增删或流式文本增长时贴底。虚拟列表的高度是异步测量出来的，
    // 一次新增多个气泡时估算高度与实际不符，直接按内容高度贴底更可靠。
    if (!followRef.current) return
    pinToBottom()
    const frame = window.requestAnimationFrame(() => {
      if (followRef.current) pinToBottom()
    })
    return () => window.cancelAnimationFrame(frame)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [messages.length, lastLength])

  useEffect(() => {
    // 内容高度随测量/图片加载等变化时继续贴底，保证视口始终停在最新内容处。
    const element = parentRef.current
    const content = contentRef.current
    if (!element) return
    const observer = new ResizeObserver(() => {
      if (followRef.current) pinToBottom()
    })
    observer.observe(element)
    if (content) observer.observe(content)
    return () => observer.disconnect()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  return (
    <div className="relative flex min-h-0 flex-1">
      <div
        className="message-list"
        ref={parentRef}
        onScroll={(event) => {
          const element = event.currentTarget
          const distance = element.scrollHeight - element.scrollTop - element.clientHeight
          if (distance < 24) {
            if (!followRef.current) setFollow(true)
            else setAtBottom(true)
            return
          }
          maybeLoadOlder()
          // 刚贴过底时的滚动事件多由高度测量引起，不视为用户主动上滚。
          if (performance.now() - lastPinRef.current < 200) return
          if (followRef.current) setFollow(false)
        }}
        onWheel={(event) => {
          // 用户主动上滚时立即停止跟随，避免流式输出时被反复拉回底部。
          const element = event.currentTarget
          if (event.deltaY < 0 && followRef.current && element.scrollHeight > element.clientHeight) {
            setFollow(false)
          }
        }}
      >
        <div className="mx-auto w-full max-w-(--content-max) px-6 animate-[fade-in_160ms_ease]" ref={contentRef}>
          <div style={{ height: virtualizer.getTotalSize(), position: 'relative' }}>
            {virtualizer.getVirtualItems().map((virtualItem) => {
              const item = timeline[virtualItem.index]
              if (!item) return null
              const isUserMessage = item.type === 'message' && item.message.kind === 'user'
              return (
                <div
                  key={item.key}
                  data-index={virtualItem.index}
                  ref={virtualizer.measureElement}
                  // 新一轮提问前多留一点空，让「问—答—追问」的段落感更清楚
                  className={virtualItem.index > 0 && isUserMessage ? 'pt-3' : undefined}
                  style={{
                    position: 'absolute',
                    top: 0,
                    left: 0,
                    width: '100%',
                    transform: `translateY(${virtualItem.start}px)`,
                  }}
                >
                  {item.type === 'process' ? (
                    <ProcessGroup
                      sessionId={sessionId}
                      group={item}
                      expanded={expandedGroups.has(item.key)}
                      generating={generating}
                      onToggle={() => toggleGroup(item.key)}
                    />
                  ) : (
                    <MessageItem
                      sessionId={sessionId}
                      message={item.message}
                      generating={generating}
                      onRollback={onRollback}
                      streaming={
                        generating &&
                        item.message.kind === 'assistant' &&
                        item.message.id === lastMessage?.id
                      }
                    />
                  )}
                </div>
              )
            })}
          </div>
        </div>
      </div>
      <ChatOutline messages={messages} onJump={jumpToMessage} />
      {loadingOlder ? (
        <div className="pointer-events-none absolute top-3 left-1/2 z-10 -translate-x-1/2 animate-[pop-in_140ms_ease] rounded-full border border-line bg-surface-2 px-3 py-1 text-[12px] text-text-3 shadow-1">
          正在加载更早的消息…
        </div>
      ) : null}
      {!atBottom ? (
        <button
          type="button"
          className="absolute bottom-4.5 left-1/2 z-10 inline-flex h-7 -translate-x-1/2 animate-[slide-up_160ms_ease] items-center gap-1.25 rounded-full border border-line-strong bg-surface-2 px-2.5 text-[12px] text-text-2 shadow-1 transition-[background-color,color] duration-120 ease-[ease] hover:bg-surface-3 hover:text-text-1"
          onClick={() => scrollToBottom('smooth')}
        >
          <ArrowDown size={13} />
          回到最新
        </button>
      ) : null}
    </div>
  )
}