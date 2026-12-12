// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import type { ReactNode } from 'react'
import { Dialog } from '@/ui/Dialog'

/** 设置页通用卡片：标题 + 说明 + 右侧操作。 */
export function SettingsCard({
  title,
  desc,
  actions,
  children,
}: {
  title: string
  desc?: string
  actions?: ReactNode
  children: ReactNode
}) {
  return (
    <section className="rounded-md border border-line bg-surface-2 p-4 [&+&]:mt-3">
      <div className="mb-3 flex items-start justify-between gap-3">
        <div className="min-w-0">
          <div className="mb-1 text-[13.5px] font-[650] text-text-1">{title}</div>
          {desc ? <div className="text-[12.5px] leading-[1.6] text-text-3">{desc}</div> : null}
        </div>
        {actions ? <div className="flex flex-wrap items-center justify-end gap-1.5">{actions}</div> : null}
      </div>
      {children}
    </section>
  )
}

export function SettingsError({ message }: { message: string | null | undefined }) {
  if (!message) return null
  return (
    <div className="settings-error rounded-sm border border-danger bg-danger-soft px-[11px] py-[9px] text-[12.5px] text-text-1" role="alert">
      {message}
    </div>
  )
}

export function SettingsEmpty({ children }: { children: ReactNode }) {
  return <div className="settings-empty px-3 py-[18px] text-center text-[12.5px] leading-[1.6] text-text-3">{children}</div>
}

export function Toggle({
  checked,
  onChange,
  label,
  disabled = false,
}: {
  checked: boolean
  onChange: (value: boolean) => void
  label: string
  disabled?: boolean
}) {
  return (
    <label className="settings-toggle">
      <input
        type="checkbox"
        checked={checked}
        disabled={disabled}
        onChange={(event) => onChange(event.target.checked)}
      />
      <span>{label}</span>
    </label>
  )
}

export function errorMessage(error: unknown): string {
  return error instanceof Error ? error.message : String(error)
}

/** 删除确认弹窗：取消 / 删除两个按钮，删除期间禁用避免重复提交。 */
export function ConfirmDeleteDialog({
  open,
  onOpenChange,
  title,
  description,
  busy,
  onConfirm,
}: {
  open: boolean
  onOpenChange: (open: boolean) => void
  title: string
  description: string
  busy: boolean
  onConfirm: () => void
}) {
  return (
    <Dialog open={open} onOpenChange={onOpenChange} title={title} description={description}>
      <div className="dialog-actions">
        <button type="button" className="btn btn-ghost" onClick={() => onOpenChange(false)}>
          取消
        </button>
        <button type="button" className="btn btn-danger" disabled={busy} onClick={onConfirm}>
          删除
        </button>
      </div>
    </Dialog>
  )
}

/** 多行文本 → 去空行后的数组（MCP 参数等）。 */
export function splitLines(text: string): string[] {
  return text
    .split(/\r?\n/)
    .map((line) => line.trim())
    .filter(Boolean)
}

/** KEY=VALUE 行 ↔ 对象；解析失败返回 null。 */
export function parseKeyValueLines(text: string): Record<string, string> | null {
  const result: Record<string, string> = {}
  for (const line of splitLines(text)) {
    const index = line.indexOf('=')
    if (index <= 0) return null
    result[line.slice(0, index).trim()] = line.slice(index + 1).trim()
  }

  return result
}

export function formatKeyValueLines(map: Record<string, string> | undefined): string {
  if (!map) return ''
  return Object.entries(map)
    .map(([key, value]) => `${key}=${value}`)
    .join('\n')
}

