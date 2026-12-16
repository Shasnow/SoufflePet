// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import {
  Check,
  ChevronDown,
  Copy,
  ExternalLink,
  FileText,
  Info,
  RotateCcw,
  ShieldAlert,
  Terminal,
  Wrench,
} from 'lucide-react'
import { memo, useState } from 'react'
import { invoke } from '@/bridge/client'
import type { ChatMessageDto } from '@/bridge/contracts'
import { DiffCard } from '@/features/chat/DiffCard'
import { useSlashPaletteStore } from '@/stores/slashPaletteStore'
import { useToastStore } from '@/stores/toastStore'
import { RenderMarkdown } from '@/ui/Markdown'
import { UsageCapsule } from '@/ui/Usage'
import { firstLine, formatMessageTime, latestLine } from '@/ui/format'

interface MessageItemProps {
  sessionId: string
  message: ChatMessageDto
  streaming: boolean
  generating?: boolean
  /** 用户消息的回滚入口；正在生成时不显示（回滚以消息时间为边界）。 */
  onRollback?: (message: ChatMessageDto) => void
}

/*
 * 折叠面板的排版在这个文件里复用两三次，提成常量避免同一串工具类抄一遍：
 * 头部（思考 / 工具 / 摘要共用）、标题（单行省略）、正文（保留换行的纯文本）。
 * 摘要气泡的正文是 Markdown、不折行，排版另写，不能套 collapseBodyClass。
 */
export const collapseHeadClass =
  'collapse-head flex w-full items-center gap-2 px-[11px] py-2 text-left text-[12.5px] text-text-2 hover:bg-surface-2 hover:text-text-1'
export const collapseTitleClass = 'collapse-title min-w-0 flex-1 overflow-hidden text-ellipsis whitespace-nowrap'
const collapseBodyClass =
  'collapse-body px-3 pt-0.5 pb-3 text-[12.5px] leading-[1.65] whitespace-pre-wrap text-text-2 [overflow-wrap:anywhere]'
const toolLabelClass = 'tool-label mb-0.5 text-[11px] tracking-[0.05em] text-text-3 uppercase'
const toolCodeClass =
  'tool-code m-0 max-h-[240px] overflow-auto rounded-xs bg-surface-0 px-2.5 py-2 font-mono text-[12px] leading-[1.55] whitespace-pre-wrap text-text-2 [overflow-wrap:anywhere]'

/** 打开本机文件失败时的轻量反馈：文件被删除、移动或路径未获授权都给出可见提示。 */
function reportOpenFailure(error: unknown): void {
  useToastStore.getState().push({
    level: 'error',
    text: `无法打开文件：${error instanceof Error && error.message ? error.message : String(error)}`,
  })
}

/**
 * 从消息上下文直接唤起命令面板：不占用输入框，也不改动当前草稿，
 * 平台消息、工具结果这些气泡同样能用（例如看完平台消息后立刻 /model 换模型）。
 */
function CommandAction({ sessionId }: { sessionId: string }) {
  const requestPalette = useSlashPaletteStore((state) => state.requestPalette)
  return (
    <button
      type="button"
      className="icon-btn"
      aria-label="命令"
      title="命令"
      onClick={() => requestPalette(sessionId)}
    >
      <Terminal size={12} />
    </button>
  )
}

function reasoningHeader(message: ChatMessageDto): string {
  const line = message.reasoningDone ? firstLine(message.text) : latestLine(message.text)
  if (line) return `思考 · ${line}`
  return message.reasoningDone ? '思考' : '思考中…'
}

