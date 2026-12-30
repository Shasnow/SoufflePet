// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { useRef, useState } from 'react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import type { ConfigFieldDto } from '@/bridge/contracts'
import {
  PluginConfigForm,
  type PluginConfigFormHandle,
  type PluginConfigFormState,
} from './PluginConfigForm'

const { invokeMock } = vi.hoisted(() => ({ invokeMock: vi.fn() }))
vi.mock('@/bridge/client', () => ({ invoke: invokeMock }))

/** 模拟 Dialog footer：正文在 PluginConfigForm 内，操作按钮通过 ref 触发。 */
function Harness({ pluginId, onSaved }: { pluginId: string; onSaved: () => void }) {
  const formRef = useRef<PluginConfigFormHandle>(null)
  const [state, setState] = useState<PluginConfigFormState>({
    dirty: false,
    busy: false,
    canSave: false,
  })
  return (
    <>
      <PluginConfigForm
        ref={formRef}
        pluginId={pluginId}
        onSaved={onSaved}
        onStateChange={setState}
      />
      <span>{state.dirty ? '有未保存的修改' : '所有修改已保存'}</span>
      <button
        type="button"
        disabled={!state.dirty || state.busy}
        onClick={() => formRef.current?.reset()}
      >
        撤销修改
      </button>
      <button
        type="button"
        disabled={state.busy || !state.canSave}
        onClick={() => void formRef.current?.save()}
      >
        保存配置
      </button>
    </>
  )
}

const fields: ConfigFieldDto[] = [
  { key: 'ratio', label: '采样比例', kind: 'number', value: 0.5 },
  { key: 'name', label: '名称', kind: 'text', value: 'demo' },
]

describe('PluginConfigForm', () => {
  beforeEach(() => {
    invokeMock.mockReset()
    invokeMock.mockImplementation(async (method: string) => {
      if (method === 'settings.plugins.getConfigSchema') {
        return { fields, config: { ratio: 0.5, name: 'demo' } }
      }
      return null
    })
  })

  it('数字框编辑期间保留原始文本，0.01 能正常输入并保存', async () => {
    render(<Harness pluginId="p1" onSaved={() => undefined} />)
    const input = (await screen.findByLabelText('采样比例')) as HTMLInputElement
    expect(input.value).toBe('0.5')

    fireEvent.change(input, { target: { value: '0.' } })
    expect(input.value).toBe('0.')

    fireEvent.change(input, { target: { value: '0.01' } })
    expect(input.value).toBe('0.01')

    fireEvent.click(screen.getByRole('button', { name: '保存配置' }))
    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith('settings.plugins.saveConfig', {
        id: 'p1',
        config: { ratio: 0.01, name: 'demo' },
      })
    })
  })

  it('列表字段支持全角逗号和分号分隔', async () => {
    const listFields: ConfigFieldDto[] = [
      { key: 'tools', label: '需要确认的工具', kind: 'list', value: ['pwsh'] },
    ]
    invokeMock.mockImplementation(async (method: string) => {
      if (method === 'settings.plugins.getConfigSchema') {
        return { fields: listFields, config: { tools: ['pwsh'] } }
      }
      return null
    })
    render(<Harness pluginId="p1" onSaved={() => undefined} />)
    const input = (await screen.findByLabelText('需要确认的工具')) as HTMLTextAreaElement

    fireEvent.change(input, { target: { value: 'pwsh，write_file；edit_file;browser_click' } })
    fireEvent.click(screen.getByRole('button', { name: '保存配置' }))

    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith('settings.plugins.saveConfig', {
        id: 'p1',
        config: { tools: ['pwsh', 'write_file', 'edit_file', 'browser_click'] },
      })
    })
  })

  it('数字框填了非数字时提示错误且不保存', async () => {
    render(<Harness pluginId="p1" onSaved={() => undefined} />)
    const input = (await screen.findByLabelText('采样比例')) as HTMLInputElement

    fireEvent.change(input, { target: { value: 'abc' } })
    fireEvent.click(screen.getByRole('button', { name: '保存配置' }))

    expect(await screen.findByText(/需要填写有效数字/)).toBeInTheDocument()
    expect(invokeMock).not.toHaveBeenCalledWith('settings.plugins.saveConfig', expect.anything())
  })

  it('配置项较多时支持搜索过滤，撤销修改可恢复原值并禁用保存', async () => {
    const manyFields: ConfigFieldDto[] = Array.from({ length: 9 }, (_, index) => ({
      key: `field_${index}`,
      label: index === 0 ? '采样比例' : `配置项 ${index}`,
      kind: 'text',
      value: index === 0 ? '0.5' : `value-${index}`,
    }))
    invokeMock.mockImplementation(async (method: string) => {
      if (method === 'settings.plugins.getConfigSchema') {
        return { fields: manyFields, config: {} }
      }
      return null
    })

    render(<Harness pluginId="p1" onSaved={() => undefined} />)
    const search = await screen.findByLabelText('搜索配置项')
    const save = screen.getByRole('button', { name: '保存配置' })
    expect(save).toBeDisabled()

    fireEvent.change(search, { target: { value: '采样' } })
    expect(screen.getByLabelText('采样比例')).toBeInTheDocument()
    expect(screen.queryByLabelText('配置项 1')).not.toBeInTheDocument()

    fireEvent.change(screen.getByLabelText('采样比例'), { target: { value: '0.9' } })
    expect(screen.getByText('有未保存的修改')).toBeInTheDocument()
    expect(save).toBeEnabled()

    fireEvent.click(screen.getByRole('button', { name: '撤销修改' }))
    expect((screen.getByLabelText('采样比例') as HTMLInputElement).value).toBe('0.5')
    expect(save).toBeDisabled()
  })

  it('密码字段支持显示切换与复制', async () => {
    const secretFields: ConfigFieldDto[] = [
      { key: 'token', label: '访问令牌', kind: 'password', value: 'secret-token' },
    ]
    invokeMock.mockImplementation(async (method: string) => {
      if (method === 'settings.plugins.getConfigSchema') {
        return { fields: secretFields, config: {} }
      }
      return null
    })
    const writeText = vi.fn().mockResolvedValue(undefined)
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true })

    render(<Harness pluginId="p1" onSaved={() => undefined} />)
    const input = (await screen.findByLabelText('访问令牌')) as HTMLInputElement
    expect(input.type).toBe('password')

    fireEvent.click(screen.getByRole('button', { name: '显示内容' }))
    expect(input.type).toBe('text')

    fireEvent.click(screen.getByRole('button', { name: '复制内容' }))
    await waitFor(() => expect(writeText).toHaveBeenCalledWith('secret-token'))
  })

  it('剪贴板不可用时提示复制失败而不是显示已复制', async () => {
    const secretFields: ConfigFieldDto[] = [
      { key: 'token', label: '访问令牌', kind: 'password', value: 'secret-token' },
    ]
    invokeMock.mockImplementation(async (method: string) => {
      if (method === 'settings.plugins.getConfigSchema') {
        return { fields: secretFields, config: {} }
      }
      return null
    })
    Object.defineProperty(navigator, 'clipboard', { value: undefined, configurable: true })

    render(<Harness pluginId="p1" onSaved={() => undefined} />)
    const copy = await screen.findByRole('button', { name: '复制内容' })
    fireEvent.click(copy)

    expect(await screen.findByText('当前环境不支持剪贴板复制，请手动选择文本复制')).toBeInTheDocument()
    expect(copy).toHaveAttribute('title', '复制')
  })
})
