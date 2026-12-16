// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { Check, Sparkles, Terminal } from 'lucide-react'
import { Fragment, useEffect, useRef } from 'react'
import { handleSlashKey, type SlashSuggestion, type SlashView } from './slashCommands'

/** 候选 id 的统一约定：输入框的 aria-activedescendant 与选项自身共用同一个生成规则。 */
export function slashOptionId(listboxId: string, index: number): string {
  return `${listboxId}-option-${index}`
}

interface SlashCommandMenuProps {
  /** 列表容器 id：输入框用 aria-controls 指向它，选项 id 以它为前缀。 */
  listboxId: string
  view: SlashView
  activeIndex: number
  /** 由按钮 / 消息操作菜单唤起时为 true：面板自己接管键盘焦点，关闭时归还给唤起者。 */
  detached?: boolean
  onHover: (index: number) => void
  onPick: (suggestion: SlashSuggestion) => void
  onMove: (index: number) => void
  onClose: () => void
}

/**
 * 命令面板：浮在输入卡上方，顶部是当前命令的用法预览，下面是命令或参数候选。
 *
 * 可访问性：列表是 `role="listbox"`，候选是 `role="option"`（不可聚焦，用 aria-activedescendant 标记当前项）。
 * 输入框触发时焦点留在 textarea（combobox），面板只读 aria-activedescendant；
 * 从按钮 / 消息操作菜单唤起时（detached）面板自己接管焦点，关闭后归还给唤起它的元素。
 */
