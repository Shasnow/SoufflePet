// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { Gauge } from 'lucide-react'
import type { GlobalUsageDto, UsageDto } from '@/bridge/contracts'
import { Popover } from './Popover'
import { formatCompactTokens, formatDuration, formatPercent, formatTokens } from './format'

function hitRate(usage: UsageDto): number {
  return usage.inputTokens > 0 ? usage.cachedInputTokens / usage.inputTokens : 0
}

export function UsageCapsule({ usage }: { usage: UsageDto }) {
  const total = usage.inputTokens + usage.outputTokens
  return (
    <Popover
      side="top"
      align="start"
      trigger={
        <button
          type="button"
          className="usage-capsule inline-flex h-5 items-center gap-[5px] rounded-full border border-line bg-surface-0 px-[7px] text-[10.5px] text-text-3 hover:border-line-strong hover:text-text-2"
          aria-label="本轮用量"
        >
          <Gauge size={11} />
          用量 {formatCompactTokens(total)} tok
        </button>
      }
    >
      <div className="usage-title mb-1 border-b border-line px-2 pt-1.5 pb-2 text-[12px] font-semibold text-text-2">本轮用量</div>
      {usage.model ? <UsageRow label="提供方 / 模型" value={usage.model} /> : null}
      <UsageRow label="总 tokens" value={formatTokens(total)} />
      <UsageRow label="缓存命中" value={formatPercent(hitRate(usage))} />
      <UsageRow label="未缓存输入" value={formatTokens(Math.max(0, usage.inputTokens - usage.cachedInputTokens))} />
      <UsageRow label="缓存读取" value={formatTokens(usage.cachedInputTokens)} />
      <UsageRow label="输出" value={formatTokens(usage.outputTokens)} />
    </Popover>
  )
}

export function UsageRow({ label, value }: { label: string; value: string }) {
  return (
    <div className="flex items-baseline justify-between gap-4 px-2 py-1 text-[12px]">
      <span className="text-text-3">{label}</span>
      <span className="text-text-1 tabular-nums">{value}</span>
    </div>
  )
}

export function GlobalUsageButton({ usage }: { usage: GlobalUsageDto }) {
  const total = usage.inputTokens + usage.outputTokens
  const rate = usage.inputTokens > 0 ? usage.cachedInputTokens / usage.inputTokens : 0

  return (
    <Popover
      side="top"
      align="start"
      trigger={
        <button
          type="button"
          className="block max-w-full overflow-hidden text-left text-[11px] text-ellipsis whitespace-nowrap text-text-3 tabular-nums hover:text-text-2"
          title={`${formatTokens(total)} · 缓存命中 ${formatPercent(rate)}`}
        >
          {`${formatCompactTokens(total)} tok · 缓存命中 ${formatPercent(rate)}`}
        </button>
      }
    >
      <div className="usage-title">累计用量与统计</div>
      <UsageRow label="输入" value={formatTokens(usage.inputTokens)} />
      <UsageRow label="缓存读取" value={formatTokens(usage.cachedInputTokens)} />
      <UsageRow label="输出" value={formatTokens(usage.outputTokens)} />
      <UsageRow label="缓存命中" value={formatPercent(rate)} />
      <div className="menu-sep" />
      <UsageRow label="对话次数" value={`${usage.conversationCount} 次`} />
      <UsageRow label="戳一戳" value={`${usage.pokeCount} 次`} />
      <UsageRow label="摸摸头" value={`${usage.headPatCount} 次`} />
      <UsageRow label="陪伴时长" value={formatDuration(usage.runSeconds)} />
    </Popover>
  )
}