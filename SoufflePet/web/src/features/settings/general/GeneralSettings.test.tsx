// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import type { GeneralSettingsPayload } from '@/bridge/contracts'
import { GeneralSettings } from './GeneralSettings'

const payload: GeneralSettingsPayload = {
  fields: [
    { key: 'TimeAwarenessEnabled', label: '时间感知', kind: 'boolean', value: true },
    {
      key: 'ToolApproval',
      label: '工具审批模式',
      kind: 'select',
      options: ['manual', 'full'],
      optionLabels: { manual: '每次询问', full: '直接放行' },
      value: 'manual',
    },
    { key: 'DefaultContextWindowTokens', label: '默认上下文窗口 (token)', kind: 'number', value: 131072 },
    { key: 'WebSearchApiKey', label: '联网搜索 API Key', kind: 'password', value: 'sk-test' },
  ],
  groups: [
    {
      title: '对话与 AI',
      keys: ['TimeAwarenessEnabled', 'ToolApproval', 'DefaultContextWindowTokens', 'WebSearchApiKey'],
    },
  ],
}

vi.mock('@/bridge/client', () => ({
  invoke: vi.fn(async (method: string, params?: Record<string, unknown>) => {
    if (method === 'settings.general.get') return payload
    if (method === 'settings.general.save') {
      const values = (params?.values ?? {}) as Record<string, unknown>
      return {
        ...payload,
        fields: payload.fields.map((field) => ({
          ...field,
          value: Object.prototype.hasOwnProperty.call(values, field.key) ? values[field.key] : field.value,
        })),
      }
    }
    return null
  }),
}))

import { invoke } from '@/bridge/client'

describe('GeneralSettings', () => {
  beforeEach(() => {
    vi.mocked(invoke).mockClear()
  })

  it('按分组渲染字段', async () => {
    render(<GeneralSettings />)

    expect(await screen.findByText('对话与 AI')).toBeTruthy()
    expect(screen.getByLabelText('时间感知')).toBeTruthy()
    expect(screen.getByLabelText('工具审批模式')).toBeTruthy()
  })

  it('修改后保存提交 values', async () => {
    render(<GeneralSettings />)
    await screen.findByText('对话与 AI')

    fireEvent.click(screen.getByLabelText('时间感知'))
    fireEvent.click(screen.getByRole('button', { name: '保存通用设置' }))

    await waitFor(() => {
      expect(invoke).toHaveBeenCalledWith('settings.general.save', {
        values: expect.objectContaining({ TimeAwarenessEnabled: false }),
      })
    })
  })

  it('保存后密码框恢复隐藏', async () => {
    render(<GeneralSettings />)
    const keyInput = (await screen.findByLabelText('联网搜索 API Key')) as HTMLInputElement
    expect(keyInput.type).toBe('password')

    fireEvent.click(screen.getByRole('button', { name: '显示内容' }))
    expect(keyInput.type).toBe('text')

    fireEvent.click(screen.getByRole('button', { name: '保存通用设置' }))

    await waitFor(() => {
      expect((screen.getByLabelText('联网搜索 API Key') as HTMLInputElement).type).toBe('password')
    })
  })

  it('加载失败时显示错误', async () => {
    vi.mocked(invoke).mockRejectedValueOnce(new Error('boom'))
    render(<GeneralSettings />)

    expect(await screen.findByRole('alert')).toBeTruthy()
  })
})
