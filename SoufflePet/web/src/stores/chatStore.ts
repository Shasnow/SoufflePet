// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { create } from 'zustand'
import type {
  ChatMessageDto,
  ChatOp,
  ChatSnapshotDto,
} from '@/bridge/contracts'

/** 纯函数：把一批 op 应用到单个会话快照（可单测，不依赖 React/store）。 */
export function reduceChatOps(session: ChatSnapshotDto, ops: ChatOp[]): ChatSnapshotDto {
  let next = session

  for (const op of ops) {
    switch (op.op) {
      case 'msg:add': {
        if (next.messages.some((message) => message.id === op.msg.id)) break
        next = { ...next, messages: [...next.messages, op.msg] }
        break
      }
      case 'msg:insert': {
        if (next.messages.some((message) => message.id === op.msg.id)) break
        // 历史分页后本地只持有列表后缀，宿主给的绝对下标不适用；
        // 优先按 beforeId 找到插入点（插入到该消息之前），找不到再退回下标并夹到范围内
        const anchor = op.beforeId
          ? next.messages.findIndex((message) => message.id === op.beforeId)
          : -1
        const index = anchor >= 0 ? anchor : Math.max(0, Math.min(next.messages.length, op.index))
        const messages = [...next.messages]
        messages.splice(index, 0, op.msg)
        next = { ...next, messages }
        break
      }
      case 'msg:remove': {
        next = { ...next, messages: next.messages.filter((message) => message.id !== op.id) }
        break
      }
      case 'msg:text': {
        next = {
          ...next,
          messages: next.messages.map((message) =>
            message.id === op.id
              ? {
                  ...message,
                  text: op.mode === 'append' ? message.text + op.text : op.text,
                }
              : message,
          ),
        }
        break
      }
      case 'msg:patch': {
        next = {
          ...next,
          messages: next.messages.map((message) =>
            message.id === op.id ? { ...message, ...op.patch, id: message.id } : message,
          ),
        }
        break
      }
      case 'turn': {
        next = { ...next, generating: op.generating }
        break
      }
      case 'attachments': {
        next = { ...next, attachments: op.attachments }
        break
      }
      case 'approval': {
        next = { ...next, approvalMode: op.mode }
        break
      }
      case 'workspace': {
        // 宿主用 WhenWritingNull，未绑定工作区时 workspace 字段会被省略（undefined），补齐成 null
        next = { ...next, workspace: op.workspace ?? null, workspaces: op.workspaces }
        break
      }
      case 'models': {
        next = { ...next, models: op.models, selectedModelKey: op.selectedModelKey }
        break
      }
      case 'ask': {
        next = { ...next, ask: op.ask }
        break
      }
      case 'usage': {
        next = { ...next, usage: op.usage }
        break
      }
      case 'context': {
        next = { ...next, contextUsage: op.contextUsage }
        break
      }
      case 'session:reset': {
        // 回滚后宿主整段替换状态：不再逐条增删，直接覆盖并清空本地分页状态
        next = {
          ...next,
          messages: op.messages,
          draft: op.draft,
          usage: op.usage,
          contextUsage: op.contextUsage,
          generating: false,
          hasMoreMessages: false,
        }
        break
      }
      default: {
        const exhaustive: never = op
        void exhaustive
        break
      }
    }
  }

  return next
}

/**
 * 宿主 WebJson 用 WhenWritingNull 序列化，值为 null 的字段会被省略，
 * 前端收到的会话里 workspace 可能是 undefined。这里统一补齐为 null，
 * 否则「workspace === null」这类判空在真实宿主下恒为 false。
 */
export function normalizeChatSession(session: ChatSnapshotDto): ChatSnapshotDto {
  if (session.workspace !== undefined) return session
  return { ...session, workspace: null }
}

/**
 * 用宿主快照更新会话时保留此前翻页加载的更早消息。
 * 快照只含最新一页；若本地已有更早的前段且与新一页存在 id 重叠，保留重叠位置之前的部分，
 * 尾部以下发快照为准。没有重叠说明宿主重新载入了会话（消息 id 重建），整体替换避免重复。
 */
export function mergeChatSnapshot(
  current: ChatSnapshotDto | undefined,
  incoming: ChatSnapshotDto,
): ChatSnapshotDto {
  const next = normalizeChatSession(incoming)
  if (!current || current.messages.length === 0 || next.messages.length === 0) return next
  const incomingIds = new Set(next.messages.map((message) => message.id))
  const firstIndex = current.messages.findIndex((message) => incomingIds.has(message.id))
  if (firstIndex <= 0) return next
  return {
    ...next,
    messages: [...current.messages.slice(0, firstIndex), ...next.messages],
    // 保留前段后，是否还有更早内容取决于前段自身
    hasMoreMessages: current.hasMoreMessages ?? false,
  }
}

