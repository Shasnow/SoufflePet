// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import type { AppSnapshotDto, ChatMessageDto, ChatOp, PluginUiSlotDto, ThemeDto } from './contracts'
import type {
  RequestEnvelope,
  ResponseErrorEnvelope,
  ResponseFileEnvelope,
  ResponseOkEnvelope,
} from './protocol'
import { BridgeError, makeRequest, parseIncoming } from './protocol'
import { createMockHost, mockModeFromUrl, mockScenarioFromUrl } from './mock-host'
import { useAppStore } from '@/stores/appStore'
import { useChatStore } from '@/stores/chatStore'
import { useSessionStore } from '@/stores/sessionStore'
import { useThemeStore } from '@/stores/themeStore'
import { useToastStore } from '@/stores/toastStore'
import { useUiStore } from '@/stores/uiStore'
import { navigate, parseHash } from '@/app/router'

declare global {
  interface Window {
    invokeCSharpAction?: (payload: string) => void
    __bridge?: {
      receive?: (payload: unknown) => void
      [key: string]: unknown
    }
  }
}

interface Transport {
  readonly kind: 'native' | 'mock'
  send: (envelope: RequestEnvelope) => void
  attach: (receiver: (data: unknown) => void) => void
  dispose: () => void
}

class NativeTransport implements Transport {
  readonly kind = 'native' as const
  private receiver: ((data: unknown) => void) | null = null

  send(envelope: RequestEnvelope): void {
    if (typeof window.invokeCSharpAction !== 'function') {
      throw new BridgeError('bridge_unavailable', '宿主桥未注入 invokeCSharpAction')
    }
    window.invokeCSharpAction(JSON.stringify(envelope))
  }

  attach(receiver: (data: unknown) => void): void {
    this.receiver = receiver
    window.__bridge = {
      ...(window.__bridge ?? {}),
      receive: (payload: unknown) => this.receiver?.(payload),
    }
  }

  dispose(): void {
    if (window.__bridge) delete window.__bridge.receive
  }
}

class MockTransport implements Transport {
  readonly kind = 'mock' as const
  private receiver: ((data: unknown) => void) | null = null
  private readonly host = createMockHost({ scenario: mockScenarioFromUrl(), ...mockModeFromUrl() })

  send(envelope: RequestEnvelope): void {
    // mock 与真实宿主一样走一次 JSON 序列化，避免 mock 内部对象与 store 共享引用
    // （否则流式增量既被原地 mutate 又被 op 追加，会重复一段文本）。
    this.host.send(envelope, (data) => this.receiver?.(JSON.parse(JSON.stringify(data))))
  }

  attach(receiver: (data: unknown) => void): void {
    this.receiver = receiver
  }

  dispose(): void {
    this.host.dispose()
  }
}

type EventHandler = (payload: unknown) => void

/**
 * 大载荷 fetch（/state）的等待上限：本地通道正常在毫秒级返回；超时按读取失败处理，
 * 避免挂起的 fetch 让在途 rev 永不释放、或让 response-file 的回包无限等待。
 */
const LARGE_PAYLOAD_TIMEOUT_MS = 10_000

export class BridgeClient {
  private transport: Transport
  private readonly pending = new Map<
    number,
    {
      resolve: (value: unknown) => void
      reject: (error: Error) => void
      /** 超时定时器；无超时的调用（timeoutMs <= 0）为 null。 */
      timer: number | null
    }
  >()
  private nextId = 1
  private lastRev = 0
  private resyncTimer: number | null = null
  /** 仍在 fetch 中的大载荷 rev → 是否为完整快照（snapshot-file）。 */
  private readonly inFlightFiles = new Map<number, boolean>()
  /**
   * 带 rev 的快照与事件按 rev 升序排队应用：低 rev 的大载荷还在取时，后续内联事件必须等它，
   * 否则高 rev 先到会把随后取回的旧 rev 当过期事件丢掉，或让迟到的旧快照盖掉新状态。
   * reset 项是完整快照（权威状态），取代 rev 更早的一切排队项，也不因 rev 缺口请求重同步。
   */
  private revQueue: Array<{ rev: number; apply: () => void; reset: boolean }> = []
  /** 正在异步取回的大回包数量：期间带 rev 的事件/快照先排队，等回包交给调用方后再应用。 */
  private pendingResponseFiles = 0
  private revReleaseTimer: number | null = null
  private readonly handlers = new Map<string, Set<EventHandler>>()
  private firstSnapshotDone = false
  private snapshotWaiter: ((ok: boolean) => void) | null = null
  private disposed = false

