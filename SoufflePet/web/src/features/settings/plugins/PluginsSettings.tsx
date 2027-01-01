// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { Blocks, FolderOpen, RefreshCw, RotateCcw, Settings2, Upload } from 'lucide-react'
import { useCallback, useEffect, useRef, useState } from 'react'
import { invoke } from '@/bridge/client'
import type { PluginDto } from '@/bridge/contracts'
import { invalidateSlashCommands } from '@/features/chat/slashCommands'
import { useToastStore } from '@/stores/toastStore'
import { Dialog } from '@/ui/Dialog'
import {
  PluginConfigForm,
  type PluginConfigFormHandle,
  type PluginConfigFormState,
} from './PluginConfigForm'
import { errorMessage, SettingsCard, SettingsEmpty, SettingsError, Toggle } from '../shared/SettingsShared'

interface PluginsListPayload {
  plugins: PluginDto[]
  installDir: string
}

const STATE_LABELS: Record<string, string> = {
  enabled: '已加载',
  disabled: '已停用',
  loading: '加载中',
  discovered: '已发现',
  failed: '加载失败',
}

export function PluginsSettings() {
  const pushToast = useToastStore((state) => state.push)
  const [data, setData] = useState<PluginsListPayload | null>(null)
  const [configPlugin, setConfigPlugin] = useState<PluginDto | null>(null)
  const [configState, setConfigState] = useState<PluginConfigFormState>({
    dirty: false,
    busy: false,
    canSave: false,
  })
  const [confirmDiscard, setConfirmDiscard] = useState(false)
  const [busyId, setBusyId] = useState<string | null>(null)
  const configFormRef = useRef<PluginConfigFormHandle>(null)
  const resetConfigState = useCallback(
    () => setConfigState({ dirty: false, busy: false, canSave: false }),
    [],
  )
  const handleConfigState = useCallback((state: PluginConfigFormState) => setConfigState(state), [])
  const [importing, setImporting] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const load = useCallback(async () => {
    try {
      setData(await invoke<PluginsListPayload>('settings.plugins.list'))
      setError(null)
    } catch (loadError) {
      setError(`读取插件失败：${errorMessage(loadError)}`)
    }
  }, [])

  useEffect(() => {
    void load()
  }, [load])

  const setEnabled = async (plugin: PluginDto, enabled: boolean) => {
    setBusyId(plugin.id)
    try {
      const updated = await invoke<PluginDto>('settings.plugins.setEnabled', { id: plugin.id, enabled })
      invalidateSlashCommands()
      setData((current) =>
        current
          ? { ...current, plugins: current.plugins.map((item) => (item.id === plugin.id ? updated : item)) }
          : current,
      )
    } catch (toggleError) {
      setError(`切换插件失败：${errorMessage(toggleError)}`)
    } finally {
      setBusyId(null)
    }
  }

  const importPlugin = async () => {
    setImporting(true)
    try {
      const result = await invoke<{ success: boolean; message: string; pluginId?: string }>(
        'settings.plugins.import',
      )
      pushToast({ level: result.success ? 'success' : 'info', text: result.message })
      await load()
      if (result.success) invalidateSlashCommands()
      if (result.pluginId) {
        const plugin = data?.plugins.find((item) => item.id === result.pluginId)
        if (plugin?.hasConfig) {
          resetConfigState()
          setConfigPlugin(plugin)
        }
      }
    } catch (importError) {
      setError(`导入插件失败：${errorMessage(importError)}`)
    } finally {
      setImporting(false)
    }
  }

  return (
    <div className="settings-stack">
      <SettingsError message={error} />

      <SettingsCard
        title="插件"
        desc="插件可以向模型提供工具，或对回复正文做后处理；启停与配置保存立即生效。"
        actions={
          <>
            <button type="button" className="btn btn-sm btn-ghost" onClick={() => void load()}>
              <RefreshCw size={13} /> 刷新
            </button>
            <button type="button" className="btn btn-sm btn-primary" disabled={importing} onClick={() => void importPlugin()}>
              <Upload size={13} /> {importing ? '导入中…' : '导入插件'}
            </button>
          </>
        }
      >
        <div className="settings-footnote">安装目录：{data?.installDir}</div>
        {!data ? (
          <SettingsEmpty>正在读取插件…</SettingsEmpty>
        ) : data.plugins.length === 0 ? (
          <SettingsEmpty>还没有发现插件；把插件目录放进安装目录后刷新。</SettingsEmpty>
        ) : (
          <div className="settings-rows">
            {data.plugins.map((plugin) => (
              <div className="settings-row" key={plugin.id}>
                <span className="settings-plugin-icon inline-flex h-7.5 w-7.5 flex-none items-center justify-center rounded-sm bg-surface-2 text-accent-text">
                  <Blocks size={16} />
                </span>
                <div className="settings-row-main" style={{ cursor: 'default' }}>
                  <span className="settings-list-title">
                    {plugin.name}
                    <span className="settings-badge">{plugin.builtIn ? '内置' : '用户'}</span>
                    <span className="settings-badge" data-state={plugin.state}>
                      {STATE_LABELS[plugin.state] ?? plugin.state}
                    </span>
                  </span>
                  {/* 版本与工具数放在描述之前，避免描述过长被省略号截断时丢失关键信息。 */}
                  <span className="settings-list-desc">
                    {plugin.version ? `v${plugin.version}` : ''}
                    {plugin.toolNames.length > 0 ? `${plugin.version ? ' · ' : ''}${plugin.toolNames.length} 个工具` : ''}
                    {plugin.version || plugin.toolNames.length > 0 ? ' · ' : ''}
                    {plugin.description || '没有说明'}
                  </span>
                  {plugin.error ? <span className="settings-row-error">{plugin.error}</span> : null}
                </div>
                {plugin.hasConfig ? (
                  <button
                    type="button"
                    className="icon-btn"
                    aria-label={`配置插件 ${plugin.id}`}
                    title="插件配置"
                    onClick={() => {
                      resetConfigState()
                      setConfigPlugin(plugin)
                    }}
                  >
                    <Settings2 size={14} />
                  </button>
                ) : null}
                <button
                  type="button"
                  className="icon-btn"
                  aria-label={`打开插件目录 ${plugin.id}`}
                  title={plugin.directory}
                  onClick={async () => {
                    try {
                      await invoke('settings.skills.openFolder', { path: plugin.directory })
                    } catch (openError) {
                      pushToast({ level: 'error', text: `打开目录失败：${errorMessage(openError)}` })
                    }
                  }}
                >
                  <FolderOpen size={14} />
                </button>
                <Toggle
                  checked={plugin.state === 'enabled'}
                  disabled={busyId === plugin.id || plugin.state === 'loading'}
                  onChange={(enabled) => void setEnabled(plugin, enabled)}
                  label={plugin.state === 'enabled' ? '已启用' : '已停用'}
                />
              </div>
            ))}
          </div>
        )}
      </SettingsCard>

      <Dialog
        open={configPlugin !== null}
        onOpenChange={(open) => {
          if (open) return
          if (configState.dirty) setConfirmDiscard(true)
          else {
            resetConfigState()
            setConfigPlugin(null)
          }
        }}
        title={`配置「${configPlugin?.name ?? ''}」`}
        description="字段来自插件清单的 configSchema；保存后写入 ~/.souffle/plugin-configs 并重载插件。"
        size="wide"
        footer={
          <div className="flex items-center justify-between gap-3">
            <span className="inline-flex items-center gap-1.5 text-[12px] text-text-3">
              {configState.dirty ? (
                <>
                  <span className="inline-block h-1.5 w-1.5 rounded-full bg-accent" aria-hidden="true" />
                  有未保存的修改
                </>
              ) : (
                '所有修改已保存'
              )}
            </span>
            <div className="flex items-center gap-2">
              <button
                type="button"
                className="btn btn-sm btn-ghost"
                disabled={!configState.dirty || configState.busy}
                onClick={() => configFormRef.current?.reset()}
              >
                <RotateCcw size={13} /> 撤销修改
              </button>
              <button
                type="button"
                className="btn btn-sm btn-primary"
                disabled={configState.busy || !configState.canSave}
                onClick={() => void configFormRef.current?.save()}
              >
                {configState.busy ? '保存中…' : '保存配置'}
              </button>
            </div>
          </div>
        }
      >
        {configPlugin ? (
          <PluginConfigForm
            ref={configFormRef}
            pluginId={configPlugin.id}
            onStateChange={handleConfigState}
            onSaved={() => {
              resetConfigState()
              setConfigPlugin(null)
              void load()
              pushToast({ level: 'success', text: '插件配置已保存' })
            }}
          />
        ) : null}
      </Dialog>

      <Dialog
        open={confirmDiscard}
        onOpenChange={setConfirmDiscard}
        title="放弃未保存的修改？"
        description="关闭配置窗口后，本次修改不会写入插件配置。"
      >
        <div className="dialog-actions">
          <button type="button" className="btn btn-ghost" onClick={() => setConfirmDiscard(false)}>
            继续编辑
          </button>
          <button
            type="button"
            className="btn btn-danger"
            onClick={() => {
              setConfirmDiscard(false)
              resetConfigState()
              setConfigPlugin(null)
            }}
          >
            放弃修改
          </button>
        </div>
      </Dialog>
    </div>
  )
}