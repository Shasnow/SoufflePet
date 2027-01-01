// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { ChevronDown, Layers } from 'lucide-react'
import { collapseHeadClass, collapseTitleClass, MessageItem } from './MessageItem'
import { describeProcess, type TimelineProcess } from './processGroups'

interface ProcessGroupProps {
  sessionId: string
  group: TimelineProcess
  expanded: boolean
  generating: boolean
  onToggle: () => void
}

/**
 * 一轮对话的中间过程折叠条：收起时只占一行，展开后按原顺序列出各步骤标题，
 * 单条思考 / 工具仍由 MessageItem 自己的折叠按钮控制细节。
 */
export function ProcessGroup({ sessionId, group, expanded, generating, onToggle }: ProcessGroupProps) {
  return (
    <div className="message-row process-row flex flex-col items-start py-1.5" data-kind="process">
      <div className="bubble bubble-process relative max-w-[min(90%,720px)] overflow-hidden rounded-lg border border-dashed border-line bg-surface-1 p-0 text-text-1">
        <button
          type="button"
          className={`${collapseHeadClass} group/process`}
          aria-expanded={expanded}
          aria-label={expanded ? '收起本轮过程' : '展开本轮过程'}
          onClick={onToggle}
        >
          <span className="relative inline-flex h-[13px] w-[13px] flex-none items-center justify-center">
            <Layers
              size={13}
              className="absolute transition-opacity duration-[120ms] ease-[ease] group-hover/process:opacity-0 group-focus-visible/process:opacity-0"
            />
            <ChevronDown
              size={13}
              className="absolute opacity-0 transition-[opacity,transform] duration-[120ms] ease-[ease] group-hover/process:opacity-100 group-focus-visible/process:opacity-100"
              style={{ transform: expanded ? 'rotate(0deg)' : 'rotate(-90deg)' }}
            />
          </span>
          <span className={collapseTitleClass}>{describeProcess(group)}</span>
        </button>
      </div>
      {expanded ? (
        <div className="process-body mt-1 flex w-full flex-col border-l border-line pl-3">
          {group.messages.map((message) => (
            <MessageItem
              key={message.id}
              sessionId={sessionId}
              message={message}
              generating={generating}
              streaming={false}
            />
          ))}
        </div>
      ) : null}
    </div>
  )
}
