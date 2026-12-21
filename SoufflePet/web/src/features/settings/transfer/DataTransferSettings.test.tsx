// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { BridgeError } from '@/bridge/protocol'
import { DataTransferSettings } from './DataTransferSettings'

const { invokeMock, pushToastMock } = vi.hoisted(() => ({
  invokeMock: vi.fn(),
  pushToastMock: vi.fn(),
}))

vi.mock('@/bridge/client', () => ({ invoke: invokeMock }))
vi.mock('@/stores/toastStore', () => ({
  useToastStore: (selector: (state: { push: typeof pushToastMock }) => unknown) =>
    selector({ push: pushToastMock }),
}))

describe('DataTransferSettings', () => {
  beforeEach(() => {
    invokeMock.mockReset()
    pushToastMock.mockReset()
  })

  it('渲染导出、导入卡片与敏感信息提示', () => {
    render(<DataTransferSettings />)

    expect(screen.getByText('导出数据')).toBeTruthy()
    expect(screen.getByText('导入数据')).toBeTruthy()
    expect(screen.getByRole('button', { name: '导出备份' })).toBeTruthy()
    expect(screen.getByRole('button', { name: '导入备份' })).toBeTruthy()
    expect(screen.getByText(/备份未加密/)).toBeTruthy()
  })

  it('导出成功提示文件名', async () => {
    invokeMock.mockResolvedValue({ cancelled: false, fileName: 'backup.zip' })
    render(<DataTransferSettings />)

    fireEvent.click(screen.getByRole('button', { name: '导出备份' }))

    await waitFor(() => {
      expect(invokeMock).toHaveBeenCalledWith('settings.data.export', undefined, 0)
      expect(pushToastMock).toHaveBeenCalledWith({ level: 'success', text: '已导出备份：backup.zip' })
    })
  })

  it('取消导出时不提示', async () => {
    invokeMock.mockResolvedValue({ cancelled: true })
    render(<DataTransferSettings />)

    fireEvent.click(screen.getByRole('button', { name: '导出备份' }))

    await waitFor(() => expect(pushToastMock).not.toHaveBeenCalled())
    expect((screen.getByRole('button', { name: '导出备份' }) as HTMLButtonElement).disabled).toBe(false)
  })

  it('导出失败显示错误', async () => {
    invokeMock.mockRejectedValue(new Error('磁盘已满'))
    render(<DataTransferSettings />)

    fireEvent.click(screen.getByRole('button', { name: '导出备份' }))

    const alert = await screen.findByRole('alert')
    expect(alert.textContent).toContain('导出失败：磁盘已满')
  })

  it('导入需确认，成功后进入重启提示', async () => {
    invokeMock.mockResolvedValue({ cancelled: false, restarting: true })
    render(<DataTransferSettings />)

    fireEvent.click(screen.getByRole('button', { name: '导入备份' }))
    expect(screen.getByText('覆盖当前数据并导入？')).toBeTruthy()
    expect(invokeMock).not.toHaveBeenCalled()

    fireEvent.click(screen.getByRole('button', { name: '覆盖并重启' }))

    await waitFor(() => expect(invokeMock).toHaveBeenCalledWith('settings.data.import', undefined, 0))
    const status = await screen.findByRole('status')
    expect(status.textContent).toContain('导入准备完成，应用即将重启…')
    expect((screen.getByRole('button', { name: '导入备份' }) as HTMLButtonElement).disabled).toBe(true)
  })

  it('取消导入选择器后恢复可用', async () => {
    invokeMock.mockResolvedValue({ cancelled: true, restarting: false })
    render(<DataTransferSettings />)

    fireEvent.click(screen.getByRole('button', { name: '导入备份' }))
    fireEvent.click(screen.getByRole('button', { name: '覆盖并重启' }))

    await waitFor(() => expect(invokeMock).toHaveBeenCalled())
    expect(screen.queryByRole('status')).toBeNull()
    expect((screen.getByRole('button', { name: '导入备份' }) as HTMLButtonElement).disabled).toBe(false)
  })

  it('宿主重启导致桥断开时同样显示重启提示', async () => {
    invokeMock.mockRejectedValue(new BridgeError('bridge_unavailable', '桥已关闭'))
    render(<DataTransferSettings />)

    fireEvent.click(screen.getByRole('button', { name: '导入备份' }))
    fireEvent.click(screen.getByRole('button', { name: '覆盖并重启' }))

    const status = await screen.findByRole('status')
    expect(status.textContent).toContain('导入准备完成，应用即将重启…')
    expect(screen.queryByRole('alert')).toBeNull()
  })
})
