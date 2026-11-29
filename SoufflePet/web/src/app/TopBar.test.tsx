// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { useUiStore } from '@/stores/uiStore'
import { TopBar } from './TopBar'

const { invokeMock } = vi.hoisted(() => ({ invokeMock: vi.fn() }))
vi.mock('@/bridge/client', () => ({ invoke: invokeMock }))

describe('TopBar 置顶按钮', () => {
  beforeEach(() => {
    invokeMock.mockReset()
    useUiStore.setState({ alwaysOnTop: false })
  })

  it('点击后立即切换激活态并调用宿主', async () => {
    invokeMock.mockImplementation(async (method: string) => {
      if (method === 'window.toggleTopmost') {
        return { visible: true, maximized: false, alwaysOnTop: true }
      }
      return null
    })

    render(<TopBar />)
    fireEvent.click(screen.getByRole('button', { name: '置顶窗口' }))

    // 乐观更新：不等 RPC 返回就把按钮切到激活态
    const pinned = screen.getByRole('button', { name: '取消置顶' })
    expect(pinned).toHaveAttribute('aria-pressed', 'true')
    expect(invokeMock).toHaveBeenCalledWith('window.toggleTopmost')

    await waitFor(() => expect(useUiStore.getState().alwaysOnTop).toBe(true))
  })

  it('切换失败时回滚状态', async () => {
    invokeMock.mockRejectedValue(new Error('boom'))

    render(<TopBar />)
    fireEvent.click(screen.getByRole('button', { name: '置顶窗口' }))

    await waitFor(() => expect(useUiStore.getState().alwaysOnTop).toBe(false))
    expect(screen.getByRole('button', { name: '置顶窗口' })).toHaveAttribute('aria-pressed', 'false')
  })

  it('请求未完成前的连续点击只触发一次', async () => {
    let finish: (value: unknown) => void = () => undefined
    invokeMock.mockImplementation(
      () => new Promise((resolve) => {
        finish = resolve
      }),
    )

    render(<TopBar />)
    const button = screen.getByRole('button', { name: '置顶窗口' })
    fireEvent.click(button)
    fireEvent.click(button)
    fireEvent.click(button)

    expect(invokeMock).toHaveBeenCalledTimes(1)
    await act(async () => {
      finish({ visible: true, maximized: false, alwaysOnTop: true })
    })
  })

  it('宿主广播的置顶状态会同步到按钮', async () => {
    // client.ts 收到 window.state 事件后调用 setWindowState，这里从 store 侧验证按钮跟随：
    // 例如宿主启动时从 ui-window.json 恢复置顶后广播，页面按钮要反映出来。
    render(<TopBar />)
    expect(screen.getByRole('button', { name: '置顶窗口' })).toHaveAttribute('aria-pressed', 'false')

    act(() => {
      useUiStore.getState().setWindowState({ alwaysOnTop: true })
    })

    const pinned = screen.getByRole('button', { name: '取消置顶' })
    expect(pinned).toHaveAttribute('aria-pressed', 'true')
    expect(pinned).toHaveAttribute('data-active', 'true')
    expect(invokeMock).not.toHaveBeenCalled()
  })
})
