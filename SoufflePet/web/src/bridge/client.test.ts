// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { afterEach, describe, expect, it, vi } from 'vitest'
import { BridgeClient } from './client'
import { BridgeError } from './protocol'

/** 只记录发送、从不回答的传输层：用来观察请求是否超时。 */
function silentTransport() {
  return {
    kind: 'native' as const,
    send: () => undefined,
    attach: () => undefined,
    dispose: () => undefined,
  }
}

/** 记录页面发往宿主的请求（用来观察 app.resync）。 */
function recordingTransport() {
  const send = vi.fn()
  return {
    transport: {
      kind: 'native' as const,
      send,
      attach: () => undefined,
      dispose: () => undefined,
    },
    send,
  }
}

/** 绕过 BridgeClient.start() 的握手，直接把宿主信封喂给私有 receive。 */
function receiverOf(bridge: BridgeClient): (input: unknown) => void {
  return (bridge as unknown as { receive: (input: unknown) => void }).receive.bind(bridge)
}

/** 最小可应用的完整快照（用来验证快照的 rev 基线处理，不依赖宿主 DTO 全部字段）。 */
function minimalSnapshot() {
  return {
    protocolVersion: 2,
    window: 'app',
    pet: { name: 'Pet', initial: 'P' },
    theme: {
      mode: 'dark',
      modePreference: 'dark',
      accent: '#7c6cff',
      accentL: 0.6,
      accentC: 0.2,
      accentH: 280,
      followSystem: false,
      backgroundType: 'none',
      backgroundUrl: null,
      backgroundOpacity: 0,
      backgroundBlur: 0,
    },
    usage: {
      inputTokens: 0,
      outputTokens: 0,
      cachedInputTokens: 0,
      conversationCount: 0,
      pokeCount: 0,
      headPatCount: 0,
      runSeconds: 0,
    },
    sessions: [],
    activeSessionId: null,
    chat: null,
    workspaces: [],
  }
}

describe('BridgeClient 的超时', () => {
  afterEach(() => {
    vi.useRealTimers()
  })

  it('默认 30 秒后按 timeout 拒绝，timeoutMs 传 0 则不设超时', async () => {
    vi.useFakeTimers()
    const bridge = new BridgeClient(silentTransport())

    const timedOut = vi.fn()
    const overridden = vi.fn()
    // 无超时的调用（/compact 这类长命令用的就是这个）：一直等宿主的回答
    void bridge
      .invoke('chat.command.execute', {}, 0)
      .catch(() => undefined)
      .then(overridden)
    void bridge
      .invoke('chat.send', {})
      .catch((error) => error)
      .then(timedOut)

    await vi.advanceTimersByTimeAsync(29_000)
    expect(timedOut).not.toHaveBeenCalled()

    await vi.advanceTimersByTimeAsync(2_000)
    expect(timedOut).toHaveBeenCalledOnce()
    const error = timedOut.mock.calls[0][0]
    expect(error).toBeInstanceOf(BridgeError)
    expect((error as BridgeError).code).toBe('timeout')

    // 远超默认超时之后，无超时的调用依然在等（不是被静默 reject）
    await vi.advanceTimersByTimeAsync(10 * 60_000)
    expect(overridden).not.toHaveBeenCalled()

    // 但桥关闭时仍要立刻失败，避免悬挂的 Promise
    bridge.dispose()
    await vi.advanceTimersByTimeAsync(0)
    expect(overridden).toHaveBeenCalledOnce()
  })
})

