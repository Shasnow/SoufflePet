// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import type { ReactNode } from 'react'
import { useEffect } from 'react'
import { useThemeStore } from '@/stores/themeStore'
import { useUiStore } from '@/stores/uiStore'
import { AppBackground } from './AppBackground'
import { useRoute } from './router'
import { Sidebar } from './Sidebar'
import { TopBar } from './TopBar'
import { WindowEdges } from './WindowEdges'

export function AppShell({ children }: { children: ReactNode }) {
  const collapsed = useUiStore((state) => state.sidebarCollapsed)
  const drawerOpen = useUiStore((state) => state.drawerOpen)
  const setDrawerOpen = useUiStore((state) => state.setDrawerOpen)
  const wallpaperActive = useThemeStore(
    (state) => state.theme.backgroundType !== 'none' && Boolean(state.theme.backgroundUrl),
  )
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

  useEffect(() => {
    if (window.innerWidth >= 720) setDrawerOpen(false)
  }, [routeKey, setDrawerOpen])

  return (
    <div
      className="app-shell"
      data-sidebar-collapsed={collapsed ? 'true' : 'false'}
      data-drawer-open={drawerOpen ? 'true' : 'false'}
      data-wallpaper={wallpaperActive ? 'true' : 'false'}
    >
      <AppBackground />
      <TopBar />
      <div className="relative flex min-h-0 flex-1">
        <Sidebar />
        <main className={`flex min-h-0 min-w-0 flex-1 flex-col ${wallpaperActive ? 'app-main-wallpaper' : 'bg-surface-1'}`}>
          {children}
        </main>
      </div>
      <div
        className="sidebar-scrim"
        role="presentation"
        onClick={() => setDrawerOpen(false)}
      />
      <WindowEdges />
    </div>
  )
}