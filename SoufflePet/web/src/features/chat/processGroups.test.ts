// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { describe, expect, it } from 'vitest'
import type { ChatMessageDto } from '@/bridge/contracts'
import { buildTimeline, describeProcess, type TimelineProcess } from './processGroups'

const time = '2026-12-16T10:00:00.000Z'

function message(id: string, kind: ChatMessageDto['kind'], text = ''): ChatMessageDto {
  return { id, kind, text, time }
}

/** 一轮完整对话：用户 → 思考 → 工具 ×2 → 最终回复。 */
function completedTurn(): ChatMessageDto[] {
  return [
    message('u1', 'user', '帮我看看'),
    message('r1', 'reasoning', '先读文件'),
    message('t1', 'tool', '读取完成'),
    message('t2', 'tool', '修改完成'),
    message('a1', 'assistant', '已经改好了'),
  ]
}

describe('buildTimeline', () => {
  it('把已结束轮次的中间过程折成一组，最终回复留在组外', () => {
    const timeline = buildTimeline(completedTurn(), false)

    expect(timeline).toHaveLength(3)
    expect(timeline[0]).toMatchObject({ type: 'message', index: 0 })
    expect(timeline[1].type).toBe('process')
    expect(timeline[2]).toMatchObject({ type: 'message', index: 4 })

    const process = timeline[1] as TimelineProcess
    expect(process.startIndex).toBe(1)
    expect(process.key).toBe('process:r1')
    expect(process.messages.map((item) => item.id)).toEqual(['r1', 't1', 't2'])
    expect(describeProcess(process)).toBe('过程 · 思考 1 · 工具 2')
  })

  it('生成中的最后一轮保持原样，不折叠过程', () => {
    const timeline = buildTimeline(completedTurn(), true)

    expect(timeline).toHaveLength(5)
    expect(timeline.every((item) => item.type === 'message')).toBe(true)
  })

  it('前面已结束的轮折叠，当前生成中的轮保持展开', () => {
    const timeline = buildTimeline(
      [
        message('u1', 'user', '第一问'),
        message('r1', 'reasoning', '想一想'),
        message('t1', 'tool', '跑一下'),
        message('a1', 'assistant', '第一答'),
        message('u2', 'user', '第二问'),
        message('r2', 'reasoning', '再想想'),
        message('t2', 'tool', '再跑一下'),
      ],
      true,
    )

    expect(timeline.map((item) => item.type)).toEqual([
      'message', // u1
      'process', // r1 + t1
      'message', // a1
      'message', // u2
      'message', // r2
      'message', // t2
    ])
  })

  it('没有最终回复的轮次不成组', () => {
    const timeline = buildTimeline(
      [
        message('u1', 'user', '问一下'),
        message('r1', 'reasoning', '想一想'),
        message('t1', 'tool', '失败了'),
      ],
      false,
    )

    expect(timeline.every((item) => item.type === 'message')).toBe(true)
  })

  it('最终回复前只有一条消息时不成组', () => {
    const timeline = buildTimeline(
      [message('u1', 'user', '问一下'), message('r1', 'reasoning', '想一想'), message('a1', 'assistant', '答')],
      false,
    )

    expect(timeline.every((item) => item.type === 'message')).toBe(true)
  })

  it('最终回复之后的通知不进入分组', () => {
    const timeline = buildTimeline(
      [
        message('u1', 'user', '问一下'),
        message('r1', 'reasoning', '想一想'),
        message('t1', 'tool', '跑一下'),
        message('a1', 'assistant', '答'),
        message('n1', 'notice', '已压缩上下文'),
      ],
      false,
    )

    expect(timeline.map((item) => item.type)).toEqual(['message', 'process', 'message', 'message'])
    expect(timeline[3]).toMatchObject({ type: 'message', index: 4 })
  })

  it('平台提醒作为本轮提问保持可见，其后的思考与工具照常折叠', () => {
    const timeline = buildTimeline(
      [
        message('p1', 'notice', 'QQ 群里有人问：今晚吃啥'),
        message('r1', 'reasoning', '想一想'),
        message('t1', 'tool', '查一下'),
        message('a1', 'assistant', '吃面'),
      ],
      false,
    )

    expect(timeline.map((item) => item.type)).toEqual(['message', 'process', 'message'])
    expect(timeline[0]).toMatchObject({ type: 'message', index: 0 })
    expect(timeline[2]).toMatchObject({ type: 'message', index: 3 })
  })

  it('notice 独立成轮，不并入前一轮的过程', () => {
    const timeline = buildTimeline(
      [
        message('u1', 'user', '问一下'),
        message('r1', 'reasoning', '第一步'),
        message('t1', 'tool', '先跑'),
        message('n1', 'notice', '命令执行完毕'),
        message('r2', 'reasoning', '第二步'),
        message('t2', 'tool', '再跑'),
        message('a1', 'assistant', '答'),
      ],
      false,
    )

    expect(timeline.map((item) => item.type)).toEqual([
      'message', // u1、r1、t1：该轮没有最终回复，不成组
      'message',
      'message',
      'message', // n1 独立成轮
      'process', // r2 + t2
      'message', // a1
    ])
    expect((timeline[4] as TimelineProcess).messages.map((item) => item.id)).toEqual(['r2', 't2'])
  })

  it('notice 前的中间回复不会被吞进后一轮的过程', () => {
    const timeline = buildTimeline(
      [
        message('u1', 'user', '问一下'),
        message('r1', 'reasoning', '第一步'),
        message('t1', 'tool', '先跑'),
        message('a1', 'assistant', '第一段回复'),
        message('n1', 'notice', '命令执行完毕'),
        message('r2', 'reasoning', '第二步'),
        message('t2', 'tool', '再跑'),
        message('a2', 'assistant', '答'),
      ],
      false,
    )

    expect(timeline.map((item) => item.type)).toEqual([
      'message', // u1
      'process', // r1 + t1
      'message', // a1
      'message', // n1
      'process', // r2 + t2
      'message', // a2
    ])
    expect((timeline[2] as { index: number }).index).toBe(3)
  })

  it('轮内自动压缩的进度提示与摘要一起收进过程', () => {
    const timeline = buildTimeline(
      [
        message('u1', 'user', '问一下'),
        message('c1', 'progress', '正在压缩上下文…'),
        message('c2', 'progress', '已压缩上下文：保留最近 1 轮原文'),
        message('s1', 'summary', '摘要正文'),
        message('r1', 'reasoning', '想一想'),
        message('t1', 'tool', '跑一下'),
        message('a1', 'assistant', '答'),
      ],
      false,
    )

    expect(timeline.map((item) => item.type)).toEqual(['message', 'process', 'message'])
    expect((timeline[1] as TimelineProcess).messages.map((item) => item.id)).toEqual([
      'c1',
      'c2',
      's1',
      'r1',
      't1',
    ])
  })

  it('show_file 展示的文件气泡不进入过程分组，前后过程各自成组', () => {
    const timeline = buildTimeline(
      [
        message('u1', 'user', '看看这个文件'),
        message('r1', 'reasoning', '找一下'),
        message('t1', 'tool', '展示文件'),
        message('f1', 'attachment', ''),
        message('t2', 'tool', '读一下'),
        message('t3', 'tool', '改一下'),
        message('a1', 'assistant', '好了'),
      ],
      false,
    )

    expect(timeline.map((item) => item.type)).toEqual([
      'message', // u1
      'process', // r1 + t1
      'message', // f1：文件气泡留在组外
      'process', // t2 + t3
      'message', // a1
    ])
    expect((timeline[1] as TimelineProcess).messages.map((item) => item.id)).toEqual(['r1', 't1'])
    expect(timeline[2]).toMatchObject({ type: 'message', index: 3 })
    expect((timeline[3] as TimelineProcess).messages.map((item) => item.id)).toEqual(['t2', 't3'])
    expect(timeline[4]).toMatchObject({ type: 'message', index: 6 })
  })

  it('文件气泡两侧只剩单条过程消息时不成组，文件气泡仍可见', () => {
    const timeline = buildTimeline(
      [
        message('u1', 'user', '看看这个文件'),
        message('t1', 'tool', '展示文件'),
        message('f1', 'attachment', ''),
        message('t2', 'tool', '读一下'),
        message('a1', 'assistant', '好了'),
      ],
      false,
    )

    expect(timeline.map((item) => item.type)).toEqual(['message', 'message', 'message', 'message', 'message'])
    expect(timeline[2]).toMatchObject({ type: 'message', index: 2 })
  })

  it('最终回复之后的文件气泡照常可见', () => {
    const timeline = buildTimeline(
      [
        message('u1', 'user', '看看这个文件'),
        message('r1', 'reasoning', '找一下'),
        message('t1', 'tool', '展示文件'),
        message('a1', 'assistant', '好了'),
        message('f1', 'attachment', ''),
      ],
      false,
    )

    expect(timeline.map((item) => item.type)).toEqual(['message', 'process', 'message', 'message'])
    expect(timeline[3]).toMatchObject({ type: 'message', index: 4 })
  })

  it('没有思考与工具时用中间记录数描述', () => {
    const process: TimelineProcess = {
      type: 'process',
      key: 'process:x',
      messages: [message('x', 'plugin-ui', '插件界面'), message('y', 'attachment', '附件')],
      startIndex: 0,
    }

    expect(describeProcess(process)).toBe('过程 · 2 条中间记录')
  })
})
