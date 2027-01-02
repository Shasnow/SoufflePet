// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import type { ChatMessageDto } from '@/bridge/contracts'

/** 一轮里最终回复之前至少有这么多条消息才值得折叠：单条中间消息本身已经可折叠。 */
const MinProcessMessages = 2

export interface TimelineMessage {
  type: 'message'
  /** 虚拟列表 key，直接沿用消息 id。 */
  key: string
  message: ChatMessageDto
  /** 原始消息下标：会话目录跳转用它，与虚拟列表下标无关。 */
  index: number
}

export interface TimelineProcess {
  type: 'process'
  /** 分组 key：由首条中间消息 id 派生，消息增删时保持稳定。 */
  key: string
  messages: ChatMessageDto[]
  /** 分组首条消息的原始下标。 */
  startIndex: number
}

export type TimelineItem = TimelineMessage | TimelineProcess

/** 最终回复：该轮最后一条有正文的助手消息；中间的工具间正文不算。 */
function isFinalAnswer(message: ChatMessageDto): boolean {
  return message.kind === 'assistant' && message.text.trim().length > 0
}

function pushMessages(
  timeline: TimelineItem[],
  messages: ChatMessageDto[],
  start: number,
  end: number,
): void {
  for (let index = start; index < end; index++) {
    const message = messages[index]
    timeline.push({ type: 'message', key: message.id, message, index })
  }
}

function emitProcessRange(
  timeline: TimelineItem[],
  messages: ChatMessageDto[],
  start: number,
  end: number,
): void {
  if (end - start < MinProcessMessages) {
    pushMessages(timeline, messages, start, end)
    return
  }

  timeline.push({
    type: 'process',
    key: `process:${messages[start].id}`,
    messages: messages.slice(start, end),
    startIndex: start,
  })
}

function emitSegment(
  timeline: TimelineItem[],
  messages: ChatMessageDto[],
  start: number,
  end: number,
  finished: boolean,
): void {
  if (start >= end) return

  let finalAnswer = -1
  for (let index = end - 1; index >= start; index--) {
    if (isFinalAnswer(messages[index])) {
      finalAnswer = index
      break
    }
  }

  // 用户消息与 notice 都是本轮的开头：notice 独立成轮，既不算过程，也不并入前一轮
  const firstKind = messages[start].kind
  const processStart = firstKind === 'user' || firstKind === 'notice' ? start + 1 : start
  if (!finished || finalAnswer < 0) {
    pushMessages(timeline, messages, start, end)
    return
  }

  pushMessages(timeline, messages, start, processStart)
  emitProcessRangeExcludingFiles(timeline, messages, processStart, finalAnswer)
  pushMessages(timeline, messages, finalAnswer, end)
}

/** 展示类消息（show_file 插入的文件气泡）不属于过程，始终留在组外可见。 */
function isShownFile(message: ChatMessageDto): boolean {
  return message.kind === 'attachment'
}

/** 折叠 [start, end)，但遇到展示文件时断开：文件气泡单独留在时间线上，前后的过程各自成组。 */
function emitProcessRangeExcludingFiles(
  timeline: TimelineItem[],
  messages: ChatMessageDto[],
  start: number,
  end: number,
): void {
  let rangeStart = start
  for (let index = start; index < end; index++) {
    if (!isShownFile(messages[index])) continue
    emitProcessRange(timeline, messages, rangeStart, index)
    pushMessages(timeline, messages, index, index + 1)
    rangeStart = index + 1
  }
  emitProcessRange(timeline, messages, rangeStart, end)
}

/**
 * 把消息流切成可直接渲染的时间线：每条用户消息或 notice 开启一轮，已结束的轮次里
 * 最终回复之前的中间过程合并成一个可折叠分组。
 * notice（平台提醒 / 系统提示）独立成轮，始终可见；生成中的最后一轮不成组，
 * 保证用户能看到实时思考与工具进度。
 */
export function buildTimeline(messages: ChatMessageDto[], generating: boolean): TimelineItem[] {
  const timeline: TimelineItem[] = []
  let start = 0
  for (let index = 0; index <= messages.length; index++) {
    const kind = messages[index]?.kind
    const isBoundary = index === messages.length || kind === 'user' || kind === 'notice'
    if (!isBoundary) continue

    // 后面还有分段起点说明这一轮已经结束；最后一段要看是否仍在生成
    const finished = index < messages.length || !generating
    emitSegment(timeline, messages, start, index, finished)
    start = index
  }

  return timeline
}

/** 折叠条文案：优先给出思考 / 工具条数，避免只显示一个笼统的总数。 */
export function describeProcess(group: TimelineProcess): string {
  const reasoning = group.messages.filter((message) => message.kind === 'reasoning').length
  const tools = group.messages.filter((message) => message.kind === 'tool').length

  const parts: string[] = []
  if (reasoning > 0) parts.push(`思考 ${reasoning}`)
  if (tools > 0) parts.push(`工具 ${tools}`)
  if (parts.length > 0) return `过程 · ${parts.join(' · ')}`

  return `过程 · ${group.messages.length} 条中间记录`
}
