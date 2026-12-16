// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { beforeEach, describe, expect, it } from 'vitest'
import type { ChatMessageDto, ChatSnapshotDto } from '@/bridge/contracts'
import { mergeChatSnapshot, reduceChatOps, useChatStore } from './chatStore'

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

  it('翻页返回空页或全是重复消息时停止继续翻页', () => {
    useChatStore.setState({
      bySession: { s1: snapshot([message('m1')], true) },
      evicted: {},
      activeId: 's1',
    })

    useChatStore.getState().prependMessages('s1', [], true)
    expect(useChatStore.getState().bySession.s1.hasMoreMessages).toBe(false)

    useChatStore.setState({
      bySession: { s1: snapshot([message('m1')], true) },
      evicted: {},
      activeId: 's1',
    })
    useChatStore.getState().prependMessages('s1', [message('m1')], true)
    expect(useChatStore.getState().bySession.s1.hasMoreMessages).toBe(false)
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

describe('chat store 会话消息释放', () => {
  beforeEach(() => {
    useChatStore.setState({ bySession: {}, evicted: {}, activeId: null })
  })

  function withSession(id: string, extra: Partial<ChatSnapshotDto> = {}): ChatSnapshotDto {
    return { ...snapshot([message(`${id}-m1`)], true), sessionId: id, ...extra }
  }

  it('切走会话时释放消息，但保留草稿、附件与待回答提问', () => {
    const ask = { requestId: 'r1', questions: [{ text: '选哪个', options: [] }] }
    useChatStore.setState({
      bySession: {
        a: withSession('a', { draft: '写了一半', ask }),
        b: withSession('b'),
      },
      activeId: 'a',
    })

    useChatStore.getState().setActive('b')
    const state = useChatStore.getState()

    expect(state.bySession.a.messages).toEqual([])
    expect(state.bySession.a.hasMoreMessages).toBe(false)
    expect(state.evicted.a).toBe(true)
    // 轻量状态保留：侧栏据 ask 判断会话在等待回答，后台会话的草稿仍可恢复
    expect(state.bySession.a.draft).toBe('写了一半')
    expect(state.bySession.a.ask).toEqual(ask)
    // 当前会话不受影响
    expect(state.bySession.b.messages).toHaveLength(1)
    expect(state.evicted.b).toBeUndefined()
  })

  it('重新收到快照后按快照恢复，并清除释放标记', () => {
    useChatStore.setState({
      bySession: { a: { ...withSession('a'), messages: [] } },
      evicted: { a: true },
      activeId: 'b',
    })

    useChatStore.getState().upsertSnapshot(withSession('a'))
    const state = useChatStore.getState()

    expect(state.evicted.a).toBeUndefined()
    expect(state.bySession.a.messages.map((item) => item.id)).toEqual(['a-m1'])
  })

  it('已释放会话只同步轻量状态，消息增量丢弃', () => {
    useChatStore.setState({
      bySession: { a: { ...withSession('a'), messages: [] } },
      evicted: { a: true },
      activeId: 'b',
    })

    useChatStore.getState().applyOps('a', [
      { op: 'msg:add', msg: message('late') },
      { op: 'ask', ask: { requestId: 'r2', questions: [{ text: '继续？', options: [] }] } },
    ])
    const shell = useChatStore.getState().bySession.a

    // 后台会话的提问状态照常同步（侧栏据此显示阻塞圆点），消息不重新堆积
    expect(shell.ask?.requestId).toBe('r2')
    expect(shell.messages).toEqual([])
  })
})
