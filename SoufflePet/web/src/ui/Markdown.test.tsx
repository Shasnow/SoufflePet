// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render } from '@testing-library/react'
import { RenderMarkdown, fileUrlToPath } from './Markdown'

const { invokeMock } = vi.hoisted(() => ({ invokeMock: vi.fn(async () => null) }))
vi.mock('@/bridge/client', () => ({ invoke: invokeMock }))

describe('Markdown', () => {
  beforeEach(() => {
    invokeMock.mockClear()
  })

  it('drops javascript: links and remote images', () => {
    const { container } = render(
      <RenderMarkdown text={'[bad](javascript:alert(1))\n\n![x](https://example.com/a.png)'} />,
    )
    const link = container.querySelector('a')
    expect(link?.getAttribute('href') ?? '').not.toContain('javascript')
    expect(container.querySelector('img')).toBeNull()
  })

  it('renders GFM tables inside a horizontal scroll wrapper', () => {
    const { container } = render(
      <RenderMarkdown text={'| a | b |\n| - | - |\n| 1 | 2 |'} />,
    )
    expect(container.querySelector('.md-table-scroll table')).not.toBeNull()
  })

  it('保留 file:// 链接并交给会话打开', () => {
    const { container } = render(
      <RenderMarkdown text={'[打开](file:///C:/work/notes.md)'} sessionId="s1" />,
    )
    const link = container.querySelector('a')!
    expect(link.getAttribute('href')).toBe('file:///C:/work/notes.md')

    fireEvent.click(link)
    expect(invokeMock).toHaveBeenCalledWith('chat.file.open', {
      sessionId: 's1',
      path: 'C:/work/notes.md',
    })
  })

  it('把 file URL 转成本地路径（含空格与 UNC）', () => {
    expect(fileUrlToPath('file:///C:/work/a%20b.md')).toBe('C:/work/a b.md')
    expect(fileUrlToPath('file://server/share/x.md')).toBe('//server/share/x.md')
    expect(fileUrlToPath('https://example.com')).toBeNull()
  })

  it('空的 file URL 没有实际路径', () => {
    expect(fileUrlToPath('file:')).toBeNull()
    expect(fileUrlToPath('file:///')).toBeNull()
  })
})
