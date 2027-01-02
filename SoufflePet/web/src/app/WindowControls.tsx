// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { Copy, Minus, Pin, PinOff, Square, X } from 'lucide-react'
import { useRef, useState, type ReactNode } from 'react'
import { invoke } from '@/bridge/client'
import type { WindowStateDto } from '@/bridge/contracts'
import { useUiStore } from '@/stores/uiStore'

/** 无边框窗口的拖拽区：左键按住移动窗口，双击最大化/还原；带 data-no-drag 的控件不触发拖拽。 */
export function WindowDragRegion({
  className = '',
  children,
}: {
  className?: string
  children?: ReactNode
}) {
  const start = useRef<{ x: number; y: number } | null>(null)
  const clear = () => {
    start.current = null
  }

  return (
    <div
      className={className}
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
        start.current = null
        void invoke('window.drag').catch(() => undefined)
      }}
      onPointerUp={clear}
      onPointerCancel={clear}
      onDoubleClick={() => {
        clear()
        void invoke('window.maximize').catch(() => undefined)
      }}
    >
      {children}
    </div>
  )
}

/** 标题栏右侧的窗口控制：置顶、最小化、最大化/还原、关闭。 */
export function WindowControls() {
  const maximized = useUiStore((state) => state.maximized)
  const alwaysOnTop = useUiStore((state) => state.alwaysOnTop)
  const setAlwaysOnTop = useUiStore((state) => state.setAlwaysOnTop)
  const setWindowState = useUiStore((state) => state.setWindowState)
  // 用 ref 同步拦截连击：state 更新是异步的，同一帧内的两次点击都会看到旧的 busy 值。
  const pinBusyRef = useRef(false)
  const [pinBusy, setPinBusy] = useState(false)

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
  )
}