  readonly isMock: boolean

  constructor(transport: Transport) {
    this.transport = transport
    this.isMock = transport.kind === 'mock'
  }

  async start(): Promise<boolean> {
    this.transport.attach((data) => this.receive(data))

    const arrived = new Promise<boolean>((resolve) => {
      this.snapshotWaiter = resolve
      window.setTimeout(() => {
        if (this.snapshotWaiter === resolve) {
          this.snapshotWaiter = null
          resolve(false)
        }
      }, 10_000)
    })

    this.transport.send(
      makeRequest(this.nextId++, 'hello', {
        protocolVersion: 2,
        route: window.location.hash || undefined,
      }),
    )

    const ok = await arrived
    if (!ok) {
      useAppStore.getState().setBridgeError('宿主桥未响应 hello（10 秒超时）')
    }
    return ok
  }

  /**
   * 发一条 RPC。<paramref name="timeoutMs" /> 是等待上限，<c>&lt;= 0</c> 表示不设超时：
   * 有的调用本身没有固定时长（`/compact` 要把整段历史总结一遍，宿主侧也不设超时），
   * 给它套默认 30 秒只会误报「超时」——界面还会因此不清空输入框，而宿主其实已经做完了。
   * 这类调用的取消归宿主自己的流程（如 `/stop`），不靠前端超时。
   */
  invoke<T>(method: string, params?: unknown, timeoutMs = 30_000): Promise<T> {
    if (this.disposed) {
      return Promise.reject(new BridgeError('bridge_unavailable', '桥已关闭'))
    }

    const id = this.nextId++
    return new Promise<T>((resolve, reject) => {
      const timer =
        timeoutMs > 0
          ? window.setTimeout(() => {
              this.pending.delete(id)
              reject(new BridgeError('timeout', `调用 ${method} 超时（${timeoutMs} ms）`))
            }, timeoutMs)
          : null

      this.pending.set(id, {
        resolve: (value) => resolve(value as T),
        reject,
        timer,
      })

      try {
        this.transport.send(makeRequest(id, method, params))
      } catch (error) {
        if (timer !== null) window.clearTimeout(timer)
        this.pending.delete(id)
        reject(error instanceof Error ? error : new Error(String(error)))
      }
    })
  }

  on(name: string, handler: EventHandler): () => void {
    if (!this.handlers.has(name)) this.handlers.set(name, new Set())
    this.handlers.get(name)!.add(handler)
    return () => this.handlers.get(name)?.delete(handler)
  }

  private emit(name: string, payload: unknown): void {
    for (const handler of this.handlers.get(name) ?? []) {
      try {
        handler(payload)
      } catch (error) {
        console.error(`bridge handler ${name} failed`, error)
      }
    }
  }

  private receive(input: unknown): void {
    if (this.disposed) return
    let value = input
    if (typeof input === 'string') {
      try {
        value = JSON.parse(input)
      } catch {
        console.warn('bridge: invalid JSON from host')
        return
      }
    }

    const envelope = parseIncoming(value)
    if (!envelope) {
      console.warn('bridge: unknown envelope', value)
      return
    }

    if ('type' in envelope && envelope.type === 'response-file') {
      this.receiveResponseFile(envelope)
      return
    }

    if ('id' in envelope) {
      this.settle(envelope as ResponseOkEnvelope | ResponseErrorEnvelope)
      return
    }

    if (envelope.type === 'snapshot') {
      this.queueRev(envelope.rev, () => this.applySnapshot(envelope.data), true)
      return
    }

    if (envelope.type === 'snapshot-file') {
      this.receiveFileRev(
        envelope.rev,
        envelope.url,
        (data) => this.applySnapshot(data as AppSnapshotDto),
        true,
      )
      return
    }

    if (envelope.type === 'event-file') {
      this.receiveFileRev(envelope.rev, envelope.url, (data) => this.dispatchEvent(envelope.name, data), false)
      return
    }

    if (envelope.type === 'event') {
      const rev = envelope.rev ?? this.payloadRev(envelope.payload)
      if (rev === null) {
        this.dispatchEvent(envelope.name, envelope.payload)
      } else {
        this.queueRev(rev, () => this.dispatchEvent(envelope.name, envelope.payload), false)
      }
    }
  }

