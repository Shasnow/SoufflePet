// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { afterEach, describe, expect, it, vi } from 'vitest'
import { render, fireEvent, screen } from '@testing-library/react'
import type { ChatMessageDto } from '@/bridge/contracts'
import { MessageList } from './MessageList'

vi.mock('@/bridge/client', () => ({ invoke: vi.fn(async () => null) }))

// 虚拟列表依赖真实布局测量，测试里只保留渲染结构，贴底逻辑由内容高度决定。
vi.mock('@tanstack/react-virtual', () => ({
  useVirtualizer: ({ count }: { count: number }) => ({
    getTotalSize: () => count * 100,
    getVirtualItems: () =>
      Array.from({ length: count }, (_, index) => ({ index, start: index * 100, key: index })),
    measureElement: () => undefined,
    scrollToIndex: () => undefined,
  }),
}))

const time = new Date(2026, 10, 5, 19, 54).toISOString()

const makeMessage = (id: string, text: string): ChatMessageDto => ({
  id,
  kind: 'user',
  text,
  time,
})

describe('MessageList', () => {
  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('一次新增多个气泡后仍贴住底部', () => {
    vi.spyOn(HTMLElement.prototype, 'scrollHeight', 'get').mockReturnValue(1200)
    vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(600)

    const { container, rerender } = render(
      <MessageList sessionId="s1" messages={[makeMessage('a', '你好')]} generating={false} />,
    )
    const list = container.querySelector('.message-list') as HTMLElement

    // 模拟虚拟列表异步测量导致的位置漂移
    list.scrollTop = 0
    rerender(
      <MessageList
        sessionId="s1"
        messages={[makeMessage('a', '你好'), makeMessage('b', '在吗'), makeMessage('c', '看看这个')]}
        generating={false}
      />,
    )

    expect(list.scrollTop).toBe(1200)
  })

  it('用户上滚后停止跟随并显示回到最新按钮', () => {
    vi.spyOn(HTMLElement.prototype, 'scrollHeight', 'get').mockReturnValue(1200)
    vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(600)

    const { container } = render(
      <MessageList sessionId="s1" messages={[makeMessage('a', '你好')]} generating={false} />,
    )
    const list = container.querySelector('.message-list') as HTMLElement

    fireEvent.wheel(list, { deltaY: -120 })
    expect(screen.getByText('回到最新')).toBeTruthy()
  })

  it('滚动到顶部时请求更早的一页', () => {
    vi.spyOn(HTMLElement.prototype, 'scrollHeight', 'get').mockReturnValue(1200)
    vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(600)
    const onLoadOlder = vi.fn()

    const { container } = render(
      <MessageList
        sessionId="s1"
        messages={[makeMessage('a', '你好')]}
        generating={false}
        hasMore
        onLoadOlder={onLoadOlder}
      />,
    )
    const list = container.querySelector('.message-list') as HTMLElement

    // 先上滚退出跟随，再触发一次位于顶部的滚动事件
    fireEvent.wheel(list, { deltaY: -120 })
    list.scrollTop = 0
    fireEvent.scroll(list)

    expect(onLoadOlder).toHaveBeenCalledTimes(1)
  })

  it('一轮结束后折叠中间过程，展开后只显示步骤标题', () => {
    const messages: ChatMessageDto[] = [
      { id: 'u1', kind: 'user', text: '帮我看看', time },
      { id: 'r1', kind: 'reasoning', text: '先读文件', time, reasoningDone: true, expanded: false },
      {
        id: 't1',
        kind: 'tool',
        text: '读取完成',
        time,
        expanded: false,
        tool: { name: 'read_file', args: '{}', result: 'ok', label: '读取文件' },
      },
      { id: 'a1', kind: 'assistant', text: '已经改好了', time },
    ]

    const { container } = render(<MessageList sessionId="s1" messages={messages} generating={false} />)

    expect(screen.getByText('过程 · 思考 1 · 工具 1')).toBeTruthy()
    // 折叠条图标合并为一个槽位：平时显示工具图标，hover / 聚焦时换成展开箭头
    const processButton = screen.getByRole('button', { name: '展开本轮过程' })
    const icons = processButton.querySelectorAll('svg')
    expect(icons).toHaveLength(2)
    expect(icons[0].getAttribute('class')).toContain('group-hover/process:opacity-0')
    expect(icons[1].getAttribute('class')).toContain('group-hover/process:opacity-100')
    expect(container.querySelector('[data-kind="reasoning"]')).toBeNull()
    expect(container.querySelector('[data-kind="tool"]')).toBeNull()
    expect(screen.getByText('已经改好了')).toBeTruthy()

    fireEvent.click(screen.getByRole('button', { name: '展开本轮过程' }))

    expect(container.querySelector('[data-kind="reasoning"]')).not.toBeNull()
    expect(container.querySelector('[data-kind="tool"]')).not.toBeNull()
    // 展开只露出步骤标题，工具结果仍要再点一次才显示
    expect(container.querySelector('.tool-code')).toBeNull()
  })

  it('平台提醒保持可见，不随过程一起折叠', () => {
    const messages: ChatMessageDto[] = [
      { id: 'p1', kind: 'notice', text: 'QQ 群里有人问：今晚吃啥', time, rawText: '今晚吃啥' },
      { id: 'r1', kind: 'reasoning', text: '先想一想', time, reasoningDone: true, expanded: false },
      {
        id: 't1',
        kind: 'tool',
        text: '查询完成',
        time,
        expanded: false,
        tool: { name: 'search', args: '{}', result: 'ok', label: '搜索' },
      },
      { id: 'a1', kind: 'assistant', text: '吃面', time },
    ]

    const { container } = render(<MessageList sessionId="s1" messages={messages} generating={false} />)

    expect(screen.getByText('QQ 群里有人问：今晚吃啥')).toBeTruthy()
    expect(screen.getByText('过程 · 思考 1 · 工具 1')).toBeTruthy()
    expect(container.querySelector('[data-kind="reasoning"]')).toBeNull()
  })

  it('生成中的当前轮不折叠过程', () => {
    const messages: ChatMessageDto[] = [
      { id: 'u1', kind: 'user', text: '帮我看看', time },
      { id: 'r1', kind: 'reasoning', text: '先读文件', time, reasoningDone: false, expanded: false },
      {
        id: 't1',
        kind: 'tool',
        text: '读取完成',
        time,
        expanded: false,
        tool: { name: 'read_file', args: '{}', result: 'ok', label: '读取文件' },
      },
      { id: 'a1', kind: 'assistant', text: '正在改', time },
    ]

    const { container } = render(<MessageList sessionId="s1" messages={messages} generating />)

    expect(screen.queryByRole('button', { name: '展开本轮过程' })).toBeNull()
    expect(container.querySelector('[data-kind="reasoning"]')).not.toBeNull()
    expect(container.querySelector('[data-kind="tool"]')).not.toBeNull()
  })

  it('思考气泡的折叠头带脑图标，悬停 / 聚焦时换成展开箭头', () => {
    const messages: ChatMessageDto[] = [
      { id: 'u1', kind: 'user', text: '帮我看看', time },
      { id: 'r1', kind: 'reasoning', text: '先读文件', time, reasoningDone: true, expanded: false },
    ]

    const { container } = render(<MessageList sessionId="s1" messages={messages} generating={false} />)

    const button = container.querySelector('.bubble-reasoning button') as HTMLButtonElement
    expect(button).not.toBeNull()
    const icons = button.querySelectorAll('svg')
    expect(icons).toHaveLength(2)
    expect(icons[0].getAttribute('class')).toContain('lucide-brain')
    expect(icons[0].getAttribute('class')).toContain('group-hover/reasoning:opacity-0')
    expect(icons[1].getAttribute('class')).toContain('group-hover/reasoning:opacity-100')
  })
})
