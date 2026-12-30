// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { Check, Copy, Eye, EyeOff, Search, X } from 'lucide-react'
import { forwardRef, useEffect, useImperativeHandle, useMemo, useRef, useState } from 'react'
import { invoke } from '@/bridge/client'
import type { ConfigFieldDto } from '@/bridge/contracts'
import { errorMessage, SettingsError } from '../shared/SettingsShared'

export interface PluginConfigFormState {
  dirty: boolean
  busy: boolean
  canSave: boolean
}

export interface PluginConfigFormHandle {
  save: () => Promise<void>
  reset: () => void
}

interface ConfigSchemaPayload {
  fields: ConfigFieldDto[]
  config: Record<string, unknown>
}

function initialValue(field: ConfigFieldDto, config: Record<string, unknown>): unknown {
  if (field.value !== undefined && field.value !== null) return field.value
  return config[field.key]
}

function buildInitialValues(payload: ConfigSchemaPayload): Record<string, unknown> {
  const next: Record<string, unknown> = { ...(payload.config ?? {}) }
  for (const field of payload.fields) {
    next[field.key] = initialValue(field, payload.config ?? {})
  }
  return next
}

function displayValue(value: unknown): string {
  if (value === null || value === undefined) return ''
  if (Array.isArray(value)) return value.join('\n')
  return String(value)
}

/** 数字框在编辑期间保留原始字符串（否则 "0." 会被格式化成 "0"）；空串按 0，非法返回 null。 */
function parseNumber(raw: unknown): number | null {
  const text = String(raw ?? '').trim()
  if (text === '') return 0
  const parsed = Number(text)
  return Number.isFinite(parsed) ? parsed : null
}

/** 字段是否适合占满整行：多行文本、列表、密码（带操作按钮）以及说明较长的字段。 */
function isWideField(field: ConfigFieldDto): boolean {
  if (field.kind === 'multiline' || field.kind === 'list' || field.kind === 'password') return true
  return (field.description?.length ?? 0) > 64
}

export const PluginConfigForm = forwardRef<
  PluginConfigFormHandle,
  {
    pluginId: string
    onSaved: () => void
    onStateChange?: (state: PluginConfigFormState) => void
  }
