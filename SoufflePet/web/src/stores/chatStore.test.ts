// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { describe, expect, it } from 'vitest'
import type { ChatMessageDto, ChatSnapshotDto } from '@/bridge/contracts'
import { mergeChatSnapshot, reduceChatOps } from './chatStore'

function message(id: string, text = ''): ChatMessageDto {
  return { id, kind: 'assistant', text, time: '2026-12-07T10:00:00.000Z' }
}

function snapshot(messages: ChatMessageDto[], hasMoreMessages = false): ChatSnapshotDto {
  return {
    sessionId: 's1',
    messages,
    draft: '',
    attachments: [],
    generating: false,
    models: [],
    selectedModelKey: null,
    approvalMode: 'manual',
    workspace: null,
    workspaces: [],
    usage: null,
    ask: null,
    hasMoreMessages,
  }
}

describe('chat store 历史分页', () => {
  it('msg:insert 按 beforeId 定位插入点，而不是使用宿主绝对下标', () => {
    // 前端只持有最新一页：绝对下标 248 在本地并不存在，但 beforeId 指向本地最后一条
    const next = reduceChatOps(snapshot([message('m51'), message('m52'), message('m53')]), [
      { op: 'msg:insert', index: 248, msg: message('tool'), beforeId: 'm53' },
    ])

    expect(next.messages.map((item) => item.id)).toEqual(['m51', 'm52', 'tool', 'm53'])
  })

  it('缺少 beforeId 时回退到夹取后的下标', () => {
    const next = reduceChatOps(snapshot([message('m51'), message('m52')]), [
      { op: 'msg:insert', index: 248, msg: message('tool') },
    ])

    expect(next.messages.map((item) => item.id)).toEqual(['m51', 'm52', 'tool'])
  })

  it('应用分页快照时保留已翻页加载的更早消息', () => {
    const loaded = snapshot([message('m1'), message('m2'), message('m3'), message('m4')])
    const incoming = snapshot([message('m3'), message('m4'), message('m5')], true)

    const merged = mergeChatSnapshot(loaded, incoming)

    expect(merged.messages.map((item) => item.id)).toEqual(['m1', 'm2', 'm3', 'm4', 'm5'])
    // 前段已经加载到底，合并后不需要再向前翻页
    expect(merged.hasMoreMessages).toBe(false)
  })

  it('宿主重新载入会话（消息 id 无重叠）时整体替换，避免重复', () => {
    const merged = mergeChatSnapshot(snapshot([message('old')]), snapshot([message('new')], true))

    expect(merged.messages.map((item) => item.id)).toEqual(['new'])
    expect(merged.hasMoreMessages).toBe(true)
  })

  it('session:reset 整体覆盖消息、草稿、用量与上下文', () => {
    const next = reduceChatOps(snapshot([message('old')], true), [
      {
        op: 'session:reset',
        draft: '第一轮',
        messages: [message('m1', '第一轮')],
        usage: { inputTokens: 10, outputTokens: 2, cachedInputTokens: 0 },
        contextUsage: { inputTokens: null, windowTokens: 100, triggerTokens: 80 },
      },
    ])

    expect(next.messages.map((item) => item.id)).toEqual(['m1'])
    expect(next.draft).toBe('第一轮')
    expect(next.usage?.inputTokens).toBe(10)
    expect(next.contextUsage?.windowTokens).toBe(100)
    expect(next.generating).toBe(false)
    expect(next.hasMoreMessages).toBe(false)
  })
})
