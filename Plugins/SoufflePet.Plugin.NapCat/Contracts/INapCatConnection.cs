// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoufflePet.Plugins.NapCat.Contracts;

/// <summary>
/// NapCat 正向 WebSocket 传输契约。除本接口的实现外，其它模块不接触 <c>ClientWebSocket</c>，
/// 连接状态与 action 应答细节全部封装在传输层内部。
/// </summary>
internal interface INapCatConnection
{
    /// <summary>WebSocket 连上（含重连）后触发；处理方应自行放到后台任务里，别阻塞接收循环。</summary>
    event Action? Connected;

    /// <summary>连接关闭时取消后台下载、action 等待等操作。</summary>
    CancellationToken ShutdownToken { get; }

    /// <summary>当前是否处于可发送状态（WebSocket 已连接）。</summary>
    bool IsConnected { get; }

    /// <summary>启动连接循环（连上后持续接收事件，断开或异常时等待一段时间再重连）。</summary>
    void Start(Uri uri);

    /// <summary>停止连接、取消所有等待中的 action，并释放连接资源。</summary>
    Task ShutdownAsync();

    /// <summary>发送一条 OneBot action，并等待带相同 echo 的响应；返回整个响应（含 data）。</summary>
    Task<JsonElement> SendActionAsync(
        string action,
        Dictionary<string, object?> parameters,
        CancellationToken cancellationToken = default);
}
