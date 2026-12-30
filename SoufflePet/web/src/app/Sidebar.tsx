// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import * as DropdownMenu from '@radix-ui/react-dropdown-menu'
import {
  Blocks,
  ChevronRight,
  Clock,
  Ellipsis,
  FolderOpen,
  MessageSquarePlus,
  Pencil,
  Plus,
  Search,
  Settings,
  Sparkles,
  Trash2,
  X,
} from 'lucide-react'
import { useMemo, useRef, useState } from 'react'
import type { CSSProperties, KeyboardEvent as ReactKeyboardEvent, PointerEvent as ReactPointerEvent } from 'react'
import { invoke } from '@/bridge/client'
import type { PluginUiSlotDto, SessionSummaryDto, WorkspaceDto } from '@/bridge/contracts'
import { useAppStore } from '@/stores/appStore'
import { useChatStore } from '@/stores/chatStore'
import { filterSessions, groupSessions, useSessionStore, visibleSessions } from '@/stores/sessionStore'
import { SIDEBAR_MAX_W, SIDEBAR_MIN_W, useUiStore } from '@/stores/uiStore'
import { useToastStore } from '@/stores/toastStore'
import { Dialog } from '@/ui/Dialog'
import { PluginIcon } from '@/ui/PluginIcon'
import { Popover } from '@/ui/Popover'
import {
  chatRoute,
  extensionsRoute,
  navigate,
  pluginPageRoute,
  SETTINGS_PANELS,
  settingsRoute,
  tasksRoute,
  useRoute,
} from '@/app/router'
import type { SettingsPanel } from '@/app/router'
import { SessionItem } from '@/features/sessions/SessionItem'

