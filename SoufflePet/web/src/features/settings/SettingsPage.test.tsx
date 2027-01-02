// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import type { PersonaDto } from '@/bridge/contracts'
import { useSessionStore } from '@/stores/sessionStore'
import { SettingsPage } from './SettingsPage'

const persona: PersonaDto = {
  petName: '小橘',
  systemPrompt: '你是小橘，说话简短。',
  defaultPetName: '舒芙蕾',
  defaultSystemPrompt: '你是「小橘」，一个性格活泼的桌宠。',
}

vi.mock('@/bridge/client', () => ({
  invoke: vi.fn(async (method: string) => (method === 'settings.persona.get' ? persona : null)),
}))

describe('SettingsPage', () => {
  beforeEach(() => {
    window.history.replaceState(null, '', '/')
    useSessionStore.setState({ activeId: null })
  })

  it('点击左上角返回主页面当前会话', () => {
    useSessionStore.setState({ activeId: 's1' })
    render(<SettingsPage panel="personalization" tab="persona" />)

    fireEvent.click(screen.getByRole('button', { name: '返回主页面' }))

    expect(window.location.hash).toBe('#/chat/s1')
  })

  it('没有活动会话时返回对话主页', () => {
    render(<SettingsPage panel="personalization" tab="persona" />)

    fireEvent.click(screen.getByRole('button', { name: '返回主页面' }))

    expect(window.location.hash).toBe('#/chat')
  })

  it('人设与记忆合并在个性化页内以页签切换', async () => {
    render(<SettingsPage panel="personalization" tab="persona" />)
    await waitFor(() => {
      expect(screen.getByLabelText('称呼')).toBeTruthy()
    })

    expect(screen.getByRole('button', { name: '个性化' })).toHaveAttribute('data-active', 'true')
    expect(screen.queryByRole('button', { name: '人设' })).toBeNull()
    expect(screen.queryByRole('button', { name: '记忆' })).toBeNull()
    expect(screen.getByRole('tab', { name: '人设' })).toHaveAttribute('aria-selected', 'true')
    expect(screen.getByRole('tab', { name: '记忆' })).toHaveAttribute('aria-selected', 'false')

    fireEvent.click(screen.getByRole('tab', { name: '记忆' }))
    expect(window.location.hash).toBe('#/settings/personalization/memory')
  })

  it('切换设置分类时写入路由', () => {
    render(<SettingsPage panel="personalization" tab="persona" />)

    fireEvent.click(screen.getByRole('button', { name: '外观' }))
    expect(window.location.hash).toBe('#/settings/appearance')
  })
})
