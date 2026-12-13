// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { useState } from 'react'
import { Eye, EyeOff } from 'lucide-react'
import type { ConfigFieldDto } from '@/bridge/contracts'

/** 数组值按换行展示；其余转字符串，null/undefined 视为空。 */
function displayValue(value: unknown): string {
  if (value === null || value === undefined) return ''
  if (Array.isArray(value)) return value.join('\n')
  return String(value)
}

/**
 * 通用字段渲染器：按 ConfigFieldDto.kind 选择控件，供「通用设置」等 schema 驱动的表单复用。
 * 纯展示，不负责加载/保存；密码类字段带显示/隐藏切换。
 */
export function ConfigFields({
  fields,
  values,
  onChange,
  idPrefix,
}: {
  fields: ConfigFieldDto[]
  values: Record<string, unknown>
  onChange: (key: string, value: unknown) => void
  idPrefix: string
}) {
  const [revealed, setRevealed] = useState<Record<string, boolean>>({})

  if (fields.length === 0) {
    return <div className="field-hint">没有可配置的项目。</div>
  }

  return (
    <div className="settings-form">
      {fields.map((field) => {
        const value = values[field.key]
        const id = `${idPrefix}-${field.key}`
        return (
          <div className="field" key={field.key}>
            <label className="field-label" htmlFor={id}>
              {field.label || field.key}
            </label>
            {field.kind === 'boolean' ? (
              <label className="settings-toggle">
                <input
                  id={id}
                  type="checkbox"
                  checked={value === true}
                  onChange={(event) => onChange(field.key, event.target.checked)}
                />
                <span>{value === true ? '开启' : '关闭'}</span>
              </label>
            ) : field.kind === 'multiline' || field.kind === 'list' ? (
              <textarea
                id={id}
                className="textarea"
                rows={field.kind === 'list' ? 3 : 4}
                value={displayValue(value)}
                placeholder={field.kind === 'list' ? '每行一个；也可用逗号分隔' : undefined}
                onChange={(event) => onChange(field.key, event.target.value)}
              />
            ) : field.kind === 'select' ? (
              <select
                id={id}
                className="select"
                value={displayValue(value)}
                onChange={(event) => onChange(field.key, event.target.value)}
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
                  onChange={(event) => onChange(field.key, event.target.value)}
                />
                <button
                  type="button"
                  className="icon-btn"
                  aria-label={revealed[field.key] ? '隐藏内容' : '显示内容'}
                  title={revealed[field.key] ? '隐藏' : '显示'}
                  onClick={() => setRevealed((prev) => ({ ...prev, [field.key]: !prev[field.key] }))}
                >
                  {revealed[field.key] ? <EyeOff size={14} /> : <Eye size={14} />}
                </button>
              </div>
            ) : (
              <input
                id={id}
                className="input"
                // 数字走文本框而不是 type="number"：后者会把 "0." 规整成 0，无法继续输入小数。
                type="text"
                inputMode={field.kind === 'number' ? 'decimal' : undefined}
                value={displayValue(value)}
                onChange={(event) => onChange(field.key, event.target.value)}
              />
            )}
            {field.description ? <div className="field-hint">{field.description}</div> : null}
          </div>
        )
      })}
    </div>
  )
}
