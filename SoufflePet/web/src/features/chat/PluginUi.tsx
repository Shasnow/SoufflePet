// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { Check, ChevronDown, Minus, X } from 'lucide-react'
import { useState } from 'react'
import { invoke } from '@/bridge/client'
import type { PluginUiNode, PluginUiSlotDto, PluginUiStateDto } from '@/bridge/contracts'
import { PluginIcon } from '@/ui/PluginIcon'
import { Popover } from '@/ui/Popover'

type FieldValue = string | boolean

const textTone: Record<string, string> = {
  muted: 'text-text-3',
  warning: 'text-warning',
  danger: 'text-danger',
  default: 'text-text-1',
}

const textWeight: Record<string, string> = {
  semibold: 'font-semibold',
  bold: 'font-bold',
}

interface RenderContext {
  variant: 'card' | 'panel' | 'slot' | 'popover'
  values: Record<string, FieldValue>
  setValue: (field: string, value: FieldValue) => void
  disabled: boolean
  submit: (actionId: string, keepOpen?: boolean) => Promise<boolean>
}

function collectValues(node: PluginUiNode, out: Record<string, FieldValue>): void {
  if ((node.type === 'input' || node.type === 'textarea') && node.field) {
    out[node.field] = node.value ?? ''
  } else if (node.type === 'select' && node.field) {
    out[node.field] = node.value ?? node.options?.[0] ?? ''
  } else if (node.type === 'checkbox' && node.field) {
    out[node.field] = node.checked ?? false
  }
  for (const child of node.children ?? []) collectValues(child, out)
}

function serializeValues(values: Record<string, FieldValue>): Record<string, string> {
  return Object.fromEntries(
    Object.entries(values).map(([key, value]) => [key, typeof value === 'boolean' ? (value ? 'true' : 'false') : value]),
  )
}

function collectInitialValues(node: PluginUiNode): Record<string, FieldValue> {
  const values: Record<string, FieldValue> = {}
  collectValues(node, values)
  return values
}

