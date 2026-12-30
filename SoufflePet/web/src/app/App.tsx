// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { useEffect } from 'react'
import { useAppStore } from '@/stores/appStore'
import { useSessionStore } from '@/stores/sessionStore'
import { navigate, useRoute } from './router'
import { AppShell } from './AppShell'
import { ChatPage } from '@/features/chat/ChatPage'
import { PluginPage } from '@/features/plugins/PluginPage'
import { ExtensionsPage } from '@/features/settings/ExtensionsPage'
import { SettingsPage } from '@/features/settings/SettingsPage'
import { TasksPage } from '@/features/settings/tasks/TasksPage'
import { ToastHost } from '@/ui/ToastHost'
import { ErrorBoundary } from '@/ui/ErrorBoundary'

function BootScreen() {
  return (
    <div className="grid h-full place-items-center bg-surface-1 text-text-3">
      <div className="text-center">
        <div className="boot-mark" />
        <div>正在连接 SoufflePet…</div>
      </div>
    </div>
  )
}

function BridgeErrorScreen({ message }: { message: string }) {
  return (
    <div
      className="flex h-full flex-col items-center justify-center gap-2 bg-surface-1 p-6 text-center text-text-2"
      role="alert"
    >
      <div className="text-[16px] font-[650] text-text-1">无法连接桌宠宿主</div>
      <div>{message}</div>
      <div className="text-[12px] text-text-3">请确认 WebView2 Runtime 已安装，并从托盘重新打开窗口。</div>
      <button className="btn btn-sm" type="button" onClick={() => window.location.reload()}>
        重试
      </button>
    </div>
  )
}

function RouteView() {
  const route = useRoute()
  const routeKey =
    route.kind === 'chat'
      ? `chat:${route.sessionId ?? ''}`
      : route.kind === 'settings'
        ? `settings:${route.panel}`
        : route.kind === 'extensions'
          ? `extensions:${route.tab}`
          : route.kind === 'tasks'
            ? `tasks:${route.tab}`
            : route.kind === 'pluginPage'
              ? `pluginPage:${route.pluginId}/${route.pageId}`
              : 'unknown'

  let page
  if (route.kind === 'settings') page = <SettingsPage panel={route.panel} />
  else if (route.kind === 'extensions') page = <ExtensionsPage tab={route.tab} />
  else if (route.kind === 'tasks') page = <TasksPage tab={route.tab} />
  else if (route.kind === 'pluginPage') page = <PluginPage pluginId={route.pluginId} pageId={route.pageId} />
  else if (route.kind === 'chat') page = <ChatPage sessionId={route.sessionId} />
  else page = <ChatPage />

  // 以路由为 key 重挂载整页，配合 .page-frame 的入场过渡
  return (
    <div key={routeKey} className="page-frame flex min-h-0 min-w-0 flex-1 flex-col">
      {page}
    </div>
  )
}

export function App() {
  const ready = useAppStore((state) => state.ready)
  const bridgeError = useAppStore((state) => state.bridgeError)
  const activeId = useSessionStore((state) => state.activeId)
  const route = useRoute()

  useEffect(() => {
    if (!ready) return
    if (route.kind === 'unknown') {
      navigate({ kind: 'chat', sessionId: activeId ?? undefined }, true)
      return
    }
    if (route.kind === 'chat' && !route.sessionId && activeId) {
      navigate({ kind: 'chat', sessionId: activeId }, true)
    }
  }, [ready, route, activeId])

  useEffect(() => {
    // 宿主 nav.goto 会直接改 hash；这里只负责初始空路由落到当前会话。
    if (!window.location.hash && ready) {
      navigate({ kind: 'chat', sessionId: activeId ?? undefined }, true)
    }
  }, [ready, activeId])

  if (bridgeError) return <BridgeErrorScreen message={bridgeError} />
  if (!ready) return <BootScreen />

  return (
    <ErrorBoundary>
      <AppShell>
        <RouteView />
      </AppShell>
      <ToastHost />
    </ErrorBoundary>
  )
}
