// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import type { BackgroundEntryDto, ThemeDto } from '@/bridge/contracts'
import { useThemeStore } from '@/stores/themeStore'
import { AppearanceSettings } from './AppearanceSettings'

vi.mock('@/bridge/client', () => ({ invoke: vi.fn() }))

import { invoke } from '@/bridge/client'

function makeTheme(overrides: Partial<ThemeDto> = {}): ThemeDto {
  return {
    mode: 'dark',
    modePreference: 'dark',
    accent: '#d97706',
    accentL: 0.66,
    accentC: 0.17,
    accentH: 55,
    followSystem: false,
    backgroundType: 'none',
    backgroundUrl: null,
    backgroundOpacity: 0.55,
    backgroundBlur: 0,
    ...overrides,
  }
}

let theme: ThemeDto
let library: BackgroundEntryDto[]
let seq: number

function presetBackground(entry: BackgroundEntryDto): void {
  library = [{ ...entry, active: true }]
  theme = makeTheme({ backgroundType: entry.type, backgroundUrl: entry.url })
  useThemeStore.setState({ theme })
}

beforeEach(() => {
  theme = makeTheme()
  library = []
  seq = 1
  useThemeStore.setState({ theme: makeTheme() })
  vi.mocked(invoke).mockReset()
  vi.mocked(invoke).mockImplementation(async (method: string, params?: unknown) => {
    const input = (params ?? {}) as { kind?: string; fileName?: string; opacity?: number; blur?: number; accent?: string }
    switch (method) {
      case 'settings.appearance.setAccent':
        theme = { ...theme, accent: String(input.accent ?? theme.accent), followSystem: false }
        return theme
      case 'settings.appearance.listBackgrounds':
        return { backgrounds: library.map((entry) => ({ ...entry })) }
      case 'settings.appearance.pickBackground': {
        const kind = input.kind === 'video' ? 'video' : 'image'
        const fileName = `new-${seq++}.${kind === 'video' ? 'mp4' : 'png'}`
        const url = `mock://${fileName}`
        for (const entry of library) entry.active = false
        library.unshift({ fileName, type: kind, url, active: true })
        theme = { ...theme, backgroundType: kind, backgroundUrl: url }
        return theme
      }
      case 'settings.appearance.setBackground': {
        const entry = library.find((item) => item.fileName === input.fileName)
        if (!entry) throw new Error(`背景文件不存在：${input.fileName}`)
        for (const item of library) item.active = item === entry
        theme = { ...theme, backgroundType: entry.type, backgroundUrl: entry.url }
        return theme
      }
      case 'settings.appearance.removeBackground': {
        const index = library.findIndex((item) => item.fileName === input.fileName)
        if (index < 0) throw new Error(`背景文件不存在：${input.fileName}`)
        const [removed] = library.splice(index, 1)
        if (removed.active) theme = { ...theme, backgroundType: 'none', backgroundUrl: null }
        return theme
      }
      case 'settings.appearance.clearBackground':
        for (const entry of library) entry.active = false
        theme = { ...theme, backgroundType: 'none', backgroundUrl: null }
        return theme
      case 'settings.appearance.setBackgroundOpacity':
        theme = { ...theme, backgroundOpacity: Number(input.opacity) }
        return theme
      case 'settings.appearance.setBackgroundBlur':
        theme = { ...theme, backgroundBlur: Number(input.blur) }
        return theme
      default:
        return theme
    }
  })
})

describe('AppearanceSettings 强调色', () => {
  it('已移除手动应用按钮，自定义强调色改动后自动保存', async () => {
    render(<AppearanceSettings />)
    expect(screen.queryByRole('button', { name: '应用强调色' })).toBeNull()

    fireEvent.change(screen.getByLabelText('自定义强调色'), { target: { value: '#123456' } })

    await waitFor(() => {
      expect(invoke).toHaveBeenCalledWith('settings.appearance.setAccent', { accent: '#123456' })
    })
  })
})

