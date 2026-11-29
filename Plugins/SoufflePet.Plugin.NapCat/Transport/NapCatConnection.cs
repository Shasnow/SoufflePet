// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.NapCat.Contracts;

namespace SoufflePet.Plugins.NapCat.Transport;

/// <summary>NapCat 正向 WebSocket 连接：维持重连、接收事件、发送 OneBot action 并等待响应。</summary>
internal sealed class NapCatConnection : INapCatConnection
{
    /// <summary>发送 action 后等待 NapCat 响应的超时。</summary>
    private static readonly TimeSpan ActionTimeout = TimeSpan.FromSeconds(10);

    /// <summary>断线后的重连间隔。</summary>
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);

    /// <summary>单条 WebSocket 消息的长度上限，防止异常数据无限占用内存。</summary>
    private const int MaxPayloadBytes = 8 * 1024 * 1024;

    private readonly ILogger _logger;
    private readonly string _accessToken;
    private readonly Action<JsonElement> _onEvent;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly Lock _sync = new();
    private readonly Dictionary<string, TaskCompletionSource<JsonElement>> _pending = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();

    private ClientWebSocket? _socket;
    private Task? _pump;

    public NapCatConnection(ILogger logger, string accessToken, Action<JsonElement> onEvent)
    {
        _logger = logger;
        _accessToken = accessToken;
        _onEvent = onEvent;
    }

    /// <summary>连接关闭时取消后台下载、action 等待等操作。</summary>
    public CancellationToken ShutdownToken => _cts.Token;

    /// <summary>WebSocket 连上（含重连）后触发；处理方应自行放到后台任务里，别阻塞接收循环。</summary>
    public event Action? Connected;

    /// <summary>当前是否处于可发送状态；未连接或已断开时为 false。</summary>
    public bool IsConnected
    {
        get
        {
            lock (_sync) return _socket is { State: WebSocketState.Open };
        }
    }

    /// <summary>当前 WebSocket；仅供本类内部使用，不向其它模块暴露。</summary>
    private ClientWebSocket? Socket
    {
        get
        {
            lock (_sync) return _socket;
        }
    }

    /// <summary>启动连接循环（连上后持续接收事件，断开或异常时等待一段时间再重连）。</summary>
    public void Start(Uri uri)
        => _pump = Task.Run(() => RunAsync(uri, _cts.Token), CancellationToken.None);

    /// <summary>停止连接、取消所有等待中的 action，并释放连接资源。</summary>
    public async Task ShutdownAsync()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放过，忽略
        }

        var socket = Socket;
        if (socket is { State: WebSocketState.Open })
        {
            using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "shutdown", closeTimeout.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "关闭 NapCat WebSocket 时出错");
            }
        }

        if (_pump is { } pump)
        {
            try
            {
                await pump.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "等待 NapCat 连接循环退出时超时");
            }
        }

        List<TaskCompletionSource<JsonElement>> pending;
        lock (_sync)
        {
            pending = [.. _pending.Values];
            _pending.Clear();
        }

        foreach (var completion in pending) completion.TrySetCanceled();

        _cts.Dispose();
        try
        {
            _sendGate.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // 已有发送操作释放过，忽略
        }
    }

    /// <summary>连接循环：连上后持续接收事件，断开或异常时等待一段时间再重连。</summary>
    private async Task RunAsync(Uri uri, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            ClientWebSocket? socket = null;
            try
            {
                socket = new ClientWebSocket();
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                if (!string.IsNullOrWhiteSpace(_accessToken))
                    socket.Options.SetRequestHeader("Authorization", $"Bearer {_accessToken}");

                await socket.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
                lock (_sync) _socket = socket;
                _logger.LogInformation("NapCat WebSocket 已连接：{Url}", uri);

                // 通知插件补拉断线期间的消息；处理方内部再起后台任务，避免阻塞接收
                try
                {
                    Connected?.Invoke();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "处理 NapCat 连接建立事件失败");
                }

                await PumpAsync(socket, cancellationToken).ConfigureAwait(false);
                _logger.LogWarning("NapCat WebSocket 已断开");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "NapCat WebSocket 连接异常");
            }
            finally
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_socket, socket)) _socket = null;
                }

                socket?.Dispose();
            }

            try
            {
                await Task.Delay(ReconnectDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>读取 WebSocket 帧：把分片拼成完整 JSON，再分派给事件或 action 响应。</summary>
    private async Task PumpAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var payload = new MemoryStream();

        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken)
                .ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                _logger.LogInformation(
                    "NapCat 关闭了连接：{Status} {Reason}",
                    result.CloseStatus,
                    result.CloseStatusDescription);
                return;
            }

            payload.Write(buffer, 0, result.Count);
            if (payload.Length > MaxPayloadBytes)
            {
                _logger.LogWarning("NapCat 推送的单条数据超过 {Size} 字节，已丢弃", MaxPayloadBytes);
                payload.SetLength(0);
                continue;
            }

            if (!result.EndOfMessage) continue;

            var json = Encoding.UTF8.GetString(payload.GetBuffer(), 0, (int)payload.Length);
            payload.SetLength(0);
            HandlePayload(json);
        }
    }

    private void HandlePayload(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            // 先看 echo：这是本插件发出的 action 的响应
            if (root.TryGetProperty("echo", out var echo) && echo.ValueKind == JsonValueKind.String)
            {
                CompletePending(echo.GetString()!, root);
                return;
            }

            // 事件（消息、加群申请等）交给插件同步分派；需要等待 action 响应的处理由插件放到后台任务
            _onEvent(root);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "解析 NapCat 推送内容失败");
        }
    }

    private void CompletePending(string echo, JsonElement response)
    {
        TaskCompletionSource<JsonElement>? completion;
        lock (_sync)
        {
            if (!_pending.TryGetValue(echo, out completion) || completion is null) return;
        }

        completion.TrySetResult(response.Clone());
    }

    /// <summary>发送一条 OneBot action，并等待带相同 echo 的响应；返回整个响应（含 data）。</summary>
    public Task<JsonElement> SendActionAsync(
        string action,
        Dictionary<string, object?> parameters,
        CancellationToken cancellationToken = default)
    {
        var socket = Socket;
        if (socket is not { State: WebSocketState.Open })
            throw new InvalidOperationException("NapCat WebSocket 未连接。");

        return SendActionAsync(socket, action, parameters, cancellationToken);
    }

    /// <summary>在指定连接上发送 action；调用方需保证 socket 处于打开状态。</summary>
    private async Task<JsonElement> SendActionAsync(
        ClientWebSocket socket,
        string action,
        Dictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var echo = Guid.NewGuid().ToString("N");
        var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["action"] = action,
            ["params"] = parameters,
            ["echo"] = echo,
        });

        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync) _pending[echo] = completion;

        // ClientWebSocket 不支持并发发送，所有 action（发送消息、查询历史、反查引用、群管理）统一排队
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken);
        timeout.CancelAfter(ActionTimeout);

        await _sendGate.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            var bytes = Encoding.UTF8.GetBytes(payload);
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, timeout.Token)
                .ConfigureAwait(false);

            var response = await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);

            var retcode = PluginJson.GetInt64(response, "retcode");
            if (retcode == 0) return response;

            var reason = PluginJson.GetString(response, "message")
                         ?? PluginJson.GetString(response, "wording")
                         ?? "未知错误";
            throw new InvalidOperationException($"NapCat 返回错误（retcode {retcode}）：{reason}");
        }
        finally
        {
            _sendGate.Release();
            lock (_sync) _pending.Remove(echo);
        }
    }
}
