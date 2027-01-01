// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using OpenAI;

namespace SoufflePet.Core.Services.Llm;

/// <summary>
/// 对话请求共用的 HTTP 传输：给 OpenAI SDK 挂一个响应改写处理器，修正部分兼容服务端
/// 流式工具调用分片里 <c>"type": ""</c>（空字符串）导致 SDK 反序列化抛异常的问题。
/// </summary>
internal static class OpenAiTransport
{
    private static readonly HttpClient SharedClient = CreateHttpClient();

    /// <summary>构造带统一传输层的请求选项；<paramref name="endpoint" /> 需是已规范化的接口基地址。</summary>
    public static OpenAIClientOptions CreateOptions(string endpoint) => new()
    {
        Endpoint = new Uri(endpoint),
        // 流式回复可能持续很久，放宽默认的 100 秒网络超时
        NetworkTimeout = TimeSpan.FromMinutes(10),
        // 请求头里带上桌宠标识，便于服务端区分调用方（不影响消息体与提示词缓存）
        UserAgentApplicationId = OpenAiEndpoint.ApplicationId,
        Transport = new HttpClientPipelineTransport(SharedClient),
    };

    private static HttpClient CreateHttpClient()
    {
        var handler = new EmptyToolCallTypeFixHandler
        {
            InnerHandler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
            },
        };
        // 超时由 NetworkTimeout 控制，HttpClient 自身不设固定上限，避免长流被提前切断
        return new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }
}

/// <summary>
/// 把响应流里的 <c>"type":""</c> 改写为 <c>"type":"function"</c>。
/// 部分 OpenAI 兼容中转站（聚合网关）在流式工具调用分片里把 type 写成空串，
/// OpenAI SDK 的 ChatToolCallKind 解析器只认 function/custom，会直接抛 ArgumentOutOfRangeException。
/// </summary>
internal sealed class EmptyToolCallTypeFixHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.Content is null) return response;

        var inner = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var content = new StreamContent(new ToolCallTypeRewriteStream(inner));
        foreach (var header in response.Content.Headers)
        {
            // 改写后的长度与编码都变了，交给新内容自己计算
            if (string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)
                || string.Equals(header.Key, "Content-Encoding", StringComparison.OrdinalIgnoreCase))
                continue;
            content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        response.Content = content;
        return response;
    }
}

/// <summary>
/// 按行改写响应流的只读流：SSE 的每条 data 行是独立 JSON 分片，逐行处理即可，
/// 同时保留流式（不整段缓冲）与 UTF-8 跨块解码。
/// </summary>
internal sealed class ToolCallTypeRewriteStream(Stream inner) : Stream
{
    private static readonly Regex EmptyToolType = new("\"type\"\\s*:\\s*\"\"", RegexOptions.Compiled);

    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly char[] _chars = new char[4096];
    private readonly StringBuilder _line = new();
    private readonly MemoryStream _pending = new();
    private readonly byte[] _readBuffer = new byte[4096];
    private int _pendingOffset;
    private bool _innerCompleted;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var available = _pending.Length - _pendingOffset;
            if (available > 0)
            {
                var take = (int)Math.Min(available, buffer.Length);
                _pending.GetBuffer().AsMemory(_pendingOffset, take).CopyTo(buffer);
                _pendingOffset += take;
                if (_pendingOffset == _pending.Length) ResetPending();
                return take;
            }

            if (_innerCompleted) return 0;
            await PumpAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    private async Task PumpAsync(CancellationToken cancellationToken)
    {
        var read = await inner.ReadAsync(_readBuffer, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            _innerCompleted = true;
            var flushed = _decoder.GetChars(_readBuffer, 0, 0, _chars, 0, flush: true);
            if (flushed > 0) _line.Append(_chars, 0, flushed);
            FlushRemainingLine();
            return;
        }

        var decoded = _decoder.GetChars(_readBuffer, 0, read, _chars, 0, flush: false);
        _line.Append(_chars, 0, decoded);

        while (true)
        {
            var newline = IndexOfNewline();
            if (newline < 0) break;
            var segment = _line.ToString(0, newline + 1);
            _line.Remove(0, newline + 1);
            Append(Rewrite(segment));
        }
    }

    private int IndexOfNewline()
    {
        for (var i = 0; i < _line.Length; i++)
        {
            if (_line[i] == '\n') return i;
        }

        return -1;
    }

    private void FlushRemainingLine()
    {
        if (_line.Length == 0) return;
        var segment = _line.ToString();
        _line.Clear();
        Append(Rewrite(segment));
    }

    private static string Rewrite(string segment) =>
        EmptyToolType.Replace(segment, "\"type\":\"function\"");

    private void Append(string text)
    {
        if (text.Length == 0) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        _pending.Write(bytes, 0, bytes.Length);
    }

    private void ResetPending()
    {
        _pending.SetLength(0);
        _pending.Position = 0;
        _pendingOffset = 0;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
