// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { ChevronRight, Copy, Minus, PanelLeft, Pin, PinOff, Sparkles, Square, Users, X } from 'lucide-react'
import { useMemo, useRef, useState } from 'react'
import { invoke } from '@/bridge/client'
import type { SessionSummaryDto, WindowStateDto } from '@/bridge/contracts'
import { useAppStore } from '@/stores/appStore'
import { ancestorsOf, useSessionStore } from '@/stores/sessionStore'
import { useThemeStore } from '@/stores/themeStore'
import { useUiStore } from '@/stores/uiStore'
import { formatRelative } from '@/ui/format'
import { Popover } from '@/ui/Popover'
import { chatRoute, navigate, SETTINGS_PANELS, useRoute } from './router'

/** 当前会话的子代理数量；点开列出子会话入口，点击即可进入查看完整执行过程。 */
function SubagentMenu({ parentId, sessions }: { parentId: string; sessions: SessionSummaryDto[] }) {
  const [open, setOpen] = useState(false)
  const children = useMemo(
    () =>
      sessions
        .filter((session) => session.parentSessionId === parentId)
        .sort((a, b) => Date.parse(b.updatedAt) - Date.parse(a.updatedAt)),
    [sessions, parentId],
  )

  if (children.length === 0) return null

  const waitingCount = children.filter((child) => child.waitingForUser).length

  return (
    <Popover
      open={open}
      onOpenChange={setOpen}
      className="subagent-popover min-w-[320px] max-w-95 p-1"
      trigger={
        <button
          type="button"
          className="subagent-chip inline-flex h-6 flex-none items-center gap-1.5 rounded-full border border-line bg-surface-2 px-2.5 text-[12px] text-text-2 transition-[border-color,color] duration-[120ms] ease-[ease] hover:border-accent hover:text-text-1"
          data-no-drag
          title="查看子代理会话"
        >
          <Users size={14} />
          <span>{waitingCount > 0 ? `${waitingCount} 个等待处理` : `${children.length} 个子代理`}</span>
          {children.some((child) => child.generating || child.waitingForUser) ? (
            <span className="subagent-chip-pulse h-1.5 w-1.5 rounded-full bg-accent animate-[subagent-pulse_1.2s_ease-in-out_infinite]" />
          ) : null}
        </button>
      }
    >
      <div className="subagent-panel flex flex-col">
        <div className="subagent-panel-head flex items-center justify-between px-2.5 pt-2 pb-1.5 text-[11px] tracking-[0.06em] text-text-3 uppercase">
          <span>子代理</span>
          <span className="subagent-panel-count rounded-full bg-surface-3 px-1.5 text-text-2">{children.length}</span>
        </div>
        <div className="subagent-list flex max-h-80 flex-col gap-0.5 overflow-auto">
          {children.map((child) => (
            <button
              key={child.id}
              type="button"
              className="subagent-item flex w-full items-center gap-2.5 rounded-xs px-2.5 py-2.25 text-left text-text-1 transition-colors duration-[120ms] ease-[ease] hover:bg-surface-3"
              onClick={() => {
                setOpen(false)
                navigate(chatRoute(child.id))
              }}
            >
              <span
                className={`subagent-dot h-1.75 w-1.75 flex-none rounded-full ${
                  child.generating ? 'is-running bg-accent shadow-[0_0_0_3px_var(--accent-soft)]' : 'bg-text-3'
                }`}
              />
              <span className="subagent-item-text flex min-w-0 flex-1 flex-col gap-0.5">
                <span className="subagent-item-title overflow-hidden text-[13px] text-ellipsis whitespace-nowrap">
                  {child.title}
                </span>
                <span className="subagent-item-sub overflow-hidden text-[11px] text-ellipsis whitespace-nowrap text-text-3">
                  {child.lastUserText ?? '暂无消息'}
                </span>
              </span>
              <span className="subagent-item-meta flex flex-none flex-col items-end gap-0.5 text-[11px] text-text-3">
                <span>
                  {child.waitingForUser ? '等待你的处理' : child.generating ? '运行中' : formatRelative(child.updatedAt)}
                </span>
                <span className="subagent-item-count text-[10px]">{child.messageCount} 条</span>
              </span>
              <ChevronRight size={14} className="subagent-item-arrow flex-none text-text-3" />
            </button>
          ))}
        </div>
      </div>
    </Popover>
  )
}

