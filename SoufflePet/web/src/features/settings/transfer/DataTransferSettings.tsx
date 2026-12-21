// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { useState } from 'react'
import { invoke } from '@/bridge/client'
import type { DataExportResultDto, DataImportResultDto } from '@/bridge/contracts'
import { BridgeError } from '@/bridge/protocol'
import { useToastStore } from '@/stores/toastStore'
import { Dialog } from '@/ui/Dialog'
import { errorMessage, SettingsCard, SettingsError } from '../shared/SettingsShared'

type BusyAction = 'export' | 'import' | null

export function DataTransferSettings() {
  const pushToast = useToastStore((state) => state.push)
  const [busy, setBusy] = useState<BusyAction>(null)
  const [confirmOpen, setConfirmOpen] = useState(false)
  const [restarting, setRestarting] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const locked = busy !== null || restarting

  const exportBackup = async () => {
    setBusy('export')
    setError(null)
    try {
      const result = await invoke<DataExportResultDto>('settings.data.export', undefined, 0)
      if (!result.cancelled) {
        pushToast({ level: 'success', text: `已导出备份：${result.fileName ?? '备份文件'}` })
      }
    } catch (exportError) {
      setError(`导出失败：${errorMessage(exportError)}`)
    } finally {
      setBusy(null)
    }
  }

  const importBackup = async () => {
    setBusy('import')
    setError(null)
    try {
      const result = await invoke<DataImportResultDto>('settings.data.import', undefined, 0)
      setConfirmOpen(false)
      if (result.cancelled) return
      if (result.restarting) setRestarting(true)
    } catch (importError) {
      setConfirmOpen(false)
      if (importError instanceof BridgeError && importError.code === 'bridge_unavailable') {
        setRestarting(true)
        return
      }
      setError(`导入失败：${errorMessage(importError)}`)
    } finally {
      setBusy(null)
    }
  }

  return (
    <div className="settings-stack">
      <SettingsError message={error} />

      {restarting ? (
        <div
          className="rounded-md border border-line bg-surface-2 p-4 text-[13px] leading-[1.6] text-text-1"
          role="status"
        >
          导入准备完成，应用即将重启…
        </div>
      ) : null}

      <SettingsCard
        title="导出数据"
        desc="将当前数据目录整体打包为 ZIP，用于迁移到另一台电脑或留作备份。"
        actions={
          <button
            type="button"
            className="btn btn-primary"
            disabled={locked}
            onClick={() => void exportBackup()}
          >
            {busy === 'export' ? '正在导出…' : '导出备份'}
          </button>
        }
      >
        <div className="text-[12.5px] leading-[1.6] text-text-3">
          压缩包内以 .souffle/ 为根，包含人设、记忆、会话、模型、插件、MCP 配置与附件等全部数据。
        </div>
      </SettingsCard>

      <SettingsCard
        title="导入数据"
        desc="从备份 ZIP 恢复全部数据；导入会覆盖当前数据并自动重启应用。"
        actions={
          <button
            type="button"
            className="btn btn-danger"
            disabled={locked}
            onClick={() => setConfirmOpen(true)}
          >
            {busy === 'import' ? '正在导入…' : '导入备份'}
          </button>
        }
      >
        <div className="text-[12.5px] leading-[1.6] text-text-3">
          备份未加密，可能包含 API 密钥、平台凭据、MCP/OAuth token、聊天记录、附件与插件程序集。
          请妥善保管，并只导入来自可信来源的备份。
        </div>
      </SettingsCard>

      <Dialog
        open={confirmOpen}
        onOpenChange={(open) => {
          if (busy !== 'import') setConfirmOpen(open)
        }}
        title="覆盖当前数据并导入？"
        description="当前设置、会话、模型、插件与全部用户数据会被备份内容整体替换，应用随后自动重启。此操作无法撤销。"
      >
        <div className="dialog-actions">
          <button
            type="button"
            className="btn btn-ghost"
            disabled={busy === 'import'}
            onClick={() => setConfirmOpen(false)}
          >
            取消
          </button>
          <button
            type="button"
            className="btn btn-danger"
            disabled={busy === 'import'}
            onClick={() => void importBackup()}
          >
            {busy === 'import' ? '正在导入…' : '覆盖并重启'}
          </button>
        </div>
      </Dialog>
    </div>
  )
}