export function SlashCommandMenu({
  listboxId,
  view,
  activeIndex,
  detached = false,
  onHover,
  onPick,
  onMove,
  onClose,
}: SlashCommandMenuProps) {
  const listRef = useRef<HTMLDivElement>(null)
  const containerRef = useRef<HTMLDivElement>(null)
  // 唤起面板前的焦点，关闭时（Escape / 选中）还回去；点到别处时不抢焦点
  const returnFocusRef = useRef<HTMLElement | null>(null)
  const descriptionId = `${listboxId}-description`
  const empty = view.suggestions.length === 0
  const activeDescendant = detached && !empty
    ? slashOptionId(listboxId, Math.min(activeIndex, view.suggestions.length - 1))
    : undefined

  // 方向键把当前项移出可视范围时，让列表跟着滚动，保证高亮项始终可见
  useEffect(() => {
    const active = listRef.current?.querySelector<HTMLElement>(`[data-index="${activeIndex}"]`)
    active?.scrollIntoView?.({ block: 'nearest' })
  }, [activeIndex, view])

  // detached：记录来源焦点并把焦点交给列表；关闭时归还给唤起者（Esc / 选中 / 组件卸载）
  useEffect(() => {
    if (!detached) return

    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : null
    const listbox = listRef.current
    returnFocusRef.current = previous
    listbox?.focus()

    return () => {
      const active = document.activeElement
      // 焦点还在列表里（Esc / 选中 / 卸载），或压根没落到别处（body）时归还；
      // 用户点到面板之外并让别的元素拿到焦点时不要抢回来。
      const stillInPanel = listbox !== null && active instanceof Node && listbox.contains(active)
      const nowhere = !(active instanceof HTMLElement) || active === document.body
      if (stillInPanel || nowhere) previous?.focus?.()
      returnFocusRef.current = null
    }
  }, [detached])

  return (
    <div
      className="slash-popover absolute right-0 bottom-[calc(100%+8px)] left-0 z-[31] flex max-h-[420px] animate-[pop-in_120ms_ease] flex-col overflow-hidden rounded-lg border border-line-strong bg-surface-2 shadow-2 focus:outline-none"
      ref={containerRef}
      data-detached={detached ? 'true' : 'false'}
      // 面板内任意位置（含空白、内边距）按下都不抢焦点：否则输入框失焦会立刻把面板关掉
      onMouseDown={(event) => event.preventDefault()}
    >
      <div className="slash-preview border-b border-line bg-surface-1 px-[11px] py-[9px]">
        <div className="slash-preview-head flex min-w-0 items-center gap-1.5 text-text-2">
          {view.skill ? <Sparkles size={12} aria-hidden="true" /> : <Terminal size={12} aria-hidden="true" />}
          <code className="slash-usage overflow-hidden font-mono text-[12.5px] text-ellipsis whitespace-nowrap text-text-1">
            {view.usage}
          </code>
          {view.command?.argumentLabel ? (
            <span className="slash-preview-arg ml-auto flex-none rounded-full bg-surface-3 px-1.5 py-px text-[11px] text-text-3">
              参数：{view.command.argumentLabel}
            </span>
          ) : null}
        </div>
        <p className="slash-description mt-[5px] text-[12px] leading-[1.5] text-text-3" id={descriptionId}>
          {view.description}
        </p>
      </div>

      <div
        className="slash-list flex min-h-0 flex-col gap-0.5 overflow-y-auto p-1 empty:hidden"
        id={listboxId}
        role="listbox"
        aria-label="命令与技能面板"
        aria-describedby={descriptionId}
        aria-activedescendant={activeDescendant}
        ref={listRef}
        // detached 时列表自己接键盘；输入框触发时键盘仍由 textarea 处理，这里不抢焦点
        tabIndex={detached ? -1 : undefined}
        onKeyDown={
          detached
            ? (event) => {
                const result = handleSlashKey(event, view, activeIndex)
                if (!result) {
                  if (event.key === 'Escape') onClose()
                  return
                }
                event.preventDefault()
                if (result.type === 'move') onMove(result.index)
                else if (result.type === 'pick') onPick(result.suggestion)
                else onClose()
              }
            : undefined
        }
      >
        {view.suggestions.map((suggestion, index) => {
          // 分组标题只是视觉分隔，不参与候选编号：键盘上下与 aria-activedescendant 仍按 index 走
          // 参数候选（kind:'argument'）没有 group，不能给它们渲染「命令」标题
          const previous = view.suggestions[index - 1]
          const showGroupTitle =
            suggestion.group !== undefined && (index === 0 || suggestion.group !== previous.group)
          return (
            <Fragment key={`${suggestion.kind}-${suggestion.value}-${index}`}>
              {showGroupTitle ? (
                <div
                  className={`slash-group-title px-[9px] text-[11px] tracking-[0.04em] text-text-3 select-none ${
                    index === 0 ? 'pt-1.5 pb-[3px]' : 'mt-1 border-t border-line pt-2 pb-[3px]'
                  }`}
                  role="presentation"
                >
                  {suggestion.group === 'skill' ? '技能' : '命令'}
                </div>
              ) : null}
              <div
                id={slashOptionId(listboxId, index)}
                role="option"
                data-index={index}
                aria-selected={index === activeIndex}
                aria-label={suggestion.detail ? `${suggestion.label} · ${suggestion.detail}` : suggestion.label}
                className={`slash-item${index === activeIndex ? ' is-active' : ''}`}
                onMouseEnter={() => onHover(index)}
                // 用 mousedown 并阻止默认行为：否则输入框先失焦，面板会被关掉
                onMouseDown={(event) => {
                  event.preventDefault()
                  onPick(suggestion)
                }}
                // 键盘 / 脚本触发的合成点击（detail 为 0）没有 mousedown，在这里兜底
                onClick={(event) => {
                  if (event.detail > 0) return
                  onPick(suggestion)
                }}
              >
                <span className="slash-item-label max-w-[55%] flex-none overflow-hidden text-ellipsis whitespace-nowrap">
                  {suggestion.label}
                </span>
                {suggestion.detail ? (
                  <span className="slash-item-detail min-w-0 flex-1 overflow-hidden text-right text-[11.5px] text-ellipsis whitespace-nowrap text-text-3">
                    {suggestion.detail}
                  </span>
                ) : null}
                {suggestion.selected ? <Check size={13} className="menu-check" aria-hidden="true" /> : null}
              </div>
            </Fragment>
          )
        })}
      </div>

      {/* 空态放在 listbox 外面：listbox 只允许 option 子节点，这里用 status 让读屏能播报 */}
      {empty ? (
        <div className="slash-empty flex flex-col gap-[3px] px-3 py-2.5 text-[12px] text-text-3" role="status">
          {view.freeText
            ? view.query.trim().length > 0
              ? `按回车执行「${view.skill?.name ?? ''}」`
              : `输入任务描述后按回车执行「${view.skill?.name ?? ''}」`
            : view.command
              ? view.command.argumentKind === 'text'
                ? '输入参数后按回车执行；留空直接回车也可'
                : `没有匹配「${view.query}」的参数`
              : '没有匹配的命令或技能'}
          <span className="slash-empty-hint text-[11px] opacity-80">
            {view.freeText || view.command?.argumentKind === 'text' ? 'Esc 关闭面板' : '按回车按当前内容执行或发送'}
          </span>
        </div>
      ) : null}

      <div className="slash-foot flex items-center gap-2 border-t border-line px-[11px] py-1.5 text-[11px] text-text-3">
        <span>
          {view.freeText
            ? '输入任务后按回车执行技能'
            : view.command
              ? '选择参数后立即执行'
              : '选择命令或技能后继续补全'}
        </span>
        <span className="spacer" />
        <span>↑↓ 选择 · Tab/Enter 确认 · Esc 关闭</span>
      </div>
    </div>
  )
}