function MessageItemInner({ sessionId, message, streaming, generating = false, onRollback }: MessageItemProps) {
  const [copied, setCopied] = useState(false)
  const [deciding, setDeciding] = useState(false)
  const [rawExpanded, setRawExpanded] = useState(false)

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(message.text)
      setCopied(true)
      window.setTimeout(() => setCopied(false), 1200)
    } catch {
      // 剪贴板不可用
    }
  }

  const toggleExpand = () => {
    void invoke('chat.msg.expand', { sessionId, messageId: message.id, expanded: !message.expanded }).catch(
      () => undefined,
    )
  }

  const decide = async (approve: boolean) => {
    if (deciding) return
    setDeciding(true)
    try {
      await invoke('chat.approval.decide', { sessionId, messageId: message.id, approve })
    } catch (error) {
      console.warn('approval failed', error)
    } finally {
      setDeciding(false)
    }
  }

  // 时间、用量与复制按钮只属于对话正文（用户消息 / 助手正文），
  // 思考、工具、通知、审批、附件等辅助气泡不显示
  const showMeta =
    message.kind === 'user' || (message.kind === 'assistant' && message.text.length > 0)

  const meta = showMeta ? (
    <div className="bubble-meta mt-1.5 flex min-h-4.5 items-center gap-2 px-0.5 text-[11px] text-text-3">
      <span className="bubble-time tabular-nums opacity-75">{formatMessageTime(message.time)}</span>
      {message.usage ? <UsageCapsule usage={message.usage} /> : null}
      {/* 操作区跟着消息行显形：鼠标悬停或键盘焦点进入本行时才浮出来 */}
      <div className="bubble-actions flex gap-0.5 opacity-0 transition-opacity duration-120 ease-[ease] group-hover/row:opacity-100 group-focus-within/row:opacity-100">
        <button type="button" className="icon-btn" aria-label="复制消息" title="复制" onClick={() => void copy()}>
          {copied ? <Check size={12} /> : <Copy size={12} />}
        </button>
        {message.kind === 'user' && !generating && onRollback ? (
          <button
            type="button"
            className="icon-btn"
            aria-label="回滚到此处"
            title="回滚到此处（删除这条消息及其后的对话并还原文件）"
            onClick={() => onRollback(message)}
          >
            <RotateCcw size={12} />
          </button>
        ) : null}
        <CommandAction sessionId={sessionId} />
      </div>
    </div>
  ) : null

  switch (message.kind) {
    case 'user':
      return (
        <div className="message-row group/row flex flex-col items-end py-1.5" data-kind="user">
          <div className="bubble bubble-user relative max-w-[min(76%,640px)] rounded-lg rounded-br-[6px] border border-accent-line bg-accent-soft px-3.25 py-2.5 text-text-1 wrap-anywhere">
            <div style={{ whiteSpace: 'pre-wrap' }}>{message.text || '（空消息）'}</div>
          </div>
          {meta}
        </div>
      )

    case 'assistant':
      return (
        <div className="message-row group/row flex flex-col items-start py-1.5" data-kind="assistant">
          <div
            className={`bubble bubble-assistant relative max-w-[min(76%,640px)] rounded-lg rounded-bl-[6px] border border-line bg-surface-2 px-3.25 py-2.5 text-text-1 wrap-anywhere ${
              streaming && message.text ? 'is-streaming' : ''
            }`}
          >
            {message.text ? <RenderMarkdown text={message.text} sessionId={sessionId} /> : null}
            {!message.text && streaming ? (
              <span className="streaming-hint inline-flex items-center gap-1.5 text-[12px] text-text-3">
                <span className="dot-pulse inline-flex gap-0.5">
                  <span />
                  <span />
                  <span />
                </span>
                正在思考…
              </span>
            ) : null}
          </div>
          {meta}
        </div>
      )

    case 'reasoning':
      return (
        <div className="message-row group/row flex flex-col items-start py-1.5" data-kind="reasoning">
          <div className="bubble bubble-reasoning relative max-w-[min(90%,720px)] overflow-hidden rounded-lg border border-dashed border-line bg-surface-1 p-0 text-text-1 wrap-anywhere">
            <button type="button" className={collapseHeadClass} onClick={toggleExpand}>
              <ChevronDown
                size={13}
                style={{ transform: message.expanded ? 'rotate(0deg)' : 'rotate(-90deg)', transition: 'transform 120ms ease' }}
              />
              <span className={collapseTitleClass}>{reasoningHeader(message)}</span>
            </button>
            {message.expanded ? <div className={collapseBodyClass}>{message.text}</div> : null}
          </div>
          {meta}
        </div>
      )

    case 'tool': {
      const diffs = message.tool?.diffs ?? []
      // 读取文件的结果就是原文件内容：气泡直接作为文件链接（点击交给系统默认程序打开），
      // 不再把全文取回界面，既省掉重复读取，也不让文件内容常驻内存
      if (message.tool?.ref) {
        const path = message.tool.ref.path
        return (
          <div className="message-row group/row flex flex-col items-start py-1.5" data-kind="tool">
            <div className="bubble bubble-tool relative max-w-[min(90%,720px)] overflow-hidden rounded-lg border border-line bg-surface-1 p-0 text-text-1 wrap-anywhere">
              <button
                type="button"
                className={collapseHeadClass}
                title={`${path}\n点击用系统默认程序打开`}
                onClick={() => {
                  void invoke('chat.file.open', { sessionId, path }).catch(reportOpenFailure)
                }}
              >
                <FileText size={13} />
                <span className={`${collapseTitleClass} hover:underline`}>
                  {message.tool.label ?? path}
                </span>
                <ExternalLink size={12} className="flex-none text-text-3" />
              </button>
            </div>
            {meta}
          </div>
        )
      }

      return (
        <div className="message-row group/row flex flex-col items-start py-1.5" data-kind="tool">
          <div className="bubble bubble-tool relative max-w-[min(90%,720px)] overflow-hidden rounded-lg border border-line bg-surface-1 p-0 text-text-1 wrap-anywhere">
            <button type="button" className={collapseHeadClass} onClick={toggleExpand}>
              <ChevronDown
                size={13}
                style={{ transform: message.expanded ? 'rotate(0deg)' : 'rotate(-90deg)', transition: 'transform 120ms ease' }}
              />
              <Wrench size={13} />
              <span className={collapseTitleClass} title={message.tool?.name}>
                {message.tool?.label ??
                  (message.tool?.name ? `调用工具：${message.tool.name}` : '调用工具')}
              </span>
            </button>
            {diffs.length > 0 ? (
              <div className="diff-list mt-1.5 flex flex-col gap-1.5">
                {diffs.map((diff, index) => (
                  <DiffCard key={`${diff.path}-${index}`} diff={diff} />
                ))}
              </div>
            ) : null}
            {message.expanded ? (
              <div className={collapseBodyClass}>
                {message.tool?.args && diffs.length === 0 ? (
                  <div className="tool-section">
                    <div className={toolLabelClass}>参数</div>
                    <pre className={toolCodeClass}>{message.tool.args}</pre>
                  </div>
                ) : null}
                <div className="tool-section">
                  <div className={toolLabelClass}>结果</div>
                  <pre className={toolCodeClass}>{message.tool?.result || message.text || '（无输出）'}</pre>
                </div>
              </div>
            ) : null}
          </div>
          {meta}
        </div>
      )
    }

    // progress 是轮内过程提示（自动压缩等），外观与 notice 一致，但属于本轮过程
    case 'notice':
    case 'progress': {
      const rawText = message.rawText?.trim() ?? ''
      const canExpand = rawText.length > 0 && rawText !== message.text.trim()
      return (
        <div className="message-row group/row flex flex-col items-start py-1.5" data-kind={message.kind}>
          <div className="bubble bubble-notice relative max-w-[min(90%,680px)] rounded-lg border border-dashed border-line bg-surface-1 px-3.25 py-2.5 text-[13px] text-text-2 wrap-anywhere">
            <div className="flex items-start gap-2">
              <Info size={14} className="mt-0.75 flex-none text-text-3" />
              <div className="min-w-0 flex-1">
                <div className="whitespace-pre-wrap">{message.text}</div>
                {rawExpanded && canExpand ? (
                  <pre className="notice-raw mt-2 max-h-65 overflow-auto rounded-xs bg-surface-2 px-2.5 py-2 font-mono text-[11.5px] leading-normal whitespace-pre-wrap text-text-2 [word-break:break-word]">
                    {rawText}
                  </pre>
                ) : null}
                {canExpand ? (
                  <button
                    type="button"
                    className="notice-toggle mt-1 inline-flex items-center gap-0.75 p-0 text-[11px] text-text-3 hover:text-text-1"
                    onClick={() => setRawExpanded((value) => !value)}
                  >
                    <ChevronDown
                      size={11}
                      style={{
                        transform: rawExpanded ? 'rotate(180deg)' : 'none',
                        transition: 'transform 120ms ease',
                      }}
                    />
                    {rawExpanded ? '收起原文' : '查看原文'}
                  </button>
                ) : null}
              </div>
            </div>
            {/* 平台消息 / 系统提醒没有正文元信息行，这里单独给出命令入口 */}
            {message.kind === 'notice' ? (
              <div className="bubble-actions is-always mt-1 flex gap-0.5">
                <CommandAction sessionId={sessionId} />
              </div>
            ) : null}
          </div>
          {meta}
        </div>
      )
    }

    // 上下文压缩摘要：正文是模型写的 Markdown，默认展开（可折叠），只用于回看，不是对话正文
    case 'summary':
      return (
        <div className="message-row group/row flex flex-col items-start py-1.5" data-kind="summary">
          <div className="bubble bubble-summary relative max-w-[min(90%,680px)] overflow-hidden rounded-lg border border-dashed border-line bg-surface-1 p-0 text-text-1 wrap-anywhere">
            <button type="button" className={collapseHeadClass} onClick={toggleExpand}>
              <ChevronDown
                size={13}
                style={{
                  transform: message.expanded ? 'rotate(0deg)' : 'rotate(-90deg)',
                  transition: 'transform 120ms ease',
                }}
              />
              <FileText size={13} />
              <span className={collapseTitleClass}>上下文摘要</span>
            </button>
            {message.expanded ? (
              <div className="collapse-body px-3 pb-3 whitespace-normal text-[13px] text-text-1">
                <RenderMarkdown text={message.text} sessionId={sessionId} />
              </div>
            ) : null}
          </div>
          {meta}
        </div>
      )

    case 'approval':
      return (
        <div className="message-row group/row flex flex-col items-start py-1.5" data-kind="approval">
          <div className="bubble bubble-approval relative max-w-[min(76%,640px)] rounded-lg border border-warning bg-warning-soft px-3.25 py-2.5 text-text-1 wrap-anywhere">
            <div className="flex items-start gap-2">
              <ShieldAlert size={15} className="mt-0.5 flex-none text-warning" />
              <div className="min-w-0">
                <div className="whitespace-pre-wrap">{message.text}</div>
                {message.approval?.detail ? (
                  <pre className="approval-detail mt-1.5 max-h-50 overflow-auto rounded-xs bg-surface-0 px-2.5 py-2 font-mono text-[12px] whitespace-pre-wrap text-text-2 wrap-anywhere">
                    {message.approval.detail}
                  </pre>
                ) : null}
                {message.approval?.pending ? (
                  <div className="approval-actions mt-2.5 flex gap-2">
                    <button
                      type="button"
                      className="btn btn-primary btn-sm"
                      disabled={deciding}
                      onClick={() => void decide(true)}
                    >
                      允许执行
                    </button>
                    <button
                      type="button"
                      className="btn btn-sm btn-danger"
                      disabled={deciding}
                      onClick={() => void decide(false)}
                    >
                      拒绝
                    </button>
                  </div>
                ) : message.approval?.outcome ? (
                  <div className="approval-outcome mt-2 text-[12.5px] text-text-2">
                    {message.approval.outcome === 'approved'
                      ? '已允许执行'
                      : message.approval.outcome === 'rejected'
                        ? '已拒绝执行'
                        : '已取消'}
                  </div>
                ) : null}
              </div>
            </div>
          </div>
          {meta}
        </div>
      )

    case 'attachment':
      return (
        <div className="message-row group/row flex flex-col items-start py-1.5" data-kind="attachment">
          <div className="bubble bubble-attachment relative max-w-[min(76%,520px)] rounded-lg border border-line bg-surface-2 p-2 text-text-1 wrap-anywhere">
            <button
              type="button"
              className="attachment-card flex max-w-full min-w-0 items-center gap-2.5 border-0 bg-transparent p-0 text-left"
              onClick={() => {
                if (message.attachment?.path) {
                  void invoke('chat.file.open', { sessionId, path: message.attachment.path }).catch(reportOpenFailure)
                }
              }}
              title={message.attachment?.path}
            >
              {message.attachment?.isImage && message.attachment.url ? (
                <img
                  className="attachment-thumb h-14 w-14 flex-none rounded-sm border border-line bg-surface-0 object-cover"
                  src={message.attachment.url}
                  alt={message.attachment.name}
                />
              ) : (
                <span className="attachment-icon grid h-10 w-10 flex-none place-items-center rounded-sm bg-surface-0 text-text-2">
                  <FileText size={18} />
                </span>
              )}
              <span className="attachment-text block min-w-0 flex-auto">
                <span className="attachment-name block min-w-0 overflow-hidden text-[13px] text-ellipsis whitespace-nowrap text-text-1">
                  {message.attachment?.name ?? '附件'}
                </span>
                <span className="attachment-path block min-w-0 overflow-hidden text-[11px] text-ellipsis whitespace-nowrap text-text-3">
                  {message.attachment?.path ?? ''}
                </span>
              </span>
            </button>
          </div>
          {meta}
        </div>
      )

    default:
      return null
  }
}

export const MessageItem = memo(MessageItemInner)