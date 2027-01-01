// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import type { PluginUiNode, PluginUiSlotDto, PluginUiStateDto } from '@/bridge/contracts'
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

  it('minimizes and restores the composer panel', () => {
    const panel: PluginUiStateDto = {
      ...state,
      view: { ...state.view, slot: 'composer.panel' },
    }
    render(<PluginUi sessionId="s1" state={panel} variant="panel" />)

    expect(screen.queryByRole('button', { name: '最小化面板' })).toBeTruthy()
    expect(screen.getByText('请确认操作')).toBeTruthy()
    expect(screen.getByText('即将执行操作')).toBeTruthy()

    fireEvent.click(screen.getByRole('button', { name: '最小化面板' }))
    expect(screen.queryByRole('button', { name: '最小化面板' })).toBeNull()
    expect(screen.queryByText('请确认操作')).toBeNull()
    expect(screen.queryByText('即将执行操作')).toBeNull()
    expect(screen.queryByLabelText('note')).toBeNull()
    expect(screen.getByText('插件确认')).toBeTruthy()

    fireEvent.click(screen.getByRole('button', { name: '展开面板' }))
    expect(screen.getByText('请确认操作')).toBeTruthy()
    expect(screen.getByText('即将执行操作')).toBeTruthy()
    expect(screen.getByRole('button', { name: '最小化面板' })).toBeTruthy()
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

  it('renders an inline image node and closes the popover after a button action', async () => {
    const entry: PluginUiSlotDto = {
      entryId: 'qqbot:composer.leading:connect',
      pluginId: 'qqbot',
      slot: 'composer.leading',
      view: {
        title: null,
        dismissible: false,
        content: {
          type: 'popover',
          text: 'QQ 机器人',
          children: [
            {
              type: 'image',
              text: 'data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciLz4=',
              description: '扫码连接二维码',
            },
            { type: 'button', actionId: 'qr-connect', text: '扫码连接' },
          ],
        },
      },
    }
    render(<PluginUiSlot entry={entry} />)

    fireEvent.click(screen.getByRole('button', { name: 'QQ 机器人' }))
    const image = await screen.findByRole('img', { name: '扫码连接二维码' })
    expect(image.getAttribute('src')).toMatch(/^data:image\/svg\+xml;base64,/)

    fireEvent.click(screen.getByRole('button', { name: '扫码连接' }))
    await waitFor(() => {
      expect(invoke).toHaveBeenCalledWith('plugin.ui.action', {
        entryId: 'qqbot:composer.leading:connect',
        actionId: 'qr-connect',
        values: {},
      })
    })
    await waitFor(() => {
      expect(screen.queryByRole('button', { name: '扫码连接' })).toBeNull()
    })
  })

  it('renders image data URLs with an uppercase scheme prefix', () => {
    const entry: PluginUiSlotDto = {
      entryId: 'demo:sidebar.page:image',
      pluginId: 'demo',
      slot: 'sidebar.page',
      id: 'image',
      view: {
        title: '图片',
        dismissible: false,
        content: {
          type: 'image',
          text: 'DATA:IMAGE/SVG+XML;BASE64,PHN2Zy8+',
          description: '大写前缀图片',
        },
      },
    }
    render(<PluginUiSlot entry={entry} variant="page" />)

    const image = screen.getByRole('img', { name: '大写前缀图片' })
    expect(image.getAttribute('src')).toBe('DATA:IMAGE/SVG+XML;BASE64,PHN2Zy8+')
  })

  it('syncs form values when the slot view is updated', async () => {
    const makeEntry = (value: string, withCheckbox: boolean): PluginUiSlotDto => {
      const children: PluginUiNode[] = [
        { type: 'input', field: 'name', value },
        ...(withCheckbox
          ? [{ type: 'checkbox' as const, field: 'enabled', text: '启用', checked: true }]
          : []),
        { type: 'button', actionId: 'save', text: '保存' },
      ]
      return {
        entryId: 'demo:sidebar.page:form',
        pluginId: 'demo',
        slot: 'sidebar.page',
        id: 'form',
        view: {
          title: '表单',
          dismissible: false,
          content: { type: 'stack', children },
        },
      }
    }

    const { rerender } = render(<PluginUiSlot entry={makeEntry('旧值', false)} variant="page" />)
    expect((screen.getByLabelText('name') as HTMLInputElement).value).toBe('旧值')

    rerender(<PluginUiSlot entry={makeEntry('新值', true)} variant="page" />)
    expect((screen.getByLabelText('name') as HTMLInputElement).value).toBe('新值')
    expect((screen.getByLabelText('启用') as HTMLInputElement).checked).toBe(true)

    fireEvent.click(screen.getByRole('button', { name: '保存' }))
    await waitFor(() => {
      expect(invoke).toHaveBeenCalledWith('plugin.ui.action', {
        entryId: 'demo:sidebar.page:form',
        actionId: 'save',
        values: { name: '新值', enabled: 'true' },
      })
    })
  })
})
