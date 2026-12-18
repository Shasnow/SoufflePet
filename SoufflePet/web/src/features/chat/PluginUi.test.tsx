// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import type { PluginUiSlotDto, PluginUiStateDto } from '@/bridge/contracts'
import { PluginUi, PluginUiSlot } from './PluginUi'

vi.mock('@/bridge/client', () => ({
  invoke: vi.fn(async () => null),
}))

import { invoke } from '@/bridge/client'

const state: PluginUiStateDto = {
  uiId: 'ui-1',
  pluginId: 'demo',
  view: {
    title: '插件确认',
    description: '请确认操作',
    dismissible: true,
    content: {
      type: 'stack',
      gap: 8,
      children: [
        { type: 'text', text: '即将执行操作' },
        { type: 'code', text: '{"command":"echo hi"}' },
        { type: 'input', field: 'note', value: '初始' },
        { type: 'checkbox', field: 'remember', text: '记住选择', checked: true },
        {
          type: 'row',
          children: [
            { type: 'button', actionId: 'allow', text: '允许', tone: 'primary' },
            { type: 'button', actionId: 'deny', text: '拒绝', tone: 'danger' },
          ],
        },
      ],
    },
  },
}

describe('PluginUi', () => {
  beforeEach(() => vi.mocked(invoke).mockClear())

  it('renders the component tree and submits action and form values', async () => {
    render(<PluginUi sessionId="s1" state={state} />)

    expect(screen.getByText('插件确认')).toBeTruthy()
    expect(screen.getByText('即将执行操作')).toBeTruthy()
    expect(screen.getByText('{"command":"echo hi"}')).toBeTruthy()

    fireEvent.change(screen.getByLabelText('note'), { target: { value: '改过了' } })
    fireEvent.click(screen.getByRole('button', { name: '允许' }))

    await waitFor(() => {
      expect(invoke).toHaveBeenCalledWith('chat.pluginUi.submit', {
        sessionId: 's1',
        uiId: 'ui-1',
        actionId: 'allow',
        values: { note: '改过了', remember: 'true' },
      })
    })
  })

  it('cancels through the dismiss button', async () => {
    render(<PluginUi sessionId="s1" state={state} />)

    fireEvent.click(screen.getByRole('button', { name: '关闭插件界面' }))

    await waitFor(() => {
      expect(invoke).toHaveBeenCalledWith('chat.pluginUi.cancel', { sessionId: 's1', uiId: 'ui-1' })
    })
  })

  it('hides the dismiss button when not dismissible', () => {
    render(<PluginUi sessionId="s1" state={{ ...state, view: { ...state.view, dismissible: false } }} />)

    expect(screen.queryByRole('button', { name: '关闭插件界面' })).toBeNull()
  })

  it('renders a slot popover and sends the selected action', async () => {
    const entry: PluginUiSlotDto = {
      entryId: 'demo:composer.leading:mode',
      pluginId: 'demo',
      slot: 'composer.leading',
      view: {
        title: null,
        dismissible: false,
        content: {
          type: 'popover',
          text: '模式 A',
          icon: 'shield-check',
          children: [
            { type: 'text', text: '模式列表', tone: 'muted', weight: 'semibold' },
            {
              type: 'button',
              actionId: 'manual',
              text: '模式 A',
              description: '执行前询问',
              selected: true,
              icon: 'shield-check',
            },
            {
              type: 'button',
              actionId: 'full',
              text: '模式 B',
              description: '直接执行',
              selected: false,
              icon: 'shield-alert',
            },
          ],
        },
      },
    }
    render(<PluginUiSlot entry={entry} />)

    fireEvent.click(screen.getByRole('button', { name: '模式 A' }))
    const full = await screen.findByRole('button', { name: /模式 B/ })
    fireEvent.click(full)

    await waitFor(() => {
      expect(invoke).toHaveBeenCalledWith('plugin.ui.action', {
        entryId: 'demo:composer.leading:mode',
        actionId: 'full',
        values: {},
      })
    })
  })
})