export function Sidebar() {
  const pet = useAppStore((state) => state.pet)
  const workspaces = useAppStore((state) => state.workspaces)
  const pluginUiSlots = useAppStore((state) => state.pluginUiSlots)
  const sessions = useSessionStore((state) => state.sessions)
  const activeId = useSessionStore((state) => state.activeId)
  const query = useSessionStore((state) => state.query)
  const setQuery = useSessionStore((state) => state.setQuery)
  const renameLocal = useSessionStore((state) => state.renameLocal)
  const removeLocal = useSessionStore((state) => state.removeLocal)
  const setUpdated = useSessionStore((state) => state.setUpdated)
  const removeChat = useChatStore((state) => state.removeSession)
  const setActive = useSessionStore((state) => state.setActive)
  const setDrawerOpen = useUiStore((state) => state.setDrawerOpen)
  const pushToast = useToastStore((state) => state.push)
  const sidebarWidth = useUiStore((state) => state.sidebarWidth)
  const setSidebarWidth = useUiStore((state) => state.setSidebarWidth)
  const route = useRoute()

  const [moreOpen, setMoreOpen] = useState(false)
  const [resizing, setResizing] = useState(false)
  const [searchOpen, setSearchOpen] = useState(false)
  const [editing, setEditing] = useState<SessionSummaryDto | null>(null)
  const [editTitle, setEditTitle] = useState('')
  const [deleting, setDeleting] = useState<SessionSummaryDto | null>(null)
  const [busy, setBusy] = useState(false)
  const [collapsed, setCollapsed] = useState<Record<string, boolean>>({})
  const [renamingWorkspace, setRenamingWorkspace] = useState<{ path: string; name: string } | null>(null)
  const [workspaceTitle, setWorkspaceTitle] = useState('')
  const [deletingWorkspace, setDeletingWorkspace] = useState<{
    path: string
    name: string
    count: number
  } | null>(null)
  const searchButton = useRef<HTMLButtonElement | null>(null)
  // 记录工作区菜单是否由指针打开：关闭时据此决定是否把焦点还给触发按钮
  const menuByPointer = useRef(false)

  const toggleCollapsed = (key: string) =>
    setCollapsed((prev) => ({ ...prev, [key]: !prev[key] }))

  const openSearch = () => setSearchOpen(true)

  const closeSearch = () => {
    setSearchOpen(false)
    setQuery('')
    // 收起后搜索按钮才重新挂载，等一帧再还焦点，避免焦点掉到 body
    window.setTimeout(() => searchButton.current?.focus(), 0)
  }

  // 子代理会话不在侧栏列出：它们从父会话的子代理工具气泡进入。
  const listed = useMemo(() => visibleSessions(sessions), [sessions])
  const filtered = useMemo(() => filterSessions(listed, query), [listed, query])
  // 搜索时不显示没有命中会话的空工作区分组
  const groups = useMemo(
    () => groupSessions(filtered, query ? [] : workspaces),
    [filtered, workspaces, query],
  )
  const pluginPages = useMemo(
    () => pluginUiSlots.filter((slot) => slot.slot === 'sidebar.page'),
    [pluginUiSlots],
  )

  const currentPanel = route.kind === 'settings' ? route.panel : null
  const moreActive = currentPanel !== null

  const closeDrawer = () => {
    if (window.innerWidth < 720) setDrawerOpen(false)
  }

  const openChat = (sessionId?: string) => {
    navigate(chatRoute(sessionId))
    closeDrawer()
  }

  const openSettings = (panel: SettingsPanel) => {
    navigate(settingsRoute(panel))
    setMoreOpen(false)
    closeDrawer()
  }

  const openExtensions = () => {
    // 已经在该页时停留在当前标签，否则默认打开插件标签
    navigate(extensionsRoute(route.kind === 'extensions' ? route.tab : 'plugins'))
    closeDrawer()
  }

  const openTasks = () => {
    navigate(tasksRoute())
    closeDrawer()
  }

  const openPluginPage = (slot: PluginUiSlotDto) => {
    if (!slot.id) return
    navigate(pluginPageRoute(slot.pluginId, slot.id))
    closeDrawer()
  }

  const createSession = async (workspacePath?: string) => {
    if (busy) return
    setBusy(true)
    try {
      const summary = await invoke<SessionSummaryDto>(
        'session.new',
        workspacePath ? { workspacePath } : {},
      )
      navigate(chatRoute(summary.id))
      closeDrawer()
    } catch (error) {
      console.warn('create session failed', error)
    } finally {
      setBusy(false)
    }
  }

  const pickWorkspace = async () => {
    try {
      const workspace = await invoke<WorkspaceDto | null>('chat.workspace.pick')
      if (workspace) {
        // 新选中的工作区立即进入全局列表，会话删空后分组也不会消失
        const app = useAppStore.getState()
        if (!app.workspaces.some((item) => item.path === workspace.path)) {
          app.setWorkspaces([...app.workspaces, workspace])
        }
        await createSession(workspace.path)
      }
    } catch (error) {
      console.warn('pick workspace failed', error)
    }
  }

  const saveTitle = async () => {
    if (!editing) return
    const title = editTitle.trim()
    if (!title) return
    setBusy(true)
    try {
      await invoke('session.rename', { sessionId: editing.id, title })
      renameLocal(editing.id, title)
      setEditing(null)
    } catch (error) {
      console.warn('rename session failed', error)
    } finally {
      setBusy(false)
    }
  }

  const confirmDelete = async () => {
    if (!deleting) return
    setBusy(true)
    try {
      const result = await invoke<{ sessions: SessionSummaryDto[]; activeId: string | null }>(
        'session.delete',
        { sessionId: deleting.id },
      )
      removeChat(deleting.id)
      removeLocal(deleting.id, result.activeId)
      setActive(result.activeId)
      if (deleting.id === activeId) {
        navigate(chatRoute(result.activeId ?? undefined), true)
      }
      setDeleting(null)
    } catch (error) {
      console.warn('delete session failed', error)
    } finally {
      setBusy(false)
    }
  }

  const startRenameWorkspace = (key: string, name: string) => {
    setWorkspaceTitle(name)
    setRenamingWorkspace({ path: key, name })
  }

  /** 交给宿主用资源管理器打开工作区目录（网页层不能直接碰本机 Shell）。 */
  const openWorkspaceFolder = async (path: string) => {
    try {
      await invoke('chat.workspace.open', { path })
    } catch (error) {
      console.warn('open workspace folder failed', error)
      pushToast({ level: 'error', text: '打开工作区文件夹失败' })
    }
  }

  const saveWorkspaceName = async () => {
    if (!renamingWorkspace) return
    const name = workspaceTitle.trim()
    if (!name) return
    setBusy(true)
    try {
      await invoke('chat.workspace.rename', { path: renamingWorkspace.path, name })
      setRenamingWorkspace(null)
    } catch (error) {
      console.warn('rename workspace failed', error)
    } finally {
      setBusy(false)
    }
  }

  const confirmDeleteWorkspace = async () => {
    if (!deletingWorkspace) return
    setBusy(true)
    try {
      const ids = sessions
        .filter((session) => (session.workspacePath ?? '') === deletingWorkspace.path)
        .map((session) => session.id)
      const result = await invoke<{ sessions: SessionSummaryDto[]; activeId: string | null }>(
        'chat.workspace.delete',
        { path: deletingWorkspace.path, deleteSessions: true },
      )
      ids.forEach((id) => removeChat(id))
      setUpdated(result.sessions, result.activeId)
      // 宿主推送的 workspace op 会同步全量列表，这里先本地兜底移除（无活动会话时宿主不会推 op）
      const app = useAppStore.getState()
      app.setWorkspaces(app.workspaces.filter((item) => item.path !== deletingWorkspace.path))
      if (ids.some((id) => id === activeId)) {
        navigate(chatRoute(result.activeId ?? undefined), true)
      }
      setDeletingWorkspace(null)
    } catch (error) {
      console.warn('delete workspace failed', error)
    } finally {
      setBusy(false)
    }
  }

  // 拖拽右边缘调整侧栏宽度：限制在 [SIDEBAR_MIN_W, SIDEBAR_MAX_W] 且给主内容留出空间
  const startResize = (event: ReactPointerEvent<HTMLDivElement>) => {
    if (event.button !== 0) return
    event.preventDefault()
    const startX = event.clientX
    const startWidth = sidebarWidth
    const maxWidth = Math.max(SIDEBAR_MIN_W, Math.min(SIDEBAR_MAX_W, window.innerWidth - 420))
    setResizing(true)
    document.body.classList.add('is-resizing-sidebar')
    const onMove = (moveEvent: PointerEvent) => {
      const next = Math.min(maxWidth, Math.max(SIDEBAR_MIN_W, startWidth + moveEvent.clientX - startX))
      setSidebarWidth(next)
    }
    const onEnd = () => {
      document.removeEventListener('pointermove', onMove)
      document.removeEventListener('pointerup', onEnd)
      document.removeEventListener('pointercancel', onEnd)
      document.body.classList.remove('is-resizing-sidebar')
      setResizing(false)
    }
    document.addEventListener('pointermove', onMove)
    document.addEventListener('pointerup', onEnd)
    document.addEventListener('pointercancel', onEnd)
  }

  const resizeWithKeyboard = (event: ReactKeyboardEvent<HTMLDivElement>) => {
    if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') return
    event.preventDefault()
    setSidebarWidth(sidebarWidth + (event.key === 'ArrowRight' ? 16 : -16))
  }

  return (
    <aside
      className="sidebar"
      aria-label="侧边栏"
      style={{ '--sidebar-w': `${sidebarWidth}px` } as CSSProperties}
    >
      <div
        className={`sidebar-resizer${resizing ? ' is-active' : ''}`}
        role="separator"
        aria-orientation="vertical"
        aria-label="调整侧边栏宽度"
        aria-valuemin={SIDEBAR_MIN_W}
        aria-valuemax={SIDEBAR_MAX_W}
        aria-valuenow={sidebarWidth}
        tabIndex={0}
        onPointerDown={startResize}
        onKeyDown={resizeWithKeyboard}
      />

      <div className="flex items-center gap-2 px-3 pb-1.5 pt-3">
        <button type="button" className="flex min-w-0 flex-1 items-center gap-2.5 rounded-md px-2 py-1.5 text-text-1" onClick={() => openChat(activeId ?? undefined)}>
          <span className="brand-mark">
            <Sparkles size={16} />
          </span>
          <span className="min-w-0 truncate font-[650] tracking-[0.01em]">SoufflePet</span>
        </button>
      </div>

      <div className="flex-none px-2 pt-1">
        <div className="flex flex-col gap-0.5">
          <button
            type="button"
            className="nav-item nav-new mb-1.5"
            disabled={busy}
            onClick={() => void createSession()}
          >
            <MessageSquarePlus size={17} className="h-4.5 w-4.5 flex-none" />
            <span className="nav-label">新会话</span>
            <Plus size={14} style={{ marginLeft: 'auto' }} />
          </button>

          <button
            type="button"
            className="nav-item"
            data-active={route.kind === 'extensions' ? 'true' : 'false'}
            onClick={() => openExtensions()}
          >
            <Blocks size={17} className="h-4.5 w-4.5 flex-none" />
            <span className="nav-label">插件与扩展</span>
          </button>
          <button
            type="button"
            className="nav-item"
            data-active={route.kind === 'tasks' ? 'true' : 'false'}
            onClick={() => openTasks()}
          >
            <Clock size={17} className="h-4.5 w-4.5 flex-none" />
            <span className="nav-label">自动化任务</span>
          </button>

          {pluginPages.map((slot) => (
            <button
              key={slot.entryId}
              type="button"
              className="nav-item"
              title={slot.view.title ?? undefined}
              data-active={
                route.kind === 'pluginPage' &&
                route.pluginId === slot.pluginId &&
                route.pageId === slot.id
                  ? 'true'
                  : 'false'
              }
              onClick={() => openPluginPage(slot)}
            >
              <PluginIcon
                name={slot.view.icon}
                size={17}
                className="h-4.5 w-4.5 flex-none"
                fallback={<Blocks size={17} className="h-4.5 w-4.5 flex-none" />}
              />
              <span className="nav-label">{slot.view.title ?? '插件页面'}</span>
            </button>
          ))}

          <Popover
            open={moreOpen}
            onOpenChange={setMoreOpen}
            side="right"
            align="start"
            trigger={
              <button
                type="button"
                className="nav-item"
                data-active={moreActive ? 'true' : 'false'}
              >
                <Ellipsis size={17} className="h-4.5 w-4.5 flex-none" />
                <span className="nav-label">更多</span>
              </button>
            }
          >
            <div className="menu-label">设置与工具</div>
            {SETTINGS_PANELS.map((item) => (
              <button
                key={item.id}
                type="button"
                className="menu-item"
                data-active={currentPanel === item.id ? 'true' : 'false'}
                onClick={() => openSettings(item.id)}
              >
                {item.label}
              </button>
            ))}
          </Popover>
        </div>
      </div>

      <div className="mt-4 flex h-8.5 flex-none items-center gap-1.5 px-2 py-1 text-[11px] uppercase tracking-[0.08em] text-text-3 data-[searching=true]:px-1.5 data-[searching=true]:normal-case data-[searching=true]:tracking-normal" data-searching={searchOpen ? 'true' : 'false'}>
        {searchOpen ? (
          <div className="flex h-6.5 min-w-0 flex-1 animate-[fade-in_120ms_ease] items-center gap-1 rounded-sm pl-2 pr-0.5">
            <Search size={13} className="flex-none text-text-3" />
            <input
              className="min-w-0 flex-1 border-0 bg-transparent text-[12.5px] text-text-1 outline-none"
              value={query}
              placeholder="搜索会话名称"
              aria-label="搜索会话"
              autoFocus
              onChange={(event) => setQuery(event.target.value)}
              onKeyDown={(event) => {
                if (event.key === 'Escape') {
                  event.stopPropagation()
                  closeSearch()
                }
              }}
            />
            <button
              type="button"
              className="icon-btn"
              aria-label="关闭搜索"
              onClick={() => closeSearch()}
            >
              <X size={13} />
            </button>
          </div>
        ) : (
          <>
            <span>工作区</span>
            <span className="spacer" />
            <button
              ref={searchButton}
              type="button"
              className="icon-btn"
              aria-label="搜索会话"
              onClick={openSearch}
            >
              <Search size={14} />
            </button>
            <button type="button" className="icon-btn" aria-label="选择工作区" onClick={() => void pickWorkspace()}>
              <FolderOpen size={14} />
            </button>
            <button
              type="button"
              className="icon-btn"
              aria-label="新建会话"
              onClick={() => void createSession()}
            >
              <Plus size={14} />
            </button>
          </>
        )}
      </div>

      <div className="sidebar-scroll min-h-0 flex-1 overflow-y-auto px-2 pb-3">
        <section className="sidebar-section" aria-label="工作区与会话">
          {groups.length === 0 ? (
            <div className="sidebar-empty">
              {query ? '没有匹配的会话。' : '还没有会话，发出第一条消息后会出现在这里。'}
            </div>
          ) : (
            groups.map((group) => {
              const groupKey = group.key || 'default'
              // 搜索时强制展开，避免命中的会话被折叠状态隐藏
              const isCollapsed = !query && (collapsed[groupKey] ?? false)
              return (
                <div className="mt-1" key={groupKey}>
                  <div className="workspace-title flex items-center gap-1.5 px-2 py-1.25 text-[12px] font-semibold text-text-2" title={group.key}>
                    <button
                      type="button"
                      className="workspace-toggle flex min-w-0 flex-1 cursor-pointer items-center gap-1.5 border-0 bg-transparent p-0 text-left text-inherit"
                      aria-expanded={!isCollapsed}
                      onClick={() => toggleCollapsed(groupKey)}
                    >
                      <span className="workspace-icon grid h-3.25 w-3.25 flex-none">
                        <FolderOpen size={13} className="workspace-folder" />
                        <ChevronRight
                          size={13}
                          className="workspace-chevron text-text-3 data-[expanded=true]:rotate-90"
                          data-expanded={isCollapsed ? 'false' : 'true'}
                        />
                      </span>
                      <span className="name truncate">{group.name}</span>
                    </button>
                    <div className="workspace-actions ml-auto flex flex-none items-center gap-0.5">
                      {group.key ? (
                        <DropdownMenu.Root>
                          <DropdownMenu.Trigger asChild>
                            <button
                              type="button"
                              className="icon-btn"
                              aria-label={`${group.name} 工作区操作`}
                              onPointerDown={() => {
                                menuByPointer.current = true
                              }}
                              onKeyDown={() => {
                                menuByPointer.current = false
                              }}
                            >
                              <Ellipsis size={13} />
                            </button>
                          </DropdownMenu.Trigger>
                          <DropdownMenu.Portal>
                            <DropdownMenu.Content
                              className="popover menu-list"
                              sideOffset={4}
                              align="end"
                              onCloseAutoFocus={(event) => {
                                // 鼠标关闭时不要让焦点退回触发按钮，否则操作区会一直处于展开态
                                if (menuByPointer.current) event.preventDefault()
                              }}
                            >
                              <DropdownMenu.Item
                                className="menu-item"
                                onSelect={() => void openWorkspaceFolder(group.key)}
                              >
                                <FolderOpen size={14} />
                                打开文件夹
                              </DropdownMenu.Item>
                              <DropdownMenu.Separator className="menu-sep" />
                              <DropdownMenu.Item
                                className="menu-item"
                                onSelect={() => startRenameWorkspace(group.key, group.name)}
                              >
                                <Pencil size={14} />
                                重命名
                              </DropdownMenu.Item>
                              <DropdownMenu.Separator className="menu-sep" />
                              <DropdownMenu.Item
                                className="menu-item"
                                onSelect={() => {
                                  setDeletingWorkspace({
                                    path: group.key,
                                    name: group.name,
                                    count: sessions.filter(
                                      (session) => (session.workspacePath ?? '') === group.key,
                                    ).length,
                                  })
                                }}
                              >
                                <Trash2 size={14} style={{ color: 'var(--danger)' }} />
                                <span style={{ color: 'var(--danger)' }}>删除工作区</span>
                              </DropdownMenu.Item>
                            </DropdownMenu.Content>
                          </DropdownMenu.Portal>
                        </DropdownMenu.Root>
                      ) : null}
                      <button
                        type="button"
                        className="icon-btn"
                        aria-label={`在 ${group.name} 新建会话`}
                        onClick={() => void createSession(group.key || undefined)}
                      >
                        <Plus size={13} />
                      </button>
                    </div>
                  </div>
                  <div
                    className="workspace-sessions"
                    data-collapsed={isCollapsed ? 'true' : 'false'}
                    inert={isCollapsed ? true : undefined}
                  >
                    <div className="session-list flex flex-col gap-px">
                      {group.sessions.length === 0 ? (
                        // 空工作区至少保留一个新建入口，避免分组存在却无法开始会话
                        <button
                          type="button"
                          className="session-item session-new"
                          onClick={() => void createSession(group.key)}
                        >
                          <Plus size={12} />
                          <span className="title min-w-0 flex-1 truncate text-[12.5px]">新会话</span>
                        </button>
                      ) : (
                        group.sessions.map((session) => (
                          <SessionItem
                            key={session.id}
                            session={session}
                            active={route.kind === 'chat' && session.id === activeId}
                            onOpen={(item) => openChat(item.id)}
                            onRename={(item) => {
                              setEditing(item)
                              setEditTitle(item.title)
                            }}
                            onDelete={(item) => setDeleting(item)}
                          />
                        ))
                      )}
                    </div>
                  </div>
                </div>
              )
            })
          )}
        </section>
      </div>

      <div className="flex-none border-t border-line p-2">
        <div className="account-chip flex w-full items-center gap-2.25 rounded-sm px-2 py-1.75 text-left">
          <span className="account-avatar">{pet.initial}</span>
          <div className="min-w-0 flex-1">
            <div className="truncate text-[12.5px] font-semibold text-text-1">{pet.name}</div>
          </div>
          <button
            type="button"
            className="icon-btn"
            aria-label="外观设置"
            onClick={() => openSettings('appearance')}
          >
            <Settings size={15} />
          </button>
        </div>
      </div>

      <Dialog
        open={editing !== null}
        onOpenChange={(open) => {
          if (!open) setEditing(null)
        }}
        title="重命名会话"
        description="标题会显示在侧栏与窗口标题上。"
      >
        <div className="field" style={{ marginTop: 12 }}>
          <label className="field-label" htmlFor="session-title">
            会话标题
          </label>
          <input
            id="session-title"
            className="input"
            value={editTitle}
            maxLength={80}
            onChange={(event) => setEditTitle(event.target.value)}
            onKeyDown={(event) => {
              if (event.key === 'Enter') void saveTitle()
            }}
            autoFocus
          />
        </div>
        <div className="dialog-actions">
          <button type="button" className="btn btn-ghost" onClick={() => setEditing(null)}>
            取消
          </button>
          <button type="button" className="btn btn-primary" disabled={busy || !editTitle.trim()} onClick={() => void saveTitle()}>
            保存
          </button>
        </div>
      </Dialog>

      <Dialog
        open={deleting !== null}
        onOpenChange={(open) => {
          if (!open) setDeleting(null)
        }}
        title="删除会话"
        description={`「${deleting?.title ?? ''}」会移入回收站，聊天记录可从 sessions/.deleted 恢复。`}
      >
        <div className="dialog-actions">
          <button type="button" className="btn btn-ghost" onClick={() => setDeleting(null)}>
            取消
          </button>
          <button type="button" className="btn btn-danger" disabled={busy} onClick={() => void confirmDelete()}>
            删除
          </button>
        </div>
      </Dialog>

      <Dialog
        open={renamingWorkspace !== null}
        onOpenChange={(open) => {
          if (!open) setRenamingWorkspace(null)
        }}
        title="重命名工作区"
        description="只修改侧栏显示名称，磁盘目录与已保存的会话不受影响。"
      >
        <div className="field" style={{ marginTop: 12 }}>
          <label className="field-label" htmlFor="workspace-name">
            工作区名称
          </label>
          <input
            id="workspace-name"
            className="input"
            value={workspaceTitle}
            maxLength={40}
            onChange={(event) => setWorkspaceTitle(event.target.value)}
            onKeyDown={(event) => {
              if (event.key === 'Enter') void saveWorkspaceName()
            }}
            autoFocus
          />
        </div>
        <div className="dialog-actions">
          <button type="button" className="btn btn-ghost" onClick={() => setRenamingWorkspace(null)}>
            取消
          </button>
          <button
            type="button"
            className="btn btn-primary"
            disabled={busy || !workspaceTitle.trim()}
            onClick={() => void saveWorkspaceName()}
          >
            保存
          </button>
        </div>
      </Dialog>

      <Dialog
        open={deletingWorkspace !== null}
        onOpenChange={(open) => {
          if (!open) setDeletingWorkspace(null)
        }}
        title="删除工作区"
        description={`「${deletingWorkspace?.name ?? ''}」下的 ${deletingWorkspace?.count ?? 0} 个会话会移入回收站，聊天记录可从 sessions/.deleted 恢复。`}
      >
        <div className="dialog-actions">
          <button type="button" className="btn btn-ghost" onClick={() => setDeletingWorkspace(null)}>
            取消
          </button>
          <button type="button" className="btn btn-danger" disabled={busy} onClick={() => void confirmDeleteWorkspace()}>
            删除
          </button>
        </div>
      </Dialog>
    </aside>
  )
}