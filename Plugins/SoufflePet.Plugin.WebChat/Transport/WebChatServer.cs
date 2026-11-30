// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

using SoufflePet.Plugins.WebChat.History;
namespace SoufflePet.Plugins.WebChat.Transport;

/// <summary>
/// 基于 <see cref="TcpListener" /> 的极简 HTTP/1.1 服务器：每个请求一个连接，响应后关闭。
/// 不用 <see cref="HttpListener" /> 是因为它监听回环以外的地址需要 URL ACL 或管理员权限，
/// 而本插件要在普通权限下支持局域网访问。
/// </summary>
internal sealed class WebChatServer : IAsyncDisposable
{
    private const int MaxHeadBytes = 16 * 1024;
    private const int MaxBodyBytes = 64 * 1024;
    private const int MaxTextLength = 4000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly int _port;
    private readonly IPAddress _bindAddress;
    private readonly string _accessToken;
    private readonly string _html;
    private readonly WebChatHistory _history;
    private readonly Action<string> _onUserMessage;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new();

    private TcpListener? _listener;
    private Task? _acceptLoop;

    public WebChatServer(
        int port,
        IPAddress bindAddress,
        string accessToken,
        string html,
        WebChatHistory history,
        Action<string> onUserMessage,
        ILogger logger)
    {
        _port = port;
        _bindAddress = bindAddress;
        _accessToken = accessToken;
        _html = html;
        _history = history;
        _onUserMessage = onUserMessage;
        _logger = logger;
    }

