// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import {
  Check,
  ChevronDown,
  Copy,
  FileText,
  Info,
  ShieldAlert,
  Terminal,
  Wrench,
} from 'lucide-react'
import { memo, useState } from 'react'
import { invoke } from '@/bridge/client'
import type { ChatMessageDto } from '@/bridge/contracts'
import { DiffCard } from '@/features/chat/DiffCard'
import { useSlashPaletteStore } from '@/stores/slashPaletteStore'
import { RenderMarkdown } from '@/ui/Markdown'
import { UsageCapsule } from '@/ui/Usage'
import { firstLine, formatMessageTime, latestLine } from '@/ui/format'

interface MessageItemProps {
  sessionId: string
  message: ChatMessageDto
  streaming: boolean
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

function MessageItemInner({ sessionId, message, streaming }: MessageItemProps) {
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
    <div className="bubble-meta">
      <span className="bubble-time">{formatMessageTime(message.time)}</span>
      {message.usage ? <UsageCapsule usage={message.usage} /> : null}
      <div className="bubble-actions">
        <button type="button" className="icon-btn" aria-label="复制消息" title="复制" onClick={() => void copy()}>
          {copied ? <Check size={12} /> : <Copy size={12} />}
        </button>
        <CommandAction sessionId={sessionId} />
      </div>
    </div>
  ) : null

  switch (message.kind) {
    case 'user':
      return (
        <div className="message-row" data-kind="user">
          <div className="bubble bubble-user">
            <div style={{ whiteSpace: 'pre-wrap' }}>{message.text || '（空消息）'}</div>
          </div>
          {meta}
        </div>
      )

    case 'assistant':
      return (
        <div className="message-row" data-kind="assistant">
          <div className={`bubble bubble-assistant${streaming && message.text ? ' is-streaming' : ''}`}>
            {message.text ? <RenderMarkdown text={message.text} sessionId={sessionId} /> : null}
            {!message.text && streaming ? (
              <span className="streaming-hint">
                <span className="dot-pulse">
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
        <div className="message-row" data-kind="reasoning">
          <div className="bubble bubble-reasoning">
            <button type="button" className="collapse-head" onClick={toggleExpand}>
              <ChevronDown
                size={13}
                style={{ transform: message.expanded ? 'rotate(0deg)' : 'rotate(-90deg)', transition: 'transform 120ms ease' }}
              />
              <span className="collapse-title">{reasoningHeader(message)}</span>
            </button>
            {message.expanded ? <div className="collapse-body">{message.text}</div> : null}
          </div>
          {meta}
        </div>
      )

    case 'tool': {
      const diffs = message.tool?.diffs ?? []
      return (
        <div className="message-row" data-kind="tool">
          <div className="bubble bubble-tool">
            <button type="button" className="collapse-head" onClick={toggleExpand}>
              <ChevronDown
                size={13}
                style={{ transform: message.expanded ? 'rotate(0deg)' : 'rotate(-90deg)', transition: 'transform 120ms ease' }}
              />
              <Wrench size={13} />
              <span className="collapse-title" title={message.tool?.name}>
                {message.tool?.label ??
                  (message.tool?.name ? `调用工具：${message.tool.name}` : '调用工具')}
              </span>
            </button>
            {diffs.length > 0 ? (
              <div className="diff-list">
                {diffs.map((diff, index) => (
                  <DiffCard key={`${diff.path}-${index}`} diff={diff} />
                ))}
              </div>
            ) : null}
            {message.expanded ? (
              <div className="collapse-body">
                {message.tool?.args && diffs.length === 0 ? (
                  <div className="tool-section">
                    <div className="tool-label">参数</div>
                    <pre className="tool-code">{message.tool.args}</pre>
                  </div>
                ) : null}
                <div className="tool-section">
                  <div className="tool-label">结果</div>
                  <pre className="tool-code">{message.tool?.result || message.text || '（无输出）'}</pre>
                </div>
              </div>
            ) : null}
          </div>
          {meta}
        </div>
      )
    }

    case 'notice': {
      const rawText = message.rawText?.trim() ?? ''
      const canExpand = rawText.length > 0 && rawText !== message.text.trim()
      return (
        <div className="message-row" data-kind="notice">
          <div className="bubble bubble-notice">
            <div style={{ display: 'flex', gap: 8, alignItems: 'flex-start' }}>
              <Info size={14} style={{ marginTop: 3, flex: 'none', color: 'var(--text-3)' }} />
              <div style={{ minWidth: 0, flex: 1 }}>
                <div style={{ whiteSpace: 'pre-wrap' }}>{message.text}</div>
                {rawExpanded && canExpand ? <pre className="notice-raw">{rawText}</pre> : null}
                {canExpand ? (
                  <button
                    type="button"
                    className="notice-toggle"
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
            <div className="bubble-actions is-always">
              <CommandAction sessionId={sessionId} />
            </div>
          </div>
          {meta}
        </div>
      )
    }

    // 上下文压缩摘要：正文是模型写的 Markdown，默认展开（可折叠），只用于回看，不是对话正文
    case 'summary':
      return (
        <div className="message-row" data-kind="summary">
          <div className="bubble bubble-summary">
            <button type="button" className="collapse-head" onClick={toggleExpand}>
              <ChevronDown
                size={13}
                style={{
                  transform: message.expanded ? 'rotate(0deg)' : 'rotate(-90deg)',
                  transition: 'transform 120ms ease',
                }}
              />
              <FileText size={13} />
              <span className="collapse-title">上下文摘要</span>
            </button>
            {message.expanded ? (
              <div className="collapse-body">
                <RenderMarkdown text={message.text} sessionId={sessionId} />
              </div>
            ) : null}
          </div>
          {meta}
        </div>
      )

    case 'approval':
      return (
        <div className="message-row" data-kind="approval">
          <div className="bubble bubble-approval">
            <div style={{ display: 'flex', gap: 8, alignItems: 'flex-start' }}>
              <ShieldAlert size={15} style={{ marginTop: 2, flex: 'none', color: 'var(--warning)' }} />
              <div style={{ minWidth: 0 }}>
                <div style={{ whiteSpace: 'pre-wrap' }}>{message.text}</div>
                {message.approval?.detail ? (
                  <pre className="approval-detail">{message.approval.detail}</pre>
                ) : null}
                {message.approval?.pending ? (
                  <div className="approval-actions">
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
                  <div className="approval-outcome">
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
        <div className="message-row" data-kind="attachment">
          <div className="bubble bubble-attachment">
            <button
              type="button"
              className="attachment-card"
              style={{ border: 0, background: 'transparent', padding: 0, textAlign: 'left' }}
              onClick={() => {
                if (message.attachment?.path) {
                  void invoke('chat.file.open', { sessionId, path: message.attachment.path }).catch(() => undefined)
                }
              }}
              title={message.attachment?.path}
            >
              {message.attachment?.isImage && message.attachment.url ? (
                <img className="attachment-thumb" src={message.attachment.url} alt={message.attachment.name} />
              ) : (
                <span className="attachment-icon">
                  <FileText size={18} />
                </span>
              )}
              <span className="attachment-text">
                <span className="attachment-name">{message.attachment?.name ?? '附件'}</span>
                <span className="attachment-path">{message.attachment?.path ?? ''}</span>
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