  /** 大回包：结果已由宿主写入 /state，取回后按普通回包结算；取不到或超时按 io_error 拒绝。 */
  private receiveResponseFile(envelope: ResponseFileEnvelope): void {
    const pending = this.pending.get(envelope.id)
    if (!pending) return

    // 回包已经到达，停掉 invoke 超时计时；大载荷读取由 loadJson 自身的超时兜底
    if (pending.timer !== null) {
      window.clearTimeout(pending.timer)
      pending.timer = null
    }

    // 取回期间先拦住带 rev 的事件与快照：它们都是回包结果生成之后宿主才发出的，
    // 必须等调用方先应用回包（如 session.open 的会话快照），再按序应用这些增量，
    // 否则较早构建的回包会覆盖已经落地的流式 chat.ops，而 lastRev 已推进、不会触发重同步。
    this.pendingResponseFiles += 1
    void this.loadJson(envelope.url).then((data) => {
      this.pendingResponseFiles -= 1
      if (this.disposed) return
      if (data === undefined) {
        const error: ResponseErrorEnvelope = {
          v: 1,
          id: envelope.id,
          ok: false,
          error: { code: 'io_error', message: '读取宿主回包载荷失败' },
        }
        this.settle(error)
      } else {
        const ok: ResponseOkEnvelope = { v: 1, id: envelope.id, ok: true, result: data }
        this.settle(ok)
      }
      this.scheduleRevRelease()
    })
  }

  /** 大载荷信封：先按 rev 登记在途，取回后进入按序队列；读取失败则按需请求重同步。 */
  private receiveFileRev(rev: number, url: string, apply: (data: unknown) => void, reset: boolean): void {
    if (rev <= this.lastRev) return
    this.inFlightFiles.set(rev, reset)
    void this.loadJson(url).then((data) => {
      this.inFlightFiles.delete(rev)
      if (this.disposed) return
      if (data === undefined) {
        // 已被更新的状态取代的失败无需重同步；否则（含 snapshot-file 自身失败）请求整份重同步
        if (rev > this.lastRev && !this.hasInFlightResetAtOrAbove(rev)) this.scheduleResync()
        this.flushRev()
        return
      }
      this.queueRev(rev, () => apply(data), reset)
    })
  }

  /** 所有带 rev 的快照与事件都经这里按升序应用；reset 表示完整快照。 */
  private queueRev(rev: number, apply: () => void, reset: boolean): void {
    if (rev <= this.lastRev) return
    if (reset) {
      // 完整快照取代 rev 更早的一切排队项
      this.revQueue = this.revQueue.filter((item) => item.rev > rev)
    }
    this.revQueue.push({ rev, apply, reset })
    this.revQueue.sort((a, b) => a.rev - b.rev)
    this.flushRev()
  }

  private flushRev(): void {
    // 大回包取回期间先不放行 rev 事件：等回包 settle 后的宏任务里再排空
    if (this.pendingResponseFiles > 0) return

    while (this.revQueue.length > 0) {
      const head = this.revQueue[0]
      if (head.rev <= this.lastRev) {
        this.revQueue.shift()
        continue
      }
      if (head.reset) {
        // 完整快照是权威状态：以它为新基线，不因缺口请求重同步，也不等待更早的在途大载荷
        this.revQueue.shift()
        this.revQueue = this.revQueue.filter((item) => item.rev > head.rev)
        for (const pendingRev of [...this.inFlightFiles.keys()]) {
          if (pendingRev <= head.rev) this.inFlightFiles.delete(pendingRev)
        }
        this.cancelResync()
        this.lastRev = head.rev
        head.apply()
        continue
      }
      if (head.rev > this.lastRev + 1) {
        // 缺口里还有大载荷在取（含尚未落地的完整快照）：等它到达，既不能丢弃低 rev，也不能让高 rev 先改状态
        if (this.hasInFlightBetween(this.lastRev, head.rev) || this.hasInFlightReset()) return
        // 确实丢了 rev（大载荷读取失败或页面丢帧）：沿用原有策略，先应用并请求整份重同步
        this.scheduleResync()
      }
      this.revQueue.shift()
      this.lastRev = head.rev
      head.apply()
    }
  }

