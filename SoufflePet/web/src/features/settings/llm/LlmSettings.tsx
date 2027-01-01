// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { Check, Copy, Eye, EyeOff, Plus, RefreshCw, Trash2 } from 'lucide-react'
import { useEffect, useRef, useState } from 'react'
import { invoke } from '@/bridge/client'
import type { ChatModelDto, ProviderDto } from '@/bridge/contracts'
import { useToastStore } from '@/stores/toastStore'
import { ConfirmDeleteDialog, errorMessage, SettingsCard, SettingsEmpty, SettingsError, Toggle } from '../shared/SettingsShared'
import { useNamedListEditor } from '../shared/useNamedListEditor'

interface LlmListPayload {
  providers: ProviderDto[]
  enabledModels: ChatModelDto[]
  defaultKey: string | null
  auxiliaryModelKeys?: string[]
  titleGenerationEnabled?: boolean
}

function cloneProvider(provider: ProviderDto): ProviderDto {
  return { ...provider, models: provider.models.map((model) => ({ ...model })) }
}

export function LlmSettings() {
  const pushToast = useToastStore((state) => state.push)
  const [newModel, setNewModel] = useState('')
  const [fetching, setFetching] = useState(false)
  const [fetchStatus, setFetchStatus] = useState('')
  const [showKey, setShowKey] = useState(false)
  const [keyCopied, setKeyCopied] = useState(false)
  // 辅助模型：三个槽位（顺序即优先级）+ 标题生成开关
  const [auxKeys, setAuxKeys] = useState<string[]>(['', '', ''])
  const [titleEnabled, setTitleEnabled] = useState(true)
  const [auxBusy, setAuxBusy] = useState(false)
  const auxInitialized = useRef(false)

  // 切换/新建提供商时清掉面板内的临时状态：提示、待添加的模型、密钥可见性与复制反馈
  const resetTransient = () => {
    setFetchStatus('')
    setNewModel('')
    setShowKey(false)
    setKeyCopied(false)
  }

  const {
    data,
    selected,
    setSelected,
    draft,
    setDraft,
    originalName,
    setCreating,
    busy,
    error,
    setError,
    confirmDelete,
    setConfirmDelete,
    load,
    startNew,
    save,
    remove,
  } = useNamedListEditor<LlmListPayload, ProviderDto>({
    listMethod: 'settings.llm.list',
    items: (payload) => payload.providers,
    nameOf: (provider) => provider.name,
    sync: (provider) => (provider ? cloneProvider(provider) : null),
    create: (name) => ({ name, baseUrl: '', apiKey: '', models: [], enabled: true }),
    newNameBase: '新提供商',
    saveMethod: 'settings.llm.saveProvider',
    deleteMethod: 'settings.llm.deleteProvider',
    savedToast: '已保存提供商配置',
    deletedToast: (name) => `已删除提供商「${name}」`,
    loadError: '读取对话模型失败',
    onSync: resetTransient,
  })

  // 首次拿到后端数据时，把辅助模型与标题生成开关灌进本地状态（之后不再覆盖，避免冲掉未保存的编辑）
  useEffect(() => {
    if (!data || auxInitialized.current) return
    auxInitialized.current = true
    const keys = data.auxiliaryModelKeys ?? []
    setAuxKeys([keys[0] ?? '', keys[1] ?? '', keys[2] ?? ''])
    setTitleEnabled(data.titleGenerationEnabled ?? true)
  }, [data])

  const fetchModels = async () => {
    if (!draft || fetching) return
    setFetching(true)
    setFetchStatus('正在获取模型列表…')
    try {
      const result = await invoke<{ modelIds: string[] }>('settings.llm.fetchModels', {
        baseUrl: draft.baseUrl,
        apiKey: draft.apiKey,
      })
      if (result.modelIds.length === 0) {
        setFetchStatus('接口没有返回模型，已保留当前列表；可以手动添加')
        return
      }

      // 以接口返回为准重建清单：上游已下架的模型直接移除，保留的项沿用本地自定义名称与启用状态
      const upstream = new Set(result.modelIds.map((id) => id.toLowerCase()))
      const existing = new Map(draft.models.map((model) => [model.modelId.toLowerCase(), model]))
      const models = result.modelIds.map(
        (modelId) =>
          existing.get(modelId.toLowerCase()) ?? { modelId, isActive: false, supportsReasoning: false },
      )
      const additions = result.modelIds.filter((id) => !existing.has(id.toLowerCase())).length
      const removed = draft.models.filter((model) => !upstream.has(model.modelId.toLowerCase())).length

      setDraft({ ...draft, models })
      setFetchStatus(
        `获取到 ${result.modelIds.length} 个模型，新增 ${additions} 个${removed > 0 ? `，移除 ${removed} 个` : ''}`,
      )
    } catch (fetchError) {
      setFetchStatus(`获取失败：${errorMessage(fetchError)}`)
    } finally {
      setFetching(false)
    }
  }

  const addModel = () => {
    if (!draft) return
    const modelId = newModel.trim()
    if (!modelId) return
    if (draft.models.some((model) => model.modelId.toLowerCase() === modelId.toLowerCase())) {
      setFetchStatus(`「${modelId}」已在列表中`)
      return
    }

    setDraft({ ...draft, models: [...draft.models, { modelId, isActive: true, supportsReasoning: false }] })
    setNewModel('')
  }

  const copyApiKey = async () => {
    if (!draft?.apiKey) return
    try {
      await navigator.clipboard.writeText(draft.apiKey)
      setKeyCopied(true)
      window.setTimeout(() => setKeyCopied(false), 1200)
    } catch {
      pushToast({ level: 'error', text: '复制失败，请显示密钥后手动复制' })
    }
  }

  const activeCount = draft?.models.filter((model) => model.isActive).length ?? 0

  const saveAuxiliary = async () => {
    if (!data) return
    setAuxBusy(true)
    try {
      const keys = auxKeys.map((key) => key.trim()).filter((key) => key.length > 0)
      await invoke('settings.llm.setAuxiliary', { keys })
      pushToast({ level: 'success', text: '已保存辅助模型设置' })
    } catch (auxError) {
      setError(`保存辅助模型失败：${errorMessage(auxError)}`)
    } finally {
      setAuxBusy(false)
    }
  }

  const setTitleGeneration = async (enabled: boolean) => {
    setTitleEnabled(enabled)
    try {
      await invoke('settings.llm.setTitleGeneration', { enabled })
    } catch (titleError) {
      setTitleEnabled(!enabled)
      setError(`保存标题生成开关失败：${errorMessage(titleError)}`)
    }
  }

  return (
    <div className="settings-stack">
      <SettingsError message={error} />

      <SettingsCard title="默认模型" desc="新会话使用；也可以在每个会话的输入框下方临时切换。">
        <select
          className="select"
          value={data?.defaultKey ?? ''}
          disabled={!data || data.enabledModels.length === 0}
          onChange={async (event) => {
            if (!data) return
            try {
              await invoke('settings.llm.setDefault', { key: event.target.value })
              await load(selected ?? undefined)
            } catch (defaultError) {
              setError(`设置默认模型失败：${errorMessage(defaultError)}`)
            }
          }}
        >
          <option value="">未选择</option>
          {data?.enabledModels.map((model) => (
            <option key={model.key} value={model.key}>
              {model.provider} · {model.name}
            </option>
          ))}
        </select>
      </SettingsCard>

      <SettingsCard
        title="辅助模型"
        desc="用于生成会话标题等辅助用途，不参与主对话模型的选择；前一个不可用时按顺序回退下一个（最多 3 个）。"
      >
        <div className="settings-form">
          {[0, 1, 2].map((slot) => (
            <div className="field" key={slot}>
              <label className="field-label" htmlFor={`llm-aux-${slot}`}>
                辅助模型 {slot + 1}
              </label>
              <select
                id={`llm-aux-${slot}`}
                className="select"
                disabled={!data || data.enabledModels.length === 0}
                value={auxKeys[slot] ?? ''}
                onChange={(event) => {
                  const next = [...auxKeys]
                  next[slot] = event.target.value
                  setAuxKeys(next)
                }}
              >
                <option value="">（不使用）</option>
                {data?.enabledModels.map((model) => (
                  <option key={model.key} value={model.key}>
                    {model.provider} · {model.name}
                  </option>
                ))}
              </select>
            </div>
          ))}
          <div className="flex flex-wrap items-center justify-between gap-2">
            <span className="field-hint">顺序即优先级；未选择的位置会被忽略</span>
            <button type="button" className="btn btn-sm" disabled={auxBusy || !data} onClick={() => void saveAuxiliary()}>
              {auxBusy ? '保存中…' : '保存辅助模型'}
            </button>
          </div>
          <label className="settings-inline cursor-pointer items-center gap-2">
            <input
              type="checkbox"
              className="checkbox"
              checked={titleEnabled}
              onChange={(event) => void setTitleGeneration(event.target.checked)}
            />
            <span className="text-[13px] text-text-1">用辅助模型自动生成会话标题</span>
          </label>
        </div>
      </SettingsCard>

      <div className="settings-split">
        <div className="settings-list">
          <div className="settings-list-head">
            <span>提供商</span>
            <button type="button" className="btn btn-sm btn-ghost" onClick={startNew}>
              <Plus size={13} /> 新增
            </button>
          </div>
          {data?.providers.length === 0 ? (
            <SettingsEmpty>还没有提供商，先新增一个 OpenAI 兼容接口。</SettingsEmpty>
          ) : (
            data?.providers.map((provider) => (
              <button
                key={provider.name}
                type="button"
                className="settings-list-item"
                data-active={(provider.name === selected).toString()}
                onClick={() => {
                  setCreating(false)
                  setSelected(provider.name)
                }}
              >
                <span className="settings-list-title" title={provider.name}>
                  {provider.name}
                  {provider.enabled === false ? <span className="settings-badge">已禁用</span> : null}
                </span>
                <span className="settings-list-desc" title={provider.baseUrl}>{provider.baseUrl}</span>
              </button>
            ))
          )}
        </div>

        <div className="settings-editor">
          {!draft ? (
            <SettingsEmpty>选择左侧提供商，或新增一个。</SettingsEmpty>
          ) : (
            <SettingsCard
              title={originalName ? `编辑「${originalName}」` : '新建提供商'}
              desc="接口与密钥；模型清单在下方单独管理。"
              actions={
                originalName ? (
                  <button type="button" className="btn btn-sm btn-danger" onClick={() => setConfirmDelete(true)}>
                    <Trash2 size={13} /> 删除
                  </button>
                ) : null
              }
            >
              <div className="settings-form">
                <div className="field">
                  <label className="field-label" htmlFor="llm-name">提供商名称</label>
                  <input
                    id="llm-name"
                    className="input"
                    value={draft.name}
                    onChange={(event) => setDraft({ ...draft, name: event.target.value })}
                  />
                </div>
                <div className="field">
                  <label className="field-label" htmlFor="llm-url">接口地址</label>
                  <input
                    id="llm-url"
                    className="input"
                    placeholder="https://api.example.com/v1"
                    value={draft.baseUrl}
                    onChange={(event) => setDraft({ ...draft, baseUrl: event.target.value })}
                  />
                </div>
                <div className="field">
                  <Toggle
                    checked={draft.enabled !== false}
                    onChange={(enabled) => setDraft({ ...draft, enabled })}
                    label="启用此提供商"
                  />
                  <span className="field-hint">禁用后该提供商的所有模型都会从模型选择器移除，保存后生效。</span>
                </div>
                <div className="field">
                  <label className="field-label" htmlFor="llm-key">API 密钥</label>
                  <div className="settings-inline">
                    <input
                      id="llm-key"
                      className="input min-w-0 flex-1"
                      type={showKey ? 'text' : 'password'}
                      autoComplete="off"
                      spellCheck={false}
                      value={draft.apiKey}
                      onChange={(event) => setDraft({ ...draft, apiKey: event.target.value })}
                    />
                    <button
                      type="button"
                      className="icon-btn"
                      aria-label={showKey ? '隐藏 API 密钥' : '显示 API 密钥'}
                      title={showKey ? '隐藏' : '显示'}
                      onClick={() => setShowKey((value) => !value)}
                    >
                      {showKey ? <EyeOff size={14} /> : <Eye size={14} />}
                    </button>
                    <button
                      type="button"
                      className="icon-btn"
                      aria-label="复制 API 密钥"
                      title="复制"
                      disabled={!draft.apiKey}
                      onClick={() => void copyApiKey()}
                    >
                      {keyCopied ? <Check size={14} /> : <Copy size={14} />}
                    </button>
                  </div>
                </div>
              </div>
            </SettingsCard>
          )}
        </div>
      </div>

      {draft ? (
        <SettingsCard
          title="模型清单"
          desc={`共 ${draft.models.length} 个模型，已启用 ${activeCount} 个；勾选的模型会出现在对话窗口。`}
          actions={
            <button type="button" className="btn btn-sm btn-ghost" disabled={fetching} onClick={() => void fetchModels()}>
              <RefreshCw size={13} /> {fetching ? '获取中…' : '获取模型'}
            </button>
          }
        >
          <div className="settings-form">
            {fetchStatus ? <div className="field-hint">{fetchStatus}</div> : null}

            <div className="settings-model-table">
              <div className="settings-model-grid settings-model-head" aria-hidden="true">
                <span />
                <span>模型标识</span>
                <span>显示名称</span>
                <span>上下文窗口 (tokens)</span>
                <span>支持推理</span>
                <span>操作</span>
              </div>
              <div className="settings-model-scroll">
                {draft.models.length === 0 ? (
                  <div className="field-hint px-3 py-4">暂无模型；可以手填模型标识，或从接口获取。</div>
                ) : (
                  <div className="settings-model-rows">
                    {draft.models.map((model, index) => (
                      <div className="settings-model-grid settings-model-row" key={`${model.modelId}-${index}`}>
                        <input
                          className="checkbox settings-model-check"
                          type="checkbox"
                          checked={model.isActive}
                          onChange={(event) => {
                            const models = draft.models.map((item, itemIndex) =>
                              itemIndex === index ? { ...item, isActive: event.target.checked } : item,
                            )
                            setDraft({ ...draft, models })
                          }}
                          aria-label={`启用 ${model.modelId}`}
                        />
                        <span className="settings-model-id min-w-0 break-all font-mono text-[12px] leading-normal text-text-1">
                          {model.modelId}
                        </span>
                        <input
                          className="input settings-model-name h-7.5 w-full min-w-0"
                          placeholder="显示名称（可选）"
                          aria-label={`${model.modelId} 的显示名称`}
                          value={model.name ?? ''}
                          onChange={(event) => {
                            const models = draft.models.map((item, itemIndex) =>
                              itemIndex === index ? { ...item, name: event.target.value } : item,
                            )
                            setDraft({ ...draft, models })
                          }}
                        />
                        <input
                          className="input settings-model-context h-7.5 w-full min-w-0"
                          type="number"
                          min={65536}
                          step={1024}
                          placeholder="上下文（默认）"
                          value={model.contextWindowTokens ? String(model.contextWindowTokens) : ''}
                          onChange={(event) => {
                            const parsed = Number.parseInt(event.target.value, 10)
                            const contextWindowTokens = Number.isFinite(parsed) && parsed > 0 ? parsed : 0
                            const models = draft.models.map((item, itemIndex) =>
                              itemIndex === index ? { ...item, contextWindowTokens } : item,
                            )
                            setDraft({ ...draft, models })
                          }}
                          aria-label={`${model.modelId} 的上下文长度（token）`}
                        />
                        <label
                          className="settings-model-reasoning inline-flex items-center gap-1 text-[11.5px] text-text-2"
                          title="勾选后，该模型的对话请求会携带推理强度参数（reasoning_effort）"
                        >
                          <input
                            className="checkbox"
                            type="checkbox"
                            checked={model.supportsReasoning === true}
                            onChange={(event) => {
                              const models = draft.models.map((item, itemIndex) =>
                                itemIndex === index
                                  ? { ...item, supportsReasoning: event.target.checked }
                                  : item,
                              )
                              setDraft({ ...draft, models })
                            }}
                            aria-label={`${model.modelId} 支持推理强度`}
                          />
                          推理
                        </label>
                        <button
                          type="button"
                          className="icon-btn settings-model-remove"
                          aria-label={`移除模型 ${model.modelId}`}
                          onClick={() => setDraft({ ...draft, models: draft.models.filter((_, itemIndex) => itemIndex !== index) })}
                        >
                          <Trash2 size={12} />
                        </button>
                      </div>
                    ))}
                  </div>
                )}
              </div>
            </div>

            <div className="settings-inline">
              <input
                className="input"
                placeholder="手动添加模型标识，如 deepseek-chat"
                value={newModel}
                onChange={(event) => setNewModel(event.target.value)}
                onKeyDown={(event) => {
                  if (event.key === 'Enter') {
                    event.preventDefault()
                    addModel()
                  }
                }}
              />
              <button type="button" className="btn btn-sm" onClick={addModel}>
                添加
              </button>
            </div>

            <div className="flex flex-wrap items-center justify-between gap-2">
              <span className="field-hint">保存后立即生效</span>
              <button type="button" className="btn btn-primary" disabled={busy} onClick={() => void save()}>
                {busy ? '保存中…' : '保存配置'}
              </button>
            </div>
          </div>
        </SettingsCard>
      ) : null}

      <ConfirmDeleteDialog
        open={confirmDelete}
        onOpenChange={setConfirmDelete}
        title="删除提供商"
        description={`「${selected ?? ''}」及其模型配置会被移除，对话窗口将不再显示这些模型。`}
        busy={busy}
        onConfirm={() => void remove()}
      />
    </div>
  )
}
