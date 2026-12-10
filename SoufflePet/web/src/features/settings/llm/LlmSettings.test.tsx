// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import type { ProviderDto } from '@/bridge/contracts'
import { LlmSettings } from './LlmSettings'

const LONG_ID = 'deepseek-ai/DeepSeek-V3.2-Exp'

vi.mock('@/bridge/client', () => ({
  invoke: vi.fn(async (method: string, params?: Record<string, unknown>) => {
    if (method === 'settings.llm.list') {
      return {
        providers: [
          {
            name: 'deepseek',
            baseUrl: 'https://api.deepseek.com',
            apiKey: 'sk-test',
            models: [
              { modelId: 'deepseek-ai/DeepSeek-V3.2-Exp', isActive: true, contextWindowTokens: 0 },
              { modelId: 'deepseek-chat', name: 'DeepSeek Chat', isActive: false, contextWindowTokens: 0 },
            ],
          },
        ],
        enabledModels: [
          {
            key: 'deepseek/deepseek-ai/DeepSeek-V3.2-Exp',
            provider: 'deepseek',
            name: 'DeepSeek-V3.2-Exp',
            modelId: 'deepseek-ai/DeepSeek-V3.2-Exp',
          },
        ],
        defaultKey: 'deepseek/deepseek-ai/DeepSeek-V3.2-Exp',
      }
    }
    if (method === 'settings.llm.saveProvider') return params ?? null
    return null
  }),
}))

import { invoke } from '@/bridge/client'

describe('LlmSettings', () => {
  beforeEach(() => {
    vi.mocked(invoke).mockClear()
  })

  it('完整渲染长模型标识并显示表头', async () => {
    render(<LlmSettings />)

    await waitFor(() => {
      expect(screen.getByText(LONG_ID)).toBeTruthy()
    })
    expect(screen.getByText('模型标识')).toBeTruthy()
    expect(screen.getByText('显示名称')).toBeTruthy()
    expect(screen.getByText('上下文窗口 (tokens)')).toBeTruthy()
  })

  it('显示名称与上下文窗口输入可按键名定位', async () => {
    render(<LlmSettings />)

    const nameInput = await screen.findByLabelText(`${LONG_ID} 的显示名称`)
    const contextInput = screen.getByLabelText(`${LONG_ID} 的上下文长度（token）`)

    expect((nameInput as HTMLInputElement).value).toBe('')
    expect((contextInput as HTMLInputElement).value).toBe('')
  })

  it('API 密钥可切换明文并复制', async () => {
    const writeText = vi.spyOn(navigator.clipboard, 'writeText')
    render(<LlmSettings />)

    const keyInput = (await screen.findByLabelText('API 密钥')) as HTMLInputElement
    expect(keyInput.type).toBe('password')
    expect(keyInput.value).toBe('sk-test')

    fireEvent.click(screen.getByRole('button', { name: '显示 API 密钥' }))
    expect(keyInput.type).toBe('text')

    fireEvent.click(screen.getByRole('button', { name: '复制 API 密钥' }))
    await waitFor(() => expect(writeText).toHaveBeenCalledWith('sk-test'))

    fireEvent.click(screen.getByRole('button', { name: '隐藏 API 密钥' }))
    expect(keyInput.type).toBe('password')
    writeText.mockRestore()
  })

  it('手动添加模型后保存会把新模型一起提交', async () => {
    render(<LlmSettings />)
    await waitFor(() => {
      expect(screen.getByText(LONG_ID)).toBeTruthy()
    })

    fireEvent.change(screen.getByPlaceholderText('手动添加模型标识，如 deepseek-chat'), {
      target: { value: 'deepseek-new' },
    })
    fireEvent.click(screen.getByRole('button', { name: '添加' }))
    expect(screen.getByText('deepseek-new')).toBeTruthy()

    fireEvent.click(screen.getByRole('button', { name: '保存配置' }))
    await waitFor(() => {
      const call = vi
        .mocked(invoke)
        .mock.calls.find(([method]) => method === 'settings.llm.saveProvider')
      expect(call).toBeTruthy()
      const payload = call?.[1] as ProviderDto
      const ids = payload.models.map((model) => model.modelId)
      expect(ids).toContain(LONG_ID)
      expect(ids).toContain('deepseek-new')
    })
  })
})
