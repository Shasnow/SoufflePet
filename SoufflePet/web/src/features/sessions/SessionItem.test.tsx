// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { describe, expect, it, vi } from 'vitest'
import { render, screen } from '@testing-library/react'
import type { SessionSummaryDto } from '@/bridge/contracts'
import { SessionItem } from './SessionItem'

const base: SessionSummaryDto = {
  id: 's1',
  title: '每日整理',
  createdAt: '2026-01-01T00:00:00+08:00',
  updatedAt: '2026-01-01T00:00:00+08:00',
  messageCount: 0,
}

function renderItem(overrides: Partial<SessionSummaryDto> = {}) {
  const session = { ...base, ...overrides }
  const noop = vi.fn()
  return render(
    <SessionItem
      session={session}
      active={false}
      onOpen={noop}
      onRename={noop}
      onDelete={noop}
    />,
  )
}

describe('SessionItem', () => {
  it('定时任务的独立会话在标题前显示任务图标', () => {
    renderItem({ scheduledTaskId: 'task-daily' })
    expect(screen.getByRole('img', { name: '定时任务会话' })).toBeInTheDocument()
  })

  it('普通会话不显示任务图标', () => {
    renderItem()
    expect(screen.queryByRole('img', { name: '定时任务会话' })).toBeNull()
  })

  it('平台消息会话在标题前显示平台图标', () => {
    renderItem({ platformInbox: true })
    expect(screen.getByRole('img', { name: '平台消息会话' })).toBeInTheDocument()
  })

  it('普通会话不显示平台图标', () => {
    renderItem()
    expect(screen.queryByRole('img', { name: '平台消息会话' })).toBeNull()
  })
})