/** 图片节点：只接受 data:image/ 内联图片，避免加载任意外部资源。 */
function ImageNode({ src, alt }: { src: string; alt?: string | null }) {
  if (!/^data:image\//i.test(src)) return null
  return (
    <img
      src={src}
      alt={alt ?? ''}
      draggable={false}
      className="block max-h-80 max-w-full rounded-sm"
    />
  )
}

function PopoverNode({ node, ctx }: { node: PluginUiNode; ctx: RenderContext }) {
  const [open, setOpen] = useState(false)
  const label = node.text ?? ''
  const trigger =
    ctx.variant === 'slot' ? (
      <button type="button" className="composer-tool composer-tool--compact" aria-label={label} title={label}>
        <PluginIcon name={node.icon} size={14} />
        <span className="tool-text">{label}</span>
        <ChevronDown size={12} />
      </button>
    ) : (
      <button type="button" className="btn btn-sm" aria-label={label}>
        <PluginIcon name={node.icon} size={14} />
        <span>{label}</span>
        <ChevronDown size={12} />
      </button>
    )

  const childCtx: RenderContext = {
    ...ctx,
    variant: 'popover',
    submit: async (actionId, keepOpen) => {
      const ok = await ctx.submit(actionId, keepOpen)
      if (ok && !keepOpen) setOpen(false)
      return ok
    },
  }

  return (
    <Popover
      open={open}
      onOpenChange={setOpen}
      trigger={trigger}
      side={ctx.variant === 'slot' ? 'top' : 'bottom'}
      align="start"
    >
      <div className="menu-list">
        {(node.children ?? []).map((child, index) => (
          <NodeView key={index} node={child} ctx={childCtx} />
        ))}
      </div>
    </Popover>
  )
}

function NodeView({ node, ctx }: { node: PluginUiNode; ctx: RenderContext }) {
  switch (node.type) {
    case 'stack':
      return (
        <div className="flex min-w-0 flex-col" style={{ gap: node.gap ?? 8 }}>
          {(node.children ?? []).map((child, index) => (
            <NodeView key={index} node={child} ctx={ctx} />
          ))}
        </div>
      )
    case 'row':
      return (
        <div className="flex flex-wrap items-center" style={{ gap: node.gap ?? 8 }}>
          {(node.children ?? []).map((child, index) => (
            <NodeView key={index} node={child} ctx={ctx} />
          ))}
        </div>
      )
    case 'popover':
      return <PopoverNode node={node} ctx={ctx} />
    case 'text': {
      const tone = node.tone ?? 'default'
      if (ctx.variant === 'popover' && tone === 'muted' && node.weight === 'semibold') {
        return (
          <div className="px-2 pt-1.5 pb-1 text-[11px] tracking-[0.06em] text-text-3 uppercase">
            {node.text ?? ''}
          </div>
        )
      }
      return (
        <div
          className={`text-[13px] leading-[1.6] whitespace-pre-wrap wrap-anywhere ${textTone[tone] ?? textTone.default} ${textWeight[node.weight ?? ''] ?? ''}`}
        >
          {node.text ?? ''}
        </div>
      )
    }
    case 'code':
      return (
        <pre className="m-0 max-h-60 overflow-auto rounded-xs bg-surface-0 px-2.5 py-2 font-mono text-[12px] leading-[1.55] whitespace-pre-wrap text-text-2 wrap-anywhere">
          {node.text ?? ''}
        </pre>
      )
    case 'image':
      return <ImageNode src={node.text ?? ''} alt={node.description} />
    case 'divider':
      return <div className="h-px bg-line" />
    case 'input':
      return (
        <input
          className="input"
          aria-label={node.field}
          placeholder={node.placeholder}
          disabled={ctx.disabled}
          value={String(ctx.values[node.field ?? ''] ?? '')}
          onChange={(event) => node.field && ctx.setValue(node.field, event.target.value)}
        />
      )
    case 'textarea':
      return (
        <textarea
          className="textarea"
          aria-label={node.field}
          placeholder={node.placeholder}
          rows={3}
          disabled={ctx.disabled}
          value={String(ctx.values[node.field ?? ''] ?? '')}
          onChange={(event) => node.field && ctx.setValue(node.field, event.target.value)}
        />
      )
    case 'select':
      return (
        <select
          className="select"
          aria-label={node.field}
          disabled={ctx.disabled}
          value={String(ctx.values[node.field ?? ''] ?? '')}
          onChange={(event) => node.field && ctx.setValue(node.field, event.target.value)}
        >
          {(node.options ?? []).map((option) => (
            <option key={option} value={option}>
              {option}
            </option>
          ))}
        </select>
      )
    case 'checkbox':
      return (
        <label className="flex items-center gap-2 text-[13px] text-text-2">
          <input
            type="checkbox"
            disabled={ctx.disabled}
            checked={ctx.values[node.field ?? ''] === true}
            onChange={(event) => node.field && ctx.setValue(node.field, event.target.checked)}
          />
          <span>{node.text ?? node.field ?? ''}</span>
        </label>
      )
    case 'button': {
      const isMenu = node.description !== undefined || node.selected !== undefined
      const disabled = ctx.disabled || node.disabled === true
      if (isMenu) {
        return (
          <button
            type="button"
            className="menu-item"
            style={{ alignItems: 'flex-start' }}
            data-active={node.selected ? 'true' : 'false'}
            disabled={disabled}
            onClick={() => node.actionId && void ctx.submit(node.actionId, node.keepOpen === true)}
          >
            <PluginIcon name={node.icon} />
            <span className="flex min-w-0 flex-1 flex-col gap-0.5 text-left">
              <span className="text-[13px] text-text-1">{node.text ?? ''}</span>
              {node.description ? <span className="text-[11.5px] text-text-3">{node.description}</span> : null}
            </span>
            {node.selected ? <Check size={14} className="menu-check" /> : null}
          </button>
        )
      }
      const toneClass =
        node.tone === 'primary'
          ? 'btn btn-primary btn-sm'
          : node.tone === 'danger'
            ? 'btn btn-danger btn-sm'
            : 'btn btn-sm'
      return (
        <button
          type="button"
          className={toneClass}
          disabled={disabled}
          onClick={() => node.actionId && void ctx.submit(node.actionId, node.keepOpen === true)}
        >
          <PluginIcon name={node.icon} size={14} />
          {node.text ?? ''}
        </button>
      )
    }
    default:
      return null
  }
}

/**
 * 通用插件 UI：按白名单组件树渲染，并把按钮点击与表单值回传给插件。
 * card 为消息流卡片；panel 为声明了 composer.panel 插槽的内联面板（输入卡上方，沿用原提问面板样式，可最小化为单行标题）。
 */
export function PluginUi({
  sessionId,
  state,
  variant = 'card',
}: {
  sessionId: string
  state: PluginUiStateDto
  variant?: 'card' | 'panel'
}) {
  const [values, setValues] = useState<Record<string, FieldValue>>(() => {
    const initial: Record<string, FieldValue> = {}
    collectValues(state.view.content, initial)
    return initial
  })
  const [submitting, setSubmitting] = useState(false)
  const [minimized, setMinimized] = useState(false)
  const isPanel = variant === 'panel'

  const submit = async (actionId: string): Promise<boolean> => {
    if (submitting) return false
    setSubmitting(true)
    try {
      await invoke('chat.pluginUi.submit', {
        sessionId,
        uiId: state.uiId,
        actionId,
        values: serializeValues(values),
      })
      return true
    } catch (error) {
      console.warn('plugin UI submit failed', error)
      return false
    } finally {
      setSubmitting(false)
    }
  }

  const dismiss = async () => {
    if (submitting) return
    setSubmitting(true)
    try {
      await invoke('chat.pluginUi.cancel', { sessionId, uiId: state.uiId })
    } catch (error) {
      console.warn('plugin UI cancel failed', error)
    } finally {
      setSubmitting(false)
    }
  }

  const ctx: RenderContext = {
    variant,
    values,
    setValue: (field, value) => setValues((current) => ({ ...current, [field]: value })),
    disabled: submitting,
    submit,
  }

  const className = isPanel
    ? `ask-card mb-2.5 flex animate-[slide-up_140ms_ease] flex-col rounded-lg border border-accent-line bg-surface-2 px-3.5 shadow-1 ${minimized ? 'py-2' : 'gap-2 py-3'}`
    : 'bubble bubble-plugin-ui relative w-full max-w-[min(86%,680px)] rounded-lg border border-line-strong bg-surface-2 p-3 text-text-1 shadow-1 wrap-anywhere'

  return (
    <div className={className}>
      {state.view.title || state.view.dismissible !== false || isPanel ? (
        <div className={minimized ? 'flex items-center gap-2' : 'mb-2 flex items-start gap-2'}>
          <div className="min-w-0 flex-1">
            {state.view.title ? (
              <div className="text-[14px] font-semibold text-text-1">{state.view.title}</div>
            ) : null}
            {!minimized && state.view.description ? (
              <div className="mt-0.5 text-[12px] text-text-3">{state.view.description}</div>
            ) : null}
          </div>
          {isPanel ? (
            <button
              type="button"
              className="icon-btn flex-none"
              aria-label={minimized ? '展开面板' : '最小化面板'}
              aria-expanded={!minimized}
              title={minimized ? '展开' : '最小化'}
              onClick={() => setMinimized((value) => !value)}
            >
              {minimized ? <ChevronDown size={13} /> : <Minus size={13} />}
            </button>
          ) : null}
          {state.view.dismissible !== false ? (
            <button
              type="button"
              className="icon-btn flex-none"
              aria-label="关闭插件界面"
              disabled={submitting}
              onClick={() => void dismiss()}
            >
              <X size={13} />
            </button>
          ) : null}
        </div>
      ) : null}
      {minimized ? null : <NodeView node={state.view.content} ctx={ctx} />}
    </div>
  )
}

/** 注册在宿主界面插槽（如输入框左下角操作区、左侧导航栏页面）的常驻插件 UI。 */
export function PluginUiSlot({
  entry,
  variant = 'slot',
}: {
  entry: PluginUiSlotDto
  variant?: 'slot' | 'page'
}) {
  const [values, setValues] = useState<Record<string, FieldValue>>(() => collectInitialValues(entry.view.content))
  const [syncedContent, setSyncedContent] = useState(entry.view.content)
  if (syncedContent !== entry.view.content) {
    setSyncedContent(entry.view.content)
    setValues(collectInitialValues(entry.view.content))
  }
  const [submitting, setSubmitting] = useState(false)

  const submit = async (actionId: string): Promise<boolean> => {
    if (submitting) return false
    setSubmitting(true)
    try {
      await invoke('plugin.ui.action', {
        entryId: entry.entryId,
        actionId,
        values: serializeValues(values),
      })
      return true
    } catch (error) {
      console.warn('plugin UI slot action failed', error)
      return false
    } finally {
      setSubmitting(false)
    }
  }

  const ctx: RenderContext = {
    variant: variant === 'page' ? 'card' : 'slot',
    values,
    setValue: (field, value) => setValues((current) => ({ ...current, [field]: value })),
    disabled: submitting,
    submit,
  }

  return <NodeView node={entry.view.content} ctx={ctx} />
}
