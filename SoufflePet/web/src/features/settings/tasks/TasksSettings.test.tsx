// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import type { SessionSummaryDto, TaskDto } from '@/bridge/contracts'
import { useSessionStore } from '@/stores/sessionStore'
import { TasksSettings } from './TasksSettings'

const task: TaskDto = {
  id: 'task-1',
  name: '日报',
  content: '总结今天的进展',
  enabled: true,
  kind: 'daily',
  timeOfDay: '09:00',
  weekdays: [],
  dayOfMonth: 1,
  intervalMinutes: 60,
  completed: false,
  sessionId: 's1',
}

const session: SessionSummaryDto = {
  id: 's1',
  title: '工作会话',
  createdAt: '2026-01-01T00:00:00+08:00',
  updatedAt: '2026-01-01T00:00:00+08:00',
  messageCount: 3,
}

vi.mock('@/bridge/client', () => ({
  invoke: vi.fn(async (method: string) => {
    if (method === 'settings.tasks.list') return { tasks: [task], logs: [] }
    if (method === 'settings.llm.list') return { enabledModels: [] }
    if (method === 'settings.tasks.save') return task
    return null
  }),
}))

import { invoke } from '@/bridge/client'

describe('TasksSettings', () => {
  beforeEach(() => {
    vi.mocked(invoke).mockClear()
    useSessionStore.setState({ sessions: [session] })
  })

  it('把投递会话选回「不指定」时发送空字符串而不是省略字段', async () => {
    render(<TasksSettings />)

    await waitFor(() => {
      expect(screen.getByText('日报')).toBeTruthy()
    })
    fireEvent.click(screen.getByRole('button', { name: /日报/ }))

    const select = (await screen.findByLabelText('投递会话')) as HTMLSelectElement
    expect(select.value).toBe('s1')

    fireEvent.change(select, { target: { value: '' } })
    fireEvent.click(screen.getByRole('button', { name: '保存' }))

    await waitFor(() => {
      expect(invoke).toHaveBeenCalledWith(
        'settings.tasks.save',
        expect.objectContaining({ id: 'task-1', sessionId: '' }),
      )
    })
  })
})