>(function PluginConfigForm({ pluginId, onSaved, onStateChange }, ref) {
  const [schema, setSchema] = useState<ConfigSchemaPayload | null>(null)
  const [initialValues, setInitialValues] = useState<Record<string, unknown>>({})
  const [values, setValues] = useState<Record<string, unknown>>({})
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [query, setQuery] = useState('')
  const [revealed, setRevealed] = useState<Record<string, boolean>>({})
  const [copiedKey, setCopiedKey] = useState<string | null>(null)

  useEffect(() => {
    let alive = true
    setSchema(null)
    setError(null)
    setQuery('')
    setRevealed({})
    setCopiedKey(null)
    void (async () => {
      try {
        const payload = await invoke<ConfigSchemaPayload>('settings.plugins.getConfigSchema', { id: pluginId })
        if (!alive) return
        const initial = buildInitialValues(payload)
        setSchema(payload)
        setInitialValues(initial)
        setValues({ ...initial })
      } catch (loadError) {
        if (alive) setError(`读取配置表单失败：${errorMessage(loadError)}`)
      }
    })()
    return () => {
      alive = false
    }
  }, [pluginId])

  const fields = useMemo(() => schema?.fields ?? [], [schema])
  const dirty = schema !== null && JSON.stringify(values) !== JSON.stringify(initialValues)
  const canSave = schema !== null && (fields.length === 0 || dirty)
  const lastStateRef = useRef<PluginConfigFormState>({ dirty: false, busy: false, canSave: false })

  useEffect(() => {
    const next: PluginConfigFormState = { dirty, busy, canSave }
    const previous = lastStateRef.current
    if (
      previous.dirty === next.dirty
      && previous.busy === next.busy
      && previous.canSave === next.canSave
    ) {
      return
    }
    lastStateRef.current = next
    onStateChange?.(next)
  }, [dirty, busy, canSave, onStateChange])

  const visibleFields = useMemo(() => {
    const keyword = query.trim().toLowerCase()
    if (keyword.length === 0) return fields
    return fields.filter((field) =>
      `${field.label || field.key} ${field.key} ${field.description ?? ''}`.toLowerCase().includes(keyword),
    )
  }, [fields, query])

  const reset = () => {
    setValues({ ...initialValues })
    setError(null)
  }

  const copyValue = async (field: ConfigFieldDto) => {
    const text = displayValue(values[field.key])
    const clipboard = navigator.clipboard
    if (!clipboard?.writeText) {
      setError('当前环境不支持剪贴板复制，请手动选择文本复制')
      return
    }

    try {
      await clipboard.writeText(text)
      setCopiedKey(field.key)
      window.setTimeout(() => setCopiedKey((current) => (current === field.key ? null : current)), 1500)
    } catch {
      setError('复制失败，请手动选择文本复制')
    }
  }

  const save = async () => {
    setBusy(true)
    setError(null)
    try {
      // 保留 config 里未出现在 schema 的字段，避免保存表单时丢掉插件自定义项
      const config: Record<string, unknown> = { ...(schema?.config ?? {}) }
      for (const field of fields) {
        const value = values[field.key]
        if (field.kind === 'boolean') config[field.key] = value === true
        else if (field.kind === 'number') {
          const parsed = parseNumber(value)
          if (parsed === null) {
            setError(`「${field.label || field.key}」需要填写有效数字`)
            return
          }
          config[field.key] = parsed
        } else if (field.kind === 'list') {
          config[field.key] = Array.isArray(value)
            ? value
            : String(value ?? '')
                .split(/[\n,，;；]/)
                .map((item) => item.trim())
                .filter(Boolean)
        } else config[field.key] = value ?? ''
      }

      await invoke('settings.plugins.saveConfig', { id: pluginId, config })
      onSaved()
    } catch (saveError) {
      setError(`保存失败：${errorMessage(saveError)}`)
    } finally {
      setBusy(false)
    }
  }

  useImperativeHandle(ref, () => ({ save, reset }))

  if (!schema) return <SettingsError message={error} />

  return (
    <div className="settings-form">
      <SettingsError message={error} />

      {fields.length > 8 ? (
        <div className="flex items-center gap-2">
          <div className="relative min-w-0 flex-1">
            <Search
              size={14}
              className="pointer-events-none absolute top-1/2 left-2.5 -translate-y-1/2 text-text-3"
            />
            <input
              className="input pl-8"
              type="search"
              aria-label="搜索配置项"
              placeholder={`搜索配置项（共 ${fields.length} 项）`}
              value={query}
              onChange={(event) => setQuery(event.target.value)}
            />
            {query ? (
              <button
                type="button"
                className="icon-btn absolute top-1/2 right-1.5 -translate-y-1/2"
                aria-label="清空搜索"
                title="清空搜索"
                onClick={() => setQuery('')}
              >
                <X size={13} />
              </button>
            ) : null}
          </div>
          <span className="shrink-0 text-[12px] text-text-3">
            {query.trim() ? `${visibleFields.length} / ${fields.length} 项` : `${fields.length} 项`}
          </span>
        </div>
      ) : null}

      {fields.length === 0 ? (
        <div className="field-hint">该插件没有声明 configSchema，可直接保存空配置。</div>
      ) : visibleFields.length === 0 ? (
        <div className="field-hint py-3 text-center">没有匹配的配置项，换个关键词试试。</div>
      ) : (
        <div className="grid grid-cols-1 gap-x-4 gap-y-3 sm:grid-cols-2">
          {visibleFields.map((field) => {
            const value = values[field.key]
            const id = `plugin-${pluginId}-${field.key}`
            const wide = isWideField(field)
            return (
              <div className={`field min-w-0 ${wide ? 'sm:col-span-2' : ''}`} key={field.key}>
                <label className="field-label" htmlFor={id}>
                  {field.label || field.key}
                </label>
                {field.kind === 'boolean' ? (
                  <label className="settings-toggle">
                    <input
                      id={id}
                      type="checkbox"
                      checked={value === true}
                      onChange={(event) => setValues({ ...values, [field.key]: event.target.checked })}
                    />
                    <span>{value === true ? '开启' : '关闭'}</span>
                  </label>
                ) : field.kind === 'multiline' || field.kind === 'list' ? (
                  <textarea
                    id={id}
                    className="textarea"
                    rows={field.kind === 'list' ? 3 : 4}
                    value={displayValue(value)}
                    placeholder={field.kind === 'list' ? '每行一个；也可用逗号或分号分隔' : undefined}
                    onChange={(event) => setValues({ ...values, [field.key]: event.target.value })}
                  />
                ) : field.kind === 'select' ? (
                  <select
                    id={id}
                    className="select"
                    value={displayValue(value)}
                    onChange={(event) => setValues({ ...values, [field.key]: event.target.value })}
                  >
                    {(field.options ?? []).map((option) => (
                      <option key={option} value={option}>
                        {field.optionLabels?.[option] ?? option}
                      </option>
                    ))}
                  </select>
                ) : field.kind === 'password' ? (
                  <div className="settings-inline">
                    <input
                      id={id}
                      className="input min-w-0 flex-1"
                      type={revealed[field.key] ? 'text' : 'password'}
                      autoComplete="off"
                      spellCheck={false}
                      value={displayValue(value)}
                      onChange={(event) => setValues({ ...values, [field.key]: event.target.value })}
                    />
                    <button
                      type="button"
                      className="icon-btn"
                      aria-label={revealed[field.key] ? '隐藏内容' : '显示内容'}
                      title={revealed[field.key] ? '隐藏' : '显示'}
                      onClick={() =>
                        setRevealed((current) => ({ ...current, [field.key]: !current[field.key] }))
                      }
                    >
                      {revealed[field.key] ? <EyeOff size={14} /> : <Eye size={14} />}
                    </button>
                    <button
                      type="button"
                      className="icon-btn"
                      aria-label="复制内容"
                      title={copiedKey === field.key ? '已复制' : '复制'}
                      onClick={() => void copyValue(field)}
                    >
                      {copiedKey === field.key ? <Check size={14} /> : <Copy size={14} />}
                    </button>
                  </div>
                ) : (
                  <input
                    id={id}
                    className="input"
                    // 数字走文本框而不是 type="number"：后者会在输入 "0." 时把值规整成 0，
                    // 导致无法继续输入 0.01 这类小数。这里保留原始文本，保存时再解析。
                    type="text"
                    inputMode={field.kind === 'number' ? 'decimal' : undefined}
                    value={displayValue(value)}
                    onChange={(event) => setValues({ ...values, [field.key]: event.target.value })}
                  />
                )}
                {field.description ? <div className="field-hint">{field.description}</div> : null}
              </div>
            )
          })}
        </div>
      )}

    </div>
  )
})
