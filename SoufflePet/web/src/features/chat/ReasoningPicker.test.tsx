// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import type { ChatSnapshotDto } from '@/bridge/contracts'
import { ReasoningPicker } from './ReasoningPicker'

vi.mock('@/bridge/client', () => ({
  invoke: vi.fn(async () => null),
}))

import { invoke } from '@/bridge/client'

const snapshot: ChatSnapshotDto = {
  sessionId: 's1',
  messages: [],
  draft: '',
  attachments: [],
  generating: false,
  models: [{ key: 'p/m', provider: 'p', name: 'm', modelId: 'm', supportsReasoning: true }],
  selectedModelKey: 'p/m',
  reasoningEffort: 'high',
  workspace: null,
  workspaces: [],
  usage: null,
}

describe('ReasoningPicker', () => {
  beforeEach(() => {
    vi.mocked(invoke).mockClear()
  })

  it('显示当前档位并打开三档滑块', async () => {
    render(<ReasoningPicker chat={snapshot} />)

    const trigger = screen.getByRole('button', { name: '推理强度：高' })
    fireEvent.click(trigger)

    const slider = await screen.findByRole('slider', { name: '推理强度' })
    expect((slider as HTMLInputElement).value).toBe('1')
    expect(slider.getAttribute('aria-valuetext')).toBe('高')
    expect(screen.getByText('更快')).toBeTruthy()
    expect(screen.getByText('更智能')).toBeTruthy()
  })

  it('拖动滑块调用 chat.reasoning.set 并传入 low/high/max', async () => {
    render(<ReasoningPicker chat={{ ...snapshot, reasoningEffort: 'low' }} />)

    fireEvent.click(screen.getByRole('button', { name: '推理强度：低' }))
    const slider = await screen.findByRole('slider', { name: '推理强度' })
    expect((slider as HTMLInputElement).value).toBe('0')

    fireEvent.change(slider, { target: { value: '2' } })
    await waitFor(() => {
      expect(invoke).toHaveBeenCalledWith('chat.reasoning.set', { effort: 'max' })
    })

    fireEvent.change(slider, { target: { value: '1' } })
    await waitFor(() => {
      expect(invoke).toHaveBeenCalledWith('chat.reasoning.set', { effort: 'high' })
    })
  })

  it('最高档在入口上显示为最高', () => {
    render(<ReasoningPicker chat={{ ...snapshot, reasoningEffort: 'max' }} />)
    expect(screen.getByRole('button', { name: '推理强度：最高' })).toBeTruthy()
  })

  it('当前模型未开启推理支持时给出提示', async () => {
    render(
      <ReasoningPicker
        chat={{
          ...snapshot,
          models: [{ ...snapshot.models[0], supportsReasoning: false }],
        }}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: '推理强度：高' }))
    expect(
      await screen.findByText(/当前模型未开启推理强度支持/),
    ).toBeTruthy()
  })
})