interface ChatState {
  bySession: Record<string, ChatSnapshotDto>
  /**
   * 消息已释放的会话：切走时清空消息列表，切回时以宿主的 session.open 快照为准。
   * 只保留壳（草稿、附件、待回答提问等轻量状态），避免每个打开过的会话都常驻一份完整消息。
   */
  evicted: Record<string, true>
  activeId: string | null
  setActive: (id: string | null) => void
  setSnapshot: (session: ChatSnapshotDto | null, activeId: string | null) => void
  upsertSnapshot: (session: ChatSnapshotDto) => void
  applyOps: (sessionId: string, ops: ChatOp[]) => void
  /** 把一页更早的历史消息插到最前（按 id 去重），并更新是否还有更早内容。 */
  prependMessages: (sessionId: string, messages: ChatMessageDto[], hasMoreMessages: boolean) => void
  setDraft: (sessionId: string, text: string) => void
  removeSession: (id: string) => void
}

/** 从标记表里去掉某个会话（收到新快照时调用）；本来就没有时返回原对象，避免多余渲染。 */
function clearEvicted(evicted: Record<string, true>, id: string): Record<string, true> {
  if (!evicted[id]) return evicted
  const next = { ...evicted }
  delete next[id]
  return next
}

export const useChatStore = create<ChatState>()((set) => ({
  bySession: {},
  evicted: {},
  activeId: null,
  setActive: (activeId) =>
    set((state) => {
      if (state.activeId === activeId) return { activeId }

      // 切走的会话不再渲染：释放消息正文。草稿 / 附件 / 待回答提问等轻量状态保留，
      // 侧栏的「有待回答提问」判断与后台会话的草稿仍然可用。
      let bySession = state.bySession
      let evicted = state.evicted
      for (const [id, session] of Object.entries(state.bySession)) {
        if (id === activeId || session.messages.length === 0) continue
        if (bySession === state.bySession) {
          bySession = { ...state.bySession }
          evicted = { ...state.evicted }
        }
        bySession[id] = { ...session, messages: [], hasMoreMessages: false }
        evicted[id] = true
      }

      return { activeId, bySession, evicted }
    }),
  setSnapshot: (session, activeId) =>
    set((state) => ({
      activeId,
      bySession: session
        ? {
            ...state.bySession,
            [session.sessionId]: mergeChatSnapshot(state.bySession[session.sessionId], session),
          }
        : state.bySession,
      evicted: session ? clearEvicted(state.evicted, session.sessionId) : state.evicted,
    })),
  upsertSnapshot: (session) =>
    set((state) => ({
      bySession: {
        ...state.bySession,
        [session.sessionId]: mergeChatSnapshot(state.bySession[session.sessionId], session),
      },
      evicted: clearEvicted(state.evicted, session.sessionId),
    })),
  applyOps: (sessionId, ops) =>
    set((state) => {
      const current = state.bySession[sessionId]
      if (!current) return state

      const applied = reduceChatOps(current, ops)
      // 消息已释放的会话只同步轻量状态（提问、附件、生成中、草稿等），消息增量直接丢弃：
      // 切回时会重新取快照，没必要让后台会话再把消息堆起来
      if (!state.evicted[sessionId]) {
        return { bySession: { ...state.bySession, [sessionId]: applied } }
      }

      return {
        bySession: {
          ...state.bySession,
          [sessionId]: { ...applied, messages: [], hasMoreMessages: false },
        },
      }
    }),
  prependMessages: (sessionId, messages, hasMoreMessages) =>
    set((state) => {
      const current = state.bySession[sessionId]
      if (!current || state.evicted[sessionId]) return state
      const known = new Set(current.messages.map((message) => message.id))
      const older = messages.filter((message) => !known.has(message.id))
      return {
        bySession: {
          ...state.bySession,
          [sessionId]: {
            ...current,
            messages: [...older, ...current.messages],
            hasMoreMessages,
          },
        },
      }
    }),
  setDraft: (sessionId, text) =>
    set((state) => {
      const current = state.bySession[sessionId]
      if (!current) return state
      return {
        bySession: {
          ...state.bySession,
          [sessionId]: { ...current, draft: text },
        },
      }
    }),
  removeSession: (id) =>
    set((state) => {
      const bySession = { ...state.bySession }
      delete bySession[id]
      return { bySession, evicted: clearEvicted(state.evicted, id) }
    }),
}))

export function useActiveChat(): ChatSnapshotDto | null {
  return useChatStore((state) => (state.activeId ? state.bySession[state.activeId] ?? null : null))
}

export function messageById(messages: ChatMessageDto[], id: string): ChatMessageDto | undefined {
  return messages.find((message) => message.id === id)
}