  private hasInFlightBetween(after: number, before: number): boolean {
    for (const rev of this.inFlightFiles.keys()) {
      if (rev > after && rev < before) return true
    }
    return false
  }

  private hasInFlightReset(): boolean {
    for (const reset of this.inFlightFiles.values()) {
      if (reset) return true
    }
    return false
  }

  private hasInFlightResetAtOrAbove(rev: number): boolean {
    for (const [pendingRev, reset] of this.inFlightFiles) {
      if (reset && pendingRev >= rev) return true
    }
    return false
  }

  /**
   * 大回包 settle 后稍后放行期间排队的 rev 事件：放到宏任务里，
   * 保证调用方 invoke(...).then(...) 里的状态应用（如 session.open 写回会话快照）先跑完。
   */
  private scheduleRevRelease(): void {
    if (this.revReleaseTimer !== null) return
    this.revReleaseTimer = window.setTimeout(() => {
      this.revReleaseTimer = null
      this.flushRev()
    }, 0)
  }

  private settle(envelope: ResponseOkEnvelope | ResponseErrorEnvelope): void {
    const pending = this.pending.get(envelope.id)
    if (!pending) return
    this.pending.delete(envelope.id)
    if (pending.timer !== null) window.clearTimeout(pending.timer)

    if (envelope.ok) {
      pending.resolve(envelope.result)
    } else {
      pending.reject(
        new BridgeError(
          envelope.error.code as BridgeError['code'],
          envelope.error.message,
          envelope.error.details,
        ),
      )
    }
  }

  private payloadRev(payload: unknown): number | null {
    if (typeof payload !== 'object' || payload === null) return null
    const rev = (payload as Record<string, unknown>).rev
    return typeof rev === 'number' ? rev : null
  }

  private dispatchEvent(name: string, payload: unknown): void {
    switch (name) {
      case 'chat.ops': {
        const data = payload as { sessionId?: string; ops?: ChatOp[] }
        if (data.sessionId && Array.isArray(data.ops)) {
          useChatStore.getState().applyOps(data.sessionId, data.ops)
          for (const op of data.ops) {
            // 工作区列表是全宿主共享的，切换/重命名/删除后同步给侧栏，空的也要保留
            if (op.op === 'workspace') useAppStore.getState().setWorkspaces(op.workspaces ?? [])
            // 生成状态只在 turn 增量里推送，避免宿主在会话锁内序列化整张会话列表
            if (op.op === 'turn') useSessionStore.getState().setGenerating(data.sessionId, op.generating)
          }
        }
        break
      }
      case 'session.updated': {
        const data = payload as {
          sessions: Parameters<ReturnType<typeof useSessionStore.getState>['setUpdated']>[0]
          activeId: string | null
        }
        useSessionStore.getState().setUpdated(data.sessions, data.activeId)
        break
      }
      case 'host.theme': {
        useThemeStore.getState().setTheme(payload as ThemeDto)
        break
      }
      case 'window.state': {
        const data = payload as { visible?: boolean; maximized?: boolean; alwaysOnTop?: boolean }
        useUiStore.getState().setWindowState(data)
        break
      }
      case 'toast': {
        useToastStore.getState().push(payload as { level: 'info' | 'success' | 'error'; text: string })
        break
      }
      case 'plugin.ui': {
        const data = payload as { slots?: PluginUiSlotDto[] }
        useAppStore.getState().setPluginUiSlots(data.slots ?? [])
        break
      }
      case 'nav.goto': {
        const route = (payload as { route?: string }).route
        if (route) navigate(parseHash(route))
        break
      }
      case 'host.log': {
        const data = payload as { level?: string; msg?: string }
        console[data.level === 'error' ? 'error' : 'log'](`[host] ${data.msg ?? ''}`)
        break
      }
      default:
        break
    }

    this.emit(name, payload)
  }