export function TopBar() {
  const pet = useAppStore((state) => state.pet)
  const wallpaperActive = useThemeStore(
    (state) => state.theme.backgroundType !== 'none' && Boolean(state.theme.backgroundUrl),
  )
  const sessions = useSessionStore((state) => state.sessions)
  const activeId = useSessionStore((state) => state.activeId)
  const maximized = useUiStore((state) => state.maximized)
  const alwaysOnTop = useUiStore((state) => state.alwaysOnTop)
  const setAlwaysOnTop = useUiStore((state) => state.setAlwaysOnTop)
  const setWindowState = useUiStore((state) => state.setWindowState)
  const toggleSidebar = useUiStore((state) => state.toggleSidebar)
  const route = useRoute()

  const timer = useRef<number | null>(null)
  const start = useRef<{ x: number; y: number } | null>(null)
  // 用 ref 同步拦截连击：state 更新是异步的，同一帧内的两次点击都会看到旧的 busy 值。
  const pinBusyRef = useRef(false)
  const [pinBusy, setPinBusy] = useState(false)

  const activeSession = sessions.find((session) => session.id === activeId)
  const ancestors = useMemo(() => ancestorsOf(sessions, activeId), [sessions, activeId])
  const title =
    route.kind === 'chat'
      ? activeSession?.title ?? '新会话'
      : route.kind === 'settings'
        ? SETTINGS_PANELS.find((panel) => panel.id === route.panel)?.label ?? '设置'
        : route.kind === 'extensions'
          ? '插件与扩展'
          : route.kind === 'tasks'
            ? '自动化'
            : 'SoufflePet'

  // 子会话的标题前缀显示完整祖先链：父会话可点击跳回，子会话本身是当前项。
  const crumbs =
    route.kind === 'chat' && ancestors.length > 0
      ? [
          ...ancestors.map((session) => ({ id: session.id, title: session.title, current: false })),
          { id: activeId ?? '', title, current: true },
        ]
      : null

  const clearTimer = () => {
    if (timer.current !== null) {
      window.clearTimeout(timer.current)
      timer.current = null
    }
    start.current = null
  }

  const beginDrag = () => {
    timer.current = null
    start.current = null
    void invoke('window.drag').catch(() => undefined)
  }

  /** 置顶切换：先乐观更新按钮，宿主返回/广播后再对齐；失败回滚。 */
  const toggleAlwaysOnTop = async () => {
    if (pinBusyRef.current) return
    pinBusyRef.current = true
    setPinBusy(true)

    const next = !useUiStore.getState().alwaysOnTop
    setAlwaysOnTop(next)
    try {
      const state = await invoke<WindowStateDto>('window.toggleTopmost')
      setWindowState(state)
    } catch {
      setAlwaysOnTop(!next)
    } finally {
      pinBusyRef.current = false
      setPinBusy(false)
    }
  }

  return (
    <header className={`flex h-(--topbar-h) flex-none items-center gap-2 border-b border-line pl-2.5 pr-1.5 select-none ${wallpaperActive ? 'app-topbar-wallpaper' : 'bg-surface-0'}`}>
      <button
        type="button"
        className="inline-flex h-8 w-8 flex-none items-center justify-center rounded-sm border-0 bg-transparent text-text-2 transition-colors duration-[120ms] ease-[ease] hover:bg-surface-2 hover:text-text-1"
        aria-label="切换侧栏"
        title="切换侧栏"
        data-no-drag
        onClick={toggleSidebar}
      >
        <PanelLeft size={18} />
      </button>
      <div
        className="flex h-full min-w-0 flex-1 items-center gap-2"
        onPointerDown={(event) => {
          if (event.button !== 0) return
          const target = event.target as HTMLElement
          if (target.closest('[data-no-drag]')) return
          start.current = { x: event.clientX, y: event.clientY }
        }}
        onPointerMove={(event) => {
          if (!start.current) return
          const dx = event.clientX - start.current.x
          const dy = event.clientY - start.current.y
          if (dx * dx + dy * dy < 16) return
          beginDrag()
        }}
        onPointerUp={clearTimer}
        onPointerCancel={clearTimer}
        onDoubleClick={() => {
          clearTimer()
          void invoke('window.maximize').catch(() => undefined)
        }}
      >
        <Sparkles size={17} style={{ color: 'var(--accent)', flex: 'none' }} />
        <span style={{ fontWeight: 650, flex: 'none' }}>SoufflePet</span>
        <span className="min-w-0 truncate text-[13px] text-text-2 @max-[719px]:hidden">
          · {pet.name} ·{' '}
          {crumbs ? (
            <span className="inline-flex min-w-0 items-baseline">
              {crumbs.map((crumb) =>
                crumb.current ? (
                  <span key={crumb.id} className="topbar-crumb is-current max-w-45 cursor-default overflow-hidden text-ellipsis whitespace-nowrap border-0 bg-transparent p-0 text-text-1">{crumb.title}</span>
                ) : (
                  <button
                    key={crumb.id}
                    type="button"
                    className="topbar-crumb max-w-45 cursor-pointer overflow-hidden text-ellipsis whitespace-nowrap border-0 bg-transparent p-0 text-text-2 hover:text-text-1 hover:underline"
                    data-no-drag
                    onClick={() => navigate(chatRoute(crumb.id))}
                  >
                    {crumb.title}
                  </button>
                ),
              )}
            </span>
          ) : (
            title
          )}
        </span>
        {route.kind === 'chat' && activeId ? (
          <SubagentMenu parentId={activeId} sessions={sessions} />
        ) : null}
      </div>
      <div className="flex items-center gap-0.5">
        <button
          type="button"
          className="window-btn"
          data-active={alwaysOnTop}
          aria-label={alwaysOnTop ? '取消置顶' : '置顶窗口'}
          aria-pressed={alwaysOnTop}
          title={alwaysOnTop ? '取消置顶' : '置顶窗口'}
          disabled={pinBusy}
          data-no-drag
          onClick={() => void toggleAlwaysOnTop()}
        >
          {alwaysOnTop ? <PinOff size={14} /> : <Pin size={14} />}
        </button>
        <button
          type="button"
          className="window-btn"
          aria-label="最小化"
          title="最小化"
          data-no-drag
          onClick={() => void invoke('window.minimize').catch(() => undefined)}
        >
          <Minus size={15} />
        </button>
        <button
          type="button"
          className="window-btn"
          aria-label={maximized ? '还原' : '最大化'}
          title={maximized ? '还原' : '最大化'}
          data-no-drag
          onClick={() => void invoke('window.maximize').catch(() => undefined)}
        >
          {maximized ? <Copy size={13} /> : <Square size={13} />}
        </button>
        <button
          type="button"
          className="window-btn is-close"
          aria-label="关闭"
          title="关闭（隐藏到托盘）"
          data-no-drag
          onClick={() => void invoke('window.close').catch(() => undefined)}
        >
          <X size={16} />
        </button>
      </div>
    </header>
  )
}