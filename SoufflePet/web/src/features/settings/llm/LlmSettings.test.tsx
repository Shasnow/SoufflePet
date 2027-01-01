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
            enabled: true,
            models: [
              { modelId: 'deepseek-ai/DeepSeek-V3.2-Exp', isActive: true, contextWindowTokens: 0, supportsReasoning: false },
              { modelId: 'deepseek-chat', name: 'DeepSeek Chat', isActive: false, contextWindowTokens: 0, supportsReasoning: false },
            ],
          },
        ],
        enabledModels: [
          {
            key: 'deepseek/deepseek-ai/DeepSeek-V3.2-Exp',
            provider: 'deepseek',
            name: 'DeepSeek-V3.2-Exp',
            modelId: 'deepseek-ai/DeepSeek-V3.2-Exp',
            supportsReasoning: false,
          },
          {
            key: 'deepseek/deepseek-chat',
            provider: 'deepseek',
            name: 'DeepSeek Chat',
            modelId: 'deepseek-chat',
          },
        ],
        defaultKey: 'deepseek/deepseek-ai/DeepSeek-V3.2-Exp',
        auxiliaryModelKeys: [],
        titleGenerationEnabled: true,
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
    expect(screen.getByText('支持推理')).toBeTruthy()
  })

  it('勾选支持推理后保存会提交 supportsReasoning=true', async () => {
    render(<LlmSettings />)
    await waitFor(() => {
      expect(screen.getByText(LONG_ID)).toBeTruthy()
    })

    const reasoning = screen.getByLabelText(`${LONG_ID} 支持推理强度`) as HTMLInputElement
    expect(reasoning.checked).toBe(false)
    fireEvent.click(reasoning)

    fireEvent.click(screen.getByRole('button', { name: '保存配置' }))
    await waitFor(() => {
      const call = vi
        .mocked(invoke)
        .mock.calls.find(([method]) => method === 'settings.llm.saveProvider')
      expect(call).toBeTruthy()
      const payload = call?.[1] as ProviderDto
      expect(payload.models.find((model) => model.modelId === LONG_ID)?.supportsReasoning).toBe(true)
    })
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

  it('禁用提供商后保存会把 enabled=false 一起提交', async () => {
    render(<LlmSettings />)
    await waitFor(() => {
      expect(screen.getByText(LONG_ID)).toBeTruthy()
    })

    const toggle = screen.getByLabelText('启用此提供商') as HTMLInputElement
    expect(toggle.checked).toBe(true)
    fireEvent.click(toggle)
    expect(toggle.checked).toBe(false)

    fireEvent.click(screen.getByRole('button', { name: '保存配置' }))
    await waitFor(() => {
      const call = vi
        .mocked(invoke)
        .mock.calls.find(([method]) => method === 'settings.llm.saveProvider')
      expect(call).toBeTruthy()
      const payload = call?.[1] as ProviderDto
      expect(payload.enabled).toBe(false)
    })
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

  it('辅助模型卡片渲染三个下拉和标题生成开关', async () => {
    render(<LlmSettings />)

    const slot1 = (await screen.findByLabelText('辅助模型 1')) as HTMLSelectElement
    expect(slot1).toBeTruthy()
    expect(screen.getByLabelText('辅助模型 2')).toBeTruthy()
    expect(screen.getByLabelText('辅助模型 3')).toBeTruthy()
    const toggle = screen.getByRole('checkbox', { name: '用辅助模型自动生成会话标题' }) as HTMLInputElement
    expect(toggle.checked).toBe(true)
  })

  it('保存辅助模型按槽位顺序提交并过滤空值', async () => {
    render(<LlmSettings />)

    const slot1 = (await screen.findByLabelText('辅助模型 1')) as HTMLSelectElement
    const slot2 = screen.getByLabelText('辅助模型 2') as HTMLSelectElement
    fireEvent.change(slot1, { target: { value: 'deepseek/deepseek-chat' } })
    fireEvent.change(slot2, { target: { value: 'deepseek/deepseek-ai/DeepSeek-V3.2-Exp' } })

    fireEvent.click(screen.getByRole('button', { name: '保存辅助模型' }))
    await waitFor(() => {
      const call = vi
        .mocked(invoke)
        .mock.calls.find(([method]) => method === 'settings.llm.setAuxiliary')
      expect(call?.[1]).toEqual({
        keys: ['deepseek/deepseek-chat', 'deepseek/deepseek-ai/DeepSeek-V3.2-Exp'],
      })
    })
  })

  it('切换标题生成开关调用后端并在失败时回滚', async () => {
    render(<LlmSettings />)

    const toggle = (await screen.findByRole('checkbox', {
      name: '用辅助模型自动生成会话标题',
    })) as HTMLInputElement
    expect(toggle.checked).toBe(true)

    fireEvent.click(toggle)
    await waitFor(() => {
      const call = vi.mocked(invoke).mock.calls.find(([method]) => method === 'settings.llm.setTitleGeneration')
      expect(call?.[1]).toEqual({ enabled: false })
    })
    expect(toggle.checked).toBe(false)

    // 后端失败时开关回滚到点击前的状态
    vi.mocked(invoke).mockRejectedValueOnce(new Error('boom'))
    fireEvent.click(toggle)
    await waitFor(() => expect(toggle.checked).toBe(false))
  })
})