  private applySnapshot(data: AppSnapshotDto): void {
    const app = useAppStore.getState()
    app.setPet(data.pet)
    app.setUsage(data.usage)
    app.setWorkspaces(data.workspaces ?? [])
    app.setPluginUiSlots(data.pluginUiSlots ?? [])
    app.setReady(true)
    app.setBridgeError(null)

    useSessionStore.getState().setSnapshot(data.sessions, data.activeSessionId)
    useThemeStore.getState().setTheme(data.theme)

    const chat = useChatStore.getState()
    chat.setActive(data.activeSessionId)
    chat.setSnapshot(data.chat, data.activeSessionId)

    if (!this.firstSnapshotDone) {
      this.firstSnapshotDone = true
      const current = parseHash(window.location.hash)
      if (current.kind === 'chat' && !current.sessionId && data.activeSessionId) {
        navigate({ kind: 'chat', sessionId: data.activeSessionId }, true)
      } else if (!window.location.hash && data.route) {
        navigate(parseHash(data.route), true)
      }
    }

    const waiter = this.snapshotWaiter
    if (waiter) {
      this.snapshotWaiter = null
      waiter(true)
    }
  }

  private scheduleResync(): void {
    if (this.resyncTimer !== null) return
    this.resyncTimer = window.setTimeout(() => {
      this.resyncTimer = null
      this.transport.send(makeRequest(this.nextId++, 'app.resync', {}))
    }, 120)
  }

  private cancelResync(): void {
    if (this.resyncTimer === null) return
    window.clearTimeout(this.resyncTimer)
    this.resyncTimer = null
  }

  private async loadJson(url: string): Promise<unknown> {
    const controller = new AbortController()
    let timer = 0
    const timeout = new Promise<never>((_, reject) => {
      timer = window.setTimeout(() => {
        controller.abort()
        reject(new Error(`读取大载荷超时（${LARGE_PAYLOAD_TIMEOUT_MS} ms）`))
      }, LARGE_PAYLOAD_TIMEOUT_MS)
    })
    try {
      const response = await Promise.race([
        fetch(url, { cache: 'no-store', signal: controller.signal }),
        timeout,
      ])
      if (!response.ok) return undefined
      return await Promise.race([response.json(), timeout])
    } catch (error) {
      console.warn('bridge: load state file failed', error)
      return undefined
    } finally {
      window.clearTimeout(timer)
    }
  }

  dispose(): void {
    this.disposed = true
    this.transport.dispose()
    this.revQueue = []
    this.inFlightFiles.clear()
    this.cancelResync()
    if (this.revReleaseTimer !== null) {
      window.clearTimeout(this.revReleaseTimer)
      this.revReleaseTimer = null
    }
    for (const pending of this.pending.values()) {
      if (pending.timer !== null) window.clearTimeout(pending.timer)
      pending.reject(new BridgeError('bridge_unavailable', '桥已关闭'))
    }
    this.pending.clear()
  }
}

let bridge: BridgeClient | null = null
let starting: Promise<BridgeClient | null> | null = null

export function getBridge(): BridgeClient | null {
  return bridge
}

export function invoke<T>(method: string, params?: unknown, timeoutMs?: number): Promise<T> {
  if (!bridge) {
    return Promise.reject(new BridgeError('bridge_unavailable', '宿主桥尚未连接'))
  }
  return bridge.invoke<T>(method, params, timeoutMs)
}

export async function startBridge(): Promise<BridgeClient | null> {
  if (bridge) return bridge
  if (starting) return starting

  starting = (async () => {
    const forceMock = new URLSearchParams(window.location.search).get('mock') === '1'
    const hasNative = typeof window.invokeCSharpAction === 'function'
    const useMock = forceMock || !hasNative

    if (useMock && !import.meta.env.DEV && !forceMock) {
      useAppStore.getState().setBridgeError('无法连接宿主桥（invokeCSharpAction 未注入）')
      return null
    }

    bridge = new BridgeClient(useMock ? new MockTransport() : new NativeTransport())
    const ok = await bridge.start()
    if (!ok && useMock) {
      useAppStore.getState().setBridgeError('mock 宿主没有返回快照')
    }
    return bridge
  })()

  try {
    return await starting
  } finally {
    starting = null
  }
}

export type { ChatMessageDto }