describe('BridgeClient 的大载荷回包与时序', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.useRealTimers()
  })

  it('event-file 晚到时后续内联事件会等它，按 rev 升序应用而不是丢掉低 rev', async () => {
    const bridge = new BridgeClient(silentTransport())
    const receive = receiverOf(bridge)
    const seen: string[] = []
    bridge.on('test.event', (payload) => seen.push(payload as string))

    let releaseFile!: () => void
    vi.stubGlobal(
      'fetch',
      vi.fn(
        () =>
          new Promise((resolve) => {
            releaseFile = () => resolve({ ok: true, json: async () => 'two' })
          }),
      ),
    )

    receive({ v: 1, type: 'event', name: 'test.event', rev: 1, payload: 'one' })
    receive({ v: 1, type: 'event-file', name: 'test.event', rev: 2, url: '/state?token=a' })
    receive({ v: 1, type: 'event', name: 'test.event', rev: 3, payload: 'three' })

    await Promise.resolve()
    // rev 2 的大载荷还在取，rev 3 必须排队等待，不能被先应用后把 rev 2 当旧事件丢掉
    expect(seen).toEqual(['one'])

    releaseFile()
    await vi.waitFor(() => expect(seen).toEqual(['one', 'two', 'three']))
    bridge.dispose()
  })

  it('两个大载荷乱序取回时仍按 rev 顺序应用', async () => {
    const bridge = new BridgeClient(silentTransport())
    const receive = receiverOf(bridge)
    const seen: string[] = []
    bridge.on('test.event', (payload) => seen.push(payload as string))

    const resolvers = new Map<string, () => void>()
    vi.stubGlobal(
      'fetch',
      vi.fn(
        (url: string) =>
          new Promise((resolve) => {
            resolvers.set(url, () => resolve({ ok: true, json: async () => url }))
          }),
      ),
    )

    receive({ v: 1, type: 'event-file', name: 'test.event', rev: 1, url: '/state?token=1' })
    receive({ v: 1, type: 'event-file', name: 'test.event', rev: 2, url: '/state?token=2' })
    // 后者先回来，也不能越过 rev 1 先应用
    resolvers.get('/state?token=2')!()
    await Promise.resolve()
    expect(seen).toEqual([])

    resolvers.get('/state?token=1')!()
    await vi.waitFor(() => expect(seen).toEqual(['/state?token=1', '/state?token=2']))
    bridge.dispose()
  })

  it('rev 已追平的迟到 snapshot-file 直接丢弃，不再拉取', async () => {
    const bridge = new BridgeClient(silentTransport())
    const receive = receiverOf(bridge)
    const fetchMock = vi.fn()
    vi.stubGlobal('fetch', fetchMock)

    receive({ v: 1, type: 'event', name: 'test.event', rev: 5, payload: 'x' })
    receive({ v: 1, type: 'snapshot-file', rev: 4, url: '/state?token=old' })
    await Promise.resolve()

    expect(fetchMock).not.toHaveBeenCalled()
    bridge.dispose()
  })

  it('大载荷读取失败时不卡住后续事件，并请求重同步', async () => {
    const { transport, send } = recordingTransport()
    const bridge = new BridgeClient(transport)
    const receive = receiverOf(bridge)
    const seen: string[] = []
    bridge.on('test.event', (payload) => seen.push(payload as string))
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve({ ok: false })))

    receive({ v: 1, type: 'event', name: 'test.event', rev: 1, payload: 'one' })
    receive({ v: 1, type: 'event-file', name: 'test.event', rev: 2, url: '/state?token=lost' })
    receive({ v: 1, type: 'event', name: 'test.event', rev: 3, payload: 'three' })

    await vi.waitFor(() => expect(seen).toEqual(['one', 'three']))
    await vi.waitFor(() =>
      expect(send).toHaveBeenCalledWith(expect.objectContaining({ method: 'app.resync' })),
    )
    bridge.dispose()
  })

  it('response-file 会取回结果结算回包，读取失败按 io_error 拒绝', async () => {
    const bridge = new BridgeClient(silentTransport())
    const receive = receiverOf(bridge)
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) =>
        url.includes('good')
          ? Promise.resolve({ ok: true, json: async () => ({ messages: ['big'] }) })
          : Promise.resolve({ ok: false }),
      ),
    )

    const okPromise = bridge.invoke<{ messages: string[] }>('session.open', { sessionId: 's1' })
    receive({ v: 1, id: 1, type: 'response-file', url: '/state?token=good' })
    await expect(okPromise).resolves.toEqual({ messages: ['big'] })

    const failPromise = bridge.invoke('session.open', { sessionId: 's1' })
    receive({ v: 1, id: 2, type: 'response-file', url: '/state?token=bad' })
    await expect(failPromise).rejects.toMatchObject({ code: 'io_error' })
    bridge.dispose()
  })

  it('大回包取回期间到达的 rev 事件等调用方应用回包后再放行', async () => {
    const bridge = new BridgeClient(silentTransport())
    const receive = receiverOf(bridge)
    const seen: string[] = []
    bridge.on('test.event', (payload) => seen.push(payload as string))

    let releaseFetch!: () => void
    vi.stubGlobal(
      'fetch',
      vi.fn(
        () =>
          new Promise((resolve) => {
            releaseFetch = () => resolve({ ok: true, json: async () => ({ messages: ['old'] }) })
          }),
      ),
    )

    const opened = bridge.invoke<{ messages: string[] }>('session.open', { sessionId: 's1' })
    receive({ v: 1, id: 1, type: 'response-file', url: '/state?token=big' })
    // 回包 fetch 期间到达的流式增量：必须先拦住，不能先落进 store
    receive({ v: 1, type: 'event', name: 'test.event', rev: 1, payload: 'during' })
    await Promise.resolve()
    expect(seen).toEqual([])

    releaseFetch()
    await expect(opened).resolves.toEqual({ messages: ['old'] })
    // 回包交给调用方（invoke(...).then 里应用会话快照）之后，事件才在后续宏任务放行
    expect(seen).toEqual([])
    await vi.waitFor(() => expect(seen).toEqual(['during']))
    bridge.dispose()
  })

  it('完整快照视作权威重置：rev 有缺口也不额外触发 app.resync', async () => {
    vi.useFakeTimers()
    const { transport, send } = recordingTransport()
    const bridge = new BridgeClient(transport)
    const receive = receiverOf(bridge)

    // 模拟 mock 首份快照 rev=1025 / 页面重载而宿主 _rev 继续递增
    receive({ v: 1, type: 'snapshot', rev: 1025, data: minimalSnapshot() })
    await vi.advanceTimersByTimeAsync(200)

    expect(send).not.toHaveBeenCalled()
    bridge.dispose()
  })

  it('大载荷读取失败后重同步回来的完整快照不再二次触发重同步', async () => {
    vi.useFakeTimers()
    const { transport, send } = recordingTransport()
    const bridge = new BridgeClient(transport)
    const receive = receiverOf(bridge)
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve({ ok: false })))

    receive({ v: 1, type: 'snapshot', rev: 1, data: minimalSnapshot() })
    receive({ v: 1, type: 'event-file', name: 'test.event', rev: 2, url: '/state?token=lost' })
    await vi.advanceTimersByTimeAsync(120)

    expect(send).toHaveBeenCalledTimes(1)
    expect(send).toHaveBeenCalledWith(expect.objectContaining({ method: 'app.resync' }))

    // resync 回来的完整快照 rev 与失败的那条不连续，也不应再请求一次重同步
    receive({ v: 1, type: 'snapshot', rev: 10, data: minimalSnapshot() })
    await vi.advanceTimersByTimeAsync(200)
    expect(send).toHaveBeenCalledTimes(1)
    bridge.dispose()
  })

  it('大载荷 fetch 挂起时超时按读取失败处理，不永久阻塞后续事件', async () => {
    vi.useFakeTimers()
    const { transport, send } = recordingTransport()
    const bridge = new BridgeClient(transport)
    const receive = receiverOf(bridge)
    const seen: string[] = []
    bridge.on('test.event', (payload) => seen.push(payload as string))
    vi.stubGlobal('fetch', vi.fn(() => new Promise(() => undefined)))

    receive({ v: 1, type: 'event', name: 'test.event', rev: 1, payload: 'one' })
    receive({ v: 1, type: 'event-file', name: 'test.event', rev: 2, url: '/state?token=hang' })
    receive({ v: 1, type: 'event', name: 'test.event', rev: 3, payload: 'three' })

    expect(seen).toEqual(['one'])
    await vi.advanceTimersByTimeAsync(10_000)
    expect(seen).toEqual(['one', 'three'])
    await vi.advanceTimersByTimeAsync(120)
    expect(send).toHaveBeenCalledWith(expect.objectContaining({ method: 'app.resync' }))
    bridge.dispose()
  })

  it('response-file 的 fetch 挂起时超时按 io_error 拒绝', async () => {
    vi.useFakeTimers()
    const bridge = new BridgeClient(silentTransport())
    const receive = receiverOf(bridge)
    vi.stubGlobal('fetch', vi.fn(() => new Promise(() => undefined)))

    const opened = bridge.invoke('session.open', { sessionId: 's1' })
    receive({ v: 1, id: 1, type: 'response-file', url: '/state?token=hang' })
    const settled = opened.then(
      () => 'resolved',
      (error: unknown) => (error as BridgeError).code,
    )

    await vi.advanceTimersByTimeAsync(10_000)
    await expect(settled).resolves.toBe('io_error')
    bridge.dispose()
  })
})
