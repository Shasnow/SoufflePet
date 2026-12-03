// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Authentication;
using Serilog;

namespace SoufflePet.Core.Services.Mcp;

/// <summary>
/// OAuth 授权码流程的交互实现：打开系统浏览器访问授权页，用回环 TCP 监听接收回调。
/// <para>监听端口在创建时绑定，SDK 拿到的 redirect_uri 与实际监听始终一致，不存在探测后再抢占的窗口。</para>
/// <para>不依赖 HttpListener（避免 Windows URL ACL 权限问题），直接解析一个最小 HTTP GET。</para>
/// <para>Core 层不能弹窗，提示只能开浏览器 + 写日志。</para>
/// </summary>
internal sealed class McpOAuthCallback : IDisposable
{
    private static readonly ILogger Logger = Log.ForContext(typeof(McpOAuthCallback));

    /// <summary>等待用户在浏览器完成授权的时长。</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    private const int PreferredPort = 33418;

    private readonly TcpListener _listener;

    private McpOAuthCallback(TcpListener listener, Uri redirectUri)
    {
        _listener = listener;
        RedirectUri = redirectUri;
    }

    /// <summary>SDK 使用的回调地址；端口已绑定，不会出现「探测时空闲、回调时被占用」。</summary>
    public Uri RedirectUri { get; }

    /// <summary>预绑定回环端口：优先固定端口以便复用已注册的 client，被占用时退回系统分配。</summary>
    public static McpOAuthCallback Create()
    {
        SocketException? last = null;
        foreach (var port in new[] { PreferredPort, 0 })
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                listener.Start();
                var actual = ((IPEndPoint)listener.LocalEndpoint).Port;
                return new McpOAuthCallback(listener, new Uri($"http://127.0.0.1:{actual}/callback"));
            }
            catch (SocketException ex)
            {
                last = ex;
                try { listener.Stop(); } catch { /* 未启动 */ }
            }
        }

        throw new InvalidOperationException("无法创建 OAuth 回调监听端口", last);
    }

    /// <summary>执行一次授权：打开浏览器并接收回调，返回 code/state/iss；失败或超时返回 null。</summary>
    public async Task<AuthorizationResult?> RunAsync(
        AuthorizationCallbackContext context,
        CancellationToken cancellationToken)
    {
        Logger.Information("MCP OAuth 需要在浏览器完成授权：{Uri}", context.AuthorizationUri);
        TryOpenBrowser(context.AuthorizationUri);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(Timeout);
        try
        {
            using var client = await _listener.AcceptTcpClientAsync(timeoutCts.Token).ConfigureAwait(false);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false,
                bufferSize: 4096, leaveOpen: true);

            // 只关心第一行：GET /callback?code=..&state=..&iss=.. HTTP/1.1
            var requestLine = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
            var query = ParseQuery(requestLine);
            var code = query.GetValueOrDefault("code");
            var state = query.GetValueOrDefault("state");
            var iss = query.GetValueOrDefault("iss");
            var error = query.GetValueOrDefault("error");

            // 写响应失败（如用户很快关掉页面）不影响已经拿到的授权码，单独兜底
            try
            {
                await WriteResponseAsync(stream, code is { Length: > 0 } && string.IsNullOrEmpty(error),
                    timeoutCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                Logger.Debug(ex, "MCP OAuth 回调响应写入失败，继续处理授权码");
            }

            if (!string.IsNullOrEmpty(error))
            {
                Logger.Warning("MCP OAuth 授权被拒绝或失败：error={Error} desc={Description}",
                    error, query.GetValueOrDefault("error_description"));
                return null;
            }

            if (string.IsNullOrEmpty(code))
            {
                Logger.Warning("MCP OAuth 回调缺少 code");
                return null;
            }

            Logger.Information("MCP OAuth 收到授权码，继续交换 token");
            return new AuthorizationResult { Code = code, State = state, Iss = iss };
        }
        catch (OperationCanceledException)
        {
            Logger.Warning("MCP OAuth 授权超时或被取消（{Minutes} 分钟内未完成）", Timeout.TotalMinutes);
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "MCP OAuth 回调处理失败");
            return null;
        }
        finally
        {
            try { _listener.Stop(); } catch { /* 已停止 */ }
        }
    }

    /// <summary>连接结束或授权流程结束后释放监听端口。</summary>
    public void Dispose()
    {
        try { _listener.Stop(); } catch { /* 已停止 */ }
    }

    private static void TryOpenBrowser(Uri? uri)
    {
        if (uri is null) return;
        try
        {
            Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "MCP OAuth 打开浏览器失败，请手动访问 {Uri}", uri);
        }
    }

    /// <summary>从请求行（或裸路径）解析 query 参数并 URL 解码。</summary>
    private static Dictionary<string, string> ParseQuery(string? requestLine)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(requestLine)) return result;

        var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var target = parts.Length >= 2 ? parts[1] : parts[0];
        var mark = target.IndexOf('?');
        if (mark < 0) return result;

        foreach (var pair in target[(mark + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq < 0 ? pair : pair[..eq];
            var value = eq < 0 ? string.Empty : pair[(eq + 1)..];
            result[Uri.UnescapeDataString(key)] = Uri.UnescapeDataString(value.Replace('+', ' '));
        }

        return result;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, bool success, CancellationToken cancellationToken)
    {
        var body = success
            ? "<!doctype html><meta charset=\"utf-8\"><title>SoufflePet</title><p>已收到授权，正在验证，请回到 SoufflePet。</p>"
            : "<!doctype html><meta charset=\"utf-8\"><title>SoufflePet</title><p>授权未完成，请回到 SoufflePet 查看日志。</p>";
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var header = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
    }
}
