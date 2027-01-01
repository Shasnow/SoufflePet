// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { Brain } from 'lucide-react'
import { useEffect, useState } from 'react'
import { invoke } from '@/bridge/client'
import type { ChatSnapshotDto, ReasoningEffortDto } from '@/bridge/contracts'
import { useToastStore } from '@/stores/toastStore'
import { Popover } from '@/ui/Popover'

const LEVELS: { value: ReasoningEffortDto; label: string }[] = [
  { value: 'low', label: '低' },
  { value: 'high', label: '高' },
  { value: 'max', label: '最高' },
]

const DEFAULT_EFFORT: ReasoningEffortDto = 'high'

function levelOf(effort: ReasoningEffortDto | undefined) {
  return LEVELS.find((level) => level.value === effort) ?? LEVELS[1]
}

export function ReasoningPicker({ chat }: { chat: ChatSnapshotDto }) {
  const pushToast = useToastStore((state) => state.push)
  const [open, setOpen] = useState(false)
  // 滑块本地待定值：拖动后立即移动，宿主快照更新或请求失败后回落
  const [pending, setPending] = useState<ReasoningEffortDto | null>(null)
  const current = pending ?? chat.reasoningEffort ?? DEFAULT_EFFORT
  const currentLevel = levelOf(current)
  const index = LEVELS.findIndex((level) => level.value === currentLevel.value)
  const selectedModel = chat.models.find((model) => model.key === chat.selectedModelKey)
  const supported = selectedModel?.supportsReasoning === true

  useEffect(() => {
    setPending(null)
  }, [chat.reasoningEffort])

  const select = async (next: ReasoningEffortDto) => {
    if (next === current) return
    setPending(next)
    try {
      await invoke('chat.reasoning.set', { effort: next })
    } catch (error) {
      setPending(null)
      pushToast({
        level: 'error',
        text: `设置推理强度失败：${error instanceof Error ? error.message : String(error)}`,
      })
    }
  }

  return (
    <Popover
      open={open}
      onOpenChange={setOpen}
      side="top"
      align="end"
      trigger={
        <button
          type="button"
          className="composer-tool"
          aria-label={`推理强度：${currentLevel.label}`}
          title={`推理强度：${currentLevel.label}`}
        >
          <Brain size={14} />
          <span className="reasoning-dot" aria-hidden="true" />
          <span className="tool-text">{currentLevel.label}</span>
        </button>
      }
    >
      <div className="reasoning-panel">
        <div className="reasoning-head">
          <span className="reasoning-title">推理强度</span>
          <span className="reasoning-current">
            <span className="reasoning-dot" aria-hidden="true" />
            {currentLevel.label}
          </span>
        </div>
        <input
          className="reasoning-range"
          type="range"
          min={0}
          max={LEVELS.length - 1}
          step={1}
          value={index >= 0 ? index : 1}
          aria-label="推理强度"
          aria-valuetext={currentLevel.label}
          onChange={(event) => void select(LEVELS[Number(event.target.value)]?.value ?? DEFAULT_EFFORT)}
        />
        <div className="reasoning-scale">
          <span>更快</span>
          <span>更智能</span>
        </div>
        {!supported ? (
          <div className="reasoning-hint">
            {selectedModel
              ? '当前模型未开启推理强度支持，设置不会随请求发送；请在「对话模型」中勾选「支持推理」。'
              : '选择支持推理强度的模型后生效。'}
          </div>
        ) : null}
      </div>
    </Popover>
  )
}