    /// <summary>启动监听；端口被占用等失败直接抛给调用方处理。</summary>
    public void Start()
    {
        _listener = new TcpListener(_bindAddress, _port);
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token), CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已经释放过
        }

        try
        {
            _listener?.Stop();
        }
        catch (ObjectDisposedException)
        {
            // 已经停止
        }

        if (_acceptLoop is { } loop)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常停止
            }
        }

        _listener = null;
        _acceptLoop = null;
        _cts.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "web-chat 接受连接失败");
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                await using var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, cancellationToken).ConfigureAwait(false);
                if (request is null) return;

                WebChatResponse response;
                try
                {
                    response = HandleRequest(request);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "web-chat 处理请求失败 path={Path}", request.Path);
                    response = Json(500, new { ok = false, error = "internal error" });
                }

                await WriteResponseAsync(stream, response, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 服务器停止
            }
            catch (ObjectDisposedException)
            {
                // 服务器停止
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "web-chat 连接处理失败");
            }
        }
    }

    /// <summary>读到空行为止（请求头结束），再按 Content-Length 读请求体。</summary>
    private static async Task<WebChatRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var head = new List<byte>(256);
        var one = new byte[1];
        while (head.Count < MaxHeadBytes)
        {
            var read = await stream.ReadAsync(one.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            head.Add(one[0]);

            var count = head.Count;
            if (count >= 4
                && head[count - 1] == (byte)'\n'
                && head[count - 2] == (byte)'\r'
                && head[count - 3] == (byte)'\n'
                && head[count - 4] == (byte)'\r')
                break;

            if (count >= 2 && head[count - 1] == (byte)'\n' && head[count - 2] == (byte)'\n')
                break;
        }

        if (head.Count == 0) return null;

        var lines = Encoding.UTF8.GetString(head.ToArray()).Split('\n');
        var requestLine = lines[0].TrimEnd('\r');
        var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;

        var method = parts[0];
        var target = parts[1];
        var queryIndex = target.IndexOf('?');
        var path = queryIndex < 0 ? target : target[..queryIndex];
        var query = queryIndex < 0
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : ParseQuery(target[(queryIndex + 1)..]);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Length == 0) continue;

            var separator = line.IndexOf(':');
            if (separator <= 0) continue;

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            headers[key] = value;
        }

        var body = string.Empty;
        if (headers.TryGetValue("Content-Length", out var lengthText)
            && int.TryParse(lengthText, out var length)
            && length > 0)
        {
            if (length > MaxBodyBytes) throw new InvalidOperationException("请求体过大");

            var buffer = new byte[length];
            var read = 0;
            while (read < length)
            {
                var current = await stream
                    .ReadAsync(buffer.AsMemory(read, length - read), cancellationToken)
                    .ConfigureAwait(false);
                if (current == 0) break;
                read += current;
            }

            body = Encoding.UTF8.GetString(buffer, 0, read);
        }

        return new WebChatRequest(method, path, query, headers, body);
    }

    private static Dictionary<string, string> ParseQuery(string raw)
    {
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            var key = separator < 0 ? pair : pair[..separator];
            var value = separator < 0 ? string.Empty : pair[(separator + 1)..];
            query[Uri.UnescapeDataString(key)] = Uri.UnescapeDataString(value.Replace('+', ' '));
        }

        return query;
    }

    private WebChatResponse HandleRequest(WebChatRequest request)
    {
        if (request.Path is "/" or "/index.html")
        {
            return IsGet(request)
                ? new WebChatResponse(200, "text/html; charset=utf-8", _html)
                : NotFound();
        }

        if (!request.Path.StartsWith("/api", StringComparison.OrdinalIgnoreCase))
            return NotFound();

        if (!IsAuthorized(request))
            return Json(401, new { ok = false, error = "unauthorized" });

        if (IsPost(request) && string.Equals(request.Path, "/api/send", StringComparison.OrdinalIgnoreCase))
            return HandleSend(request);

        if (!IsGet(request)) return NotFound();

        return request.Path.ToLowerInvariant() switch
        {
            "/api/health" => Json(200, new
            {
                ok = true,
                platform = "web-chat",
                conversation = WebChatPlugin.ConversationId
            }),
            "/api/messages" => HandleMessages(request),
            _ => NotFound()
        };
    }

    private WebChatResponse HandleMessages(WebChatRequest request)
    {
        var after = 0L;
        if (request.Query.TryGetValue("after", out var raw) && long.TryParse(raw, out var parsed))
            after = Math.Max(0, parsed);

        var last = _history.LastId;
        // after 比当前最大 id 还大，说明历史被清空过；回退到最近一批，避免网页永远收不到消息
        var messages = after > last
            ? _history.GetRecent(WebChatHistory.MaxMessages)
            : _history.GetSince(after);
        var next = messages.Count > 0 ? messages[^1].Id : last;

        return Json(200, new { ok = true, next, messages });
    }

    private WebChatResponse HandleSend(WebChatRequest request)
    {
        string? text;
        try
        {
            using var document = JsonDocument.Parse(request.Body);
            text = document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("text", out var value)
                   && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return Json(400, new { ok = false, error = "invalid json" });
        }

        text = text?.Trim();
        if (string.IsNullOrEmpty(text)) return Json(400, new { ok = false, error = "text required" });
        if (text.Length > MaxTextLength) return Json(400, new { ok = false, error = "text too long" });

        var message = _history.Add(WebChatHistory.UserRole, text);
        try
        {
            _onUserMessage(text);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "web-chat 转发网页消息失败");
        }

        return Json(200, new { ok = true, id = message.Id });
    }

    private bool IsAuthorized(WebChatRequest request)
        => _accessToken.Length == 0
           || (request.Headers.TryGetValue("X-WebChat-Token", out var token)
               && string.Equals(token, _accessToken, StringComparison.Ordinal));

    private static bool IsGet(WebChatRequest request)
        => string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase);

    private static bool IsPost(WebChatRequest request)
        => string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase);

    private static WebChatResponse NotFound()
        => Json(404, new { ok = false, error = "unknown path" });

    private static WebChatResponse Json(int status, object value)
        => new(status, "application/json; charset=utf-8", JsonSerializer.Serialize(value, JsonOptions));

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        WebChatResponse response,
        CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(response.Body);
        var head = new StringBuilder()
            .Append("HTTP/1.1 ").Append(response.Status).Append(' ').Append(Reason(response.Status)).Append("\r\n")
            .Append("Content-Type: ").Append(response.ContentType).Append("\r\n")
            .Append("Content-Length: ").Append(body.Length).Append("\r\n")
            .Append("Cache-Control: no-store\r\n")
            .Append("X-Content-Type-Options: nosniff\r\n")
            .Append("Connection: close\r\n\r\n")
            .ToString();

        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        400 => "Bad Request",
        401 => "Unauthorized",
        404 => "Not Found",
        _ => "Internal Server Error"
    };
}

/// <summary>解析后的 HTTP 请求。</summary>
internal sealed record WebChatRequest(
    string Method,
    string Path,
    IReadOnlyDictionary<string, string> Query,
    IReadOnlyDictionary<string, string> Headers,
    string Body);

/// <summary>要写回的 HTTP 响应。</summary>
internal readonly record struct WebChatResponse(int Status, string ContentType, string Body);
