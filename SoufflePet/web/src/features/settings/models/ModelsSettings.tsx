// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { CheckCircle2, ChevronDown, ChevronRight, FileArchive, FolderOpen, RefreshCw, Trash2 } from 'lucide-react'
import { useCallback, useEffect, useState } from 'react'
import { invoke } from '@/bridge/client'
import type { Live2DModelDto } from '@/bridge/contracts'
import { useToastStore } from '@/stores/toastStore'
import { Dialog } from '@/ui/Dialog'
import { errorMessage, SettingsCard, SettingsEmpty, SettingsError } from '../shared/SettingsShared'

interface ModelsListPayload {
  models: Live2DModelDto[]
  activeIndex: number
}

interface ModelDraft {
  index: number
  watermarkPartId: string
  gameExpression: string
  musicExpression: string
}

export function ModelsSettings() {
  const pushToast = useToastStore((state) => state.push)
  const [data, setData] = useState<ModelsListPayload | null>(null)
  const [busy, setBusy] = useState(false)
  const [removing, setRemoving] = useState<number | null>(null)
  const [editing, setEditing] = useState<ModelDraft | null>(null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const load = useCallback(async () => {
    try {
      setData(await invoke<ModelsListPayload>('settings.models.list'))
      setError(null)
    } catch (loadError) {
      setError(`读取 Live2D 模型失败：${errorMessage(loadError)}`)
    }
  }, [])

  useEffect(() => {
    void load()
  }, [load])

  const importModel = async (folder: boolean) => {
    setBusy(true)
    try {
      const result = await invoke<{ models: Live2DModelDto[]; message: string }>(
        folder ? 'settings.models.importFolder' : 'settings.models.importArchive',
      )
      pushToast({ level: 'success', text: result.message })
      setEditing(null)
      await load()
    } catch (importError) {
      setError(`导入失败：${errorMessage(importError)}`)
    } finally {
      setBusy(false)
    }
  }

  const remove = async () => {
    if (removing === null) return
    setBusy(true)
    try {
      const result = await invoke<ModelsListPayload>('settings.models.remove', { index: removing })
      setData(result)
      setRemoving(null)
      setEditing(null)
      setError(null)
      pushToast({ level: 'success', text: '已移除模型' })
    } catch (removeError) {
      setError(`移除失败：${errorMessage(removeError)}`)
    } finally {
      setBusy(false)
    }
  }

  const setActive = async (index: number) => {
    try {
      await invoke('settings.models.setActive', { index })
      await load()
      pushToast({ level: 'success', text: '已切换桌宠模型' })
    } catch (activeError) {
      setError(`切换失败：${errorMessage(activeError)}`)
    }
  }

  const validate = async (index: number) => {
    try {
      const result = await invoke<{ ok: boolean; message: string }>('settings.models.validate', { index })
      pushToast({ level: result.ok ? 'success' : 'error', text: result.message })
    } catch (validateError) {
      setError(`校验失败：${errorMessage(validateError)}`)
    }
  }

  const toggleAdvanced = (index: number, model: Live2DModelDto) => {
    setEditing((current) =>
      current?.index === index
        ? null
        : {
            index,
            watermarkPartId: model.watermarkPartId ?? '',
            gameExpression: model.gameExpression ?? '',
            musicExpression: model.musicExpression ?? '',
          },
    )
  }

  const saveAdvanced = async () => {
    if (!editing) return
    setSaving(true)
    try {
      const result = await invoke<ModelsListPayload & { message: string }>('settings.models.update', {
        index: editing.index,
        watermarkPartId: editing.watermarkPartId,
        gameExpression: editing.gameExpression,
        musicExpression: editing.musicExpression,
      })
      setData({ models: result.models, activeIndex: result.activeIndex })
      setEditing(null)
      setError(null)
      pushToast({ level: 'success', text: result.message })
    } catch (saveError) {
      setError(`保存模型参数失败：${errorMessage(saveError)}`)
    } finally {
      setSaving(false)
    }
  }

  return (
    <div className="settings-stack">
      <SettingsError message={error} />

      <SettingsCard
        title="Live2D 模型"
        desc="模型目录在用户数据目录的 .souffle/models 下；切换后桌宠会立即重载。"
        actions={
          <>
            <button type="button" className="btn btn-sm btn-ghost" disabled={busy} onClick={() => void importModel(true)}>
              <FolderOpen size={13} /> 导入目录
            </button>
            <button type="button" className="btn btn-sm btn-primary" disabled={busy} onClick={() => void importModel(false)}>
              <FileArchive size={13} /> 导入压缩包
            </button>
            <button type="button" className="icon-btn" aria-label="刷新模型列表" onClick={() => void load()}>
              <RefreshCw size={14} />
            </button>
          </>
        }
      >
        {!data ? (
          <SettingsEmpty>正在读取模型…</SettingsEmpty>
        ) : data.models.length === 0 ? (
          <SettingsEmpty>还没有模型；导入一个含 model3.json 的目录或压缩包。</SettingsEmpty>
        ) : (
          <div className="settings-model-cards flex flex-col gap-2">
            {data.models.map((model, index) => (
              <div
                className="settings-model-card rounded-sm border border-line bg-surface-1 px-3 py-[11px] data-[active=true]:border-accent"
                data-active={(index === data.activeIndex).toString()}
                key={`${model.name}-${index}`}
              >
                <div className="settings-model-head mb-[3px] flex flex-wrap items-center gap-2">
                  {model.iconUrl ? (
                    <img
                      className="settings-model-icon h-10 w-10 flex-none rounded-sm border border-line bg-surface-2 object-cover"
                      src={model.iconUrl}
                      alt=""
                      loading="lazy"
                    />
                  ) : null}
                  <span className="settings-model-name-big text-[13px] font-[650] text-text-1">{model.name}</span>
                  {index === data.activeIndex ? (
                    <span className="settings-badge" data-state="enabled">
                      <CheckCircle2 size={11} /> 当前模型
                    </span>
                  ) : null}
                  {!model.valid ? <span className="settings-badge" data-state="failed">无效</span> : null}
                </div>
                <div className="settings-list-desc">{model.directory}</div>
                <div className="settings-list-desc">
                  游戏表情：{model.gameExpression || '—'} · 音乐表情：{model.musicExpression || '—'}
                </div>
                {model.error ? <div className="settings-row-error">{model.error}</div> : null}
                <div className="flex flex-wrap items-center justify-end gap-1.5">
                  <button
                    type="button"
                    className="btn btn-sm btn-ghost"
                    disabled={index === data.activeIndex}
                    onClick={() => void setActive(index)}
                  >
                    设为当前
                  </button>
                  <button type="button" className="btn btn-sm btn-ghost" onClick={() => void validate(index)}>
                    校验
                  </button>
                  <button type="button" className="btn btn-sm btn-ghost" onClick={() => toggleAdvanced(index, model)}>
                    {editing?.index === index ? <ChevronDown size={13} /> : <ChevronRight size={13} />}
                    高级设置
                  </button>
                  <button type="button" className="btn btn-sm btn-danger" onClick={() => setRemoving(index)}>
                    <Trash2 size={13} /> 移除
                  </button>
                </div>

                {editing?.index === index ? (
                  <div className="settings-model-advanced mt-2.5 border-t border-dashed border-line pt-2.5">
                    <div className="settings-form">
                      <div className="field">
                        <label className="field-label" htmlFor={`model-watermark-${index}`}>水印部件 Id</label>
                        <input
                          id={`model-watermark-${index}`}
                          className="input"
                          value={editing.watermarkPartId}
                          placeholder="留空表示不处理水印"
                          onChange={(event) =>
                            setEditing({ ...editing, watermarkPartId: event.target.value })
                          }
                        />
                        <span className="field-hint">模型加载时把该部件的透明度压到 0；须与 cdi3.json 里的 Id 一致。</span>
                      </div>
                      <div className="settings-grid-2">
                        <div className="field">
                          <label className="field-label" htmlFor={`model-game-${index}`}>游戏表情</label>
                          <input
                            id={`model-game-${index}`}
                            className="input"
                            value={editing.gameExpression}
                            placeholder="留空表示不切换"
                            onChange={(event) =>
                              setEditing({ ...editing, gameExpression: event.target.value })
                            }
                          />
                        </div>
                        <div className="field">
                          <label className="field-label" htmlFor={`model-music-${index}`}>音乐表情</label>
                          <input
                            id={`model-music-${index}`}
                            className="input"
                            value={editing.musicExpression}
                            placeholder="留空表示不切换"
                            onChange={(event) =>
                              setEditing({ ...editing, musicExpression: event.target.value })
                            }
                          />
                        </div>
                      </div>
                      <span className="field-hint">表情名须是该模型 model3.json 里已登记的名字，留空表示不切换。</span>
                    </div>
                    <div className="flex flex-wrap items-center justify-end gap-1.5">
                      <button type="button" className="btn btn-sm btn-ghost" disabled={saving} onClick={() => setEditing(null)}>
                        取消
                      </button>
                      <button type="button" className="btn btn-sm btn-primary" disabled={saving} onClick={() => void saveAdvanced()}>
                        保存参数
                      </button>
                    </div>
                  </div>
                ) : null}
              </div>
            ))}
          </div>
        )}
      </SettingsCard>

      <Dialog
        open={removing !== null}
        onOpenChange={(open) => {
          if (!open) setRemoving(null)
        }}
        title="移除 Live2D 模型"
        description={`「${removing !== null ? data?.models[removing]?.name ?? '' : ''}」的模型目录会被删除，无法撤销。`}
      >
        <div className="dialog-actions">
          <button type="button" className="btn btn-ghost" onClick={() => setRemoving(null)}>
            取消
          </button>
          <button type="button" className="btn btn-danger" disabled={busy} onClick={() => void remove()}>
            移除
          </button>
        </div>
      </Dialog>
    </div>
  )
}