describe('AppearanceSettings 壁纸库', () => {
  it('初始加载壁纸库并标出当前使用中的壁纸', async () => {
    library = [
      { fileName: 'a.png', type: 'image', url: 'mock://a.png', active: true },
      { fileName: 'b.mp4', type: 'video', url: 'mock://b.mp4', active: false },
    ]
    theme = makeTheme({ backgroundType: 'image', backgroundUrl: 'mock://a.png' })
    useThemeStore.setState({ theme })

    render(<AppearanceSettings />)

    expect(await screen.findByText('使用中')).toBeTruthy()
    expect(screen.getByText('动态视频')).toBeTruthy()
    expect(screen.getByRole('button', { name: '当前使用的背景' }).getAttribute('aria-pressed')).toBe('true')
    expect(screen.getAllByRole('button', { name: '切换到此背景' })).toHaveLength(1)
    expect(invoke).toHaveBeenCalledWith('settings.appearance.listBackgrounds')
  })

  it('无背景模式下添加图片后立即出现在壁纸库并标为使用中', async () => {
    render(<AppearanceSettings />)
    expect(await screen.findByText(/还没有添加壁纸/)).toBeTruthy()

    fireEvent.click(screen.getByRole('button', { name: '添加图片' }))

    expect(await screen.findByText('使用中')).toBeTruthy()
    expect(invoke).toHaveBeenCalledWith('settings.appearance.pickBackground', { kind: 'image' }, 0)
    const active = screen.getByRole('button', { name: '当前使用的背景' })
    expect(active.querySelector('img')?.getAttribute('src')).toBe('mock://new-1.png')
    expect(screen.queryByText(/还没有添加壁纸/)).toBeNull()
  })

  it('点击壁纸库中的其他壁纸即切换为当前壁纸', async () => {
    library = [
      { fileName: 'a.png', type: 'image', url: 'mock://a.png', active: true },
      { fileName: 'b.png', type: 'image', url: 'mock://b.png', active: false },
    ]
    theme = makeTheme({ backgroundType: 'image', backgroundUrl: 'mock://a.png' })
    useThemeStore.setState({ theme })

    render(<AppearanceSettings />)
    fireEvent.click(await screen.findByRole('button', { name: '切换到此背景' }))

    await waitFor(() => {
      expect(invoke).toHaveBeenCalledWith('settings.appearance.setBackground', { fileName: 'b.png' })
    })
    await waitFor(() => {
      expect(screen.getByRole('button', { name: '当前使用的背景' }).getAttribute('aria-pressed')).toBe('true')
    })
    expect(useThemeStore.getState().theme.backgroundUrl).toBe('mock://b.png')
  })

  it('删除非当前壁纸不影响当前背景，删除当前壁纸后回到无背景', async () => {
    library = [
      { fileName: 'a.png', type: 'image', url: 'mock://a.png', active: true },
      { fileName: 'b.png', type: 'image', url: 'mock://b.png', active: false },
    ]
    theme = makeTheme({ backgroundType: 'image', backgroundUrl: 'mock://a.png' })
    useThemeStore.setState({ theme })

    render(<AppearanceSettings />)
    await screen.findByRole('button', { name: '当前使用的背景' })

    fireEvent.click(screen.getAllByRole('button', { name: '从壁纸库删除' })[1])
    await waitFor(() => {
      expect(invoke).toHaveBeenCalledWith('settings.appearance.removeBackground', { fileName: 'b.png' })
    })
    await waitFor(() => {
      expect(screen.getAllByRole('button', { name: '从壁纸库删除' })).toHaveLength(1)
    })
    expect(useThemeStore.getState().theme.backgroundType).toBe('image')

    fireEvent.click(screen.getByRole('button', { name: '从壁纸库删除' }))
    await waitFor(() => {
      expect(useThemeStore.getState().theme.backgroundType).toBe('none')
    })
    expect(screen.queryByRole('button', { name: '从壁纸库删除' })).toBeNull()
    expect(screen.getByRole('button', { name: '无背景' }).getAttribute('aria-pressed')).toBe('true')
    expect(screen.getByText(/还没有添加壁纸/)).toBeTruthy()
  })

  it('点击无背景只取消选用，壁纸仍保留在壁纸库', async () => {
    presetBackground({ fileName: 'a.png', type: 'image', url: 'mock://a.png', active: true })

    render(<AppearanceSettings />)
    await screen.findByText('使用中')
    fireEvent.click(screen.getByRole('button', { name: '无背景' }))

    await waitFor(() => {
      expect(invoke).toHaveBeenCalledWith('settings.appearance.clearBackground')
    })
    await waitFor(() => {
      expect(screen.queryByText('使用中')).toBeNull()
    })
    expect(screen.getByRole('button', { name: '切换到此背景' })).toBeTruthy()
    expect(useThemeStore.getState().theme.backgroundType).toBe('none')
  })

  it('删除失败时提示错误且当前背景保持不变', async () => {
    presetBackground({ fileName: 'a.png', type: 'image', url: 'mock://a.png', active: true })

    render(<AppearanceSettings />)
    await screen.findByText('使用中')
    vi.mocked(invoke).mockRejectedValueOnce(new Error('文件正被占用'))
    fireEvent.click(screen.getByRole('button', { name: '从壁纸库删除' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('删除背景失败：文件正被占用')
    expect(screen.getByRole('button', { name: '当前使用的背景' })).toBeTruthy()
    expect(useThemeStore.getState().theme.backgroundType).toBe('image')
  })
})
