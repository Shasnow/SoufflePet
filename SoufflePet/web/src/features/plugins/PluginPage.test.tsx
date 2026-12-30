// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import type { PluginUiSlotDto } from '@/bridge/contracts'
import { useAppStore } from '@/stores/appStore'
import { PluginPage } from './PluginPage'

vi.mock('@/bridge/client', () => ({
  invoke: vi.fn(async () => null),
}))

import { invoke } from '@/bridge/client'

const pageSlot: PluginUiSlotDto = {
  entryId: 'demo:sidebar.page:overview',
  pluginId: 'demo',
  slot: 'sidebar.page',
  id: 'overview',
  view: {
    title: '示例页面',
    description: '页面说明',
    icon: 'zap',
    dismissible: false,
    content: {
      type: 'stack',
      gap: 8,
      children: [
        { type: 'text', text: '页面正文' },
        { type: 'button', actionId: 'refresh', text: '刷新内容', tone: 'primary' },
      ],
    },
  },
}

describe('PluginPage', () => {
  beforeEach(() => {
    vi.mocked(invoke).mockClear()
    useAppStore.setState({ pluginUiSlots: [pageSlot] })
  })

  it('renders the registered page and forwards actions', async () => {
    render(<PluginPage pluginId="demo" pageId="overview" />)

    expect(screen.getByText('示例页面')).toBeTruthy()
    expect(screen.getByText('页面说明')).toBeTruthy()
    expect(screen.getByText('页面正文')).toBeTruthy()

    fireEvent.click(screen.getByRole('button', { name: '刷新内容' }))
    await waitFor(() => {
      expect(invoke).toHaveBeenCalledWith('plugin.ui.action', {
        entryId: 'demo:sidebar.page:overview',
        actionId: 'refresh',
        values: {},
      })
    })
  })

  it('shows fallback when the page slot is missing', () => {
    useAppStore.setState({ pluginUiSlots: [] })
    render(<PluginPage pluginId="demo" pageId="overview" />)

    expect(screen.getByText('插件页面不可用')).toBeTruthy()
    expect(screen.getByRole('button', { name: '返回对话' })).toBeTruthy()
  })
})
