// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.NapCat.Common;
using SoufflePet.Plugins.NapCat.Configuration;
using SoufflePet.Plugins.NapCat.Contracts;
using SoufflePet.Plugins.NapCat.Messaging;

namespace SoufflePet.Plugins.NapCat.Support;

/// <summary>缓存反查到的引用摘要，供读取远端历史时直接复用。</summary>
internal sealed class NapCatQuoteTracker
{
    /// <summary>引用消息里展示的被引用正文最大字数（方括号占位符不计入，见 <see cref="Summarize" />）。</summary>
    private const int QuotedSummaryLength = 60;

    /// <summary>缓存的反查引用摘要条数上限。</summary>
    private const int MaxQuotes = 200;

    private readonly ILogger _logger;
    private readonly INapCatConnection _connection;
    private readonly NapCatAttachmentDownloader _downloader;
    private readonly NapCatConfig _config;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, string> _quotes = new(StringComparer.Ordinal);
    private readonly Queue<string> _quoteOrder = new();

    public NapCatQuoteTracker(
        ILogger logger,
        INapCatConnection connection,
        NapCatAttachmentDownloader downloader,
        NapCatConfig config)
    {
        _logger = logger;
        _connection = connection;
        _downloader = downloader;
        _config = config;
    }

    /// <summary>
    /// 用 get_msg 取回被引用消息的发送者与正文摘要；取不到时返回 null。
    /// 引用的是图片 / 文件时会把附件下载到本地缓存，摘要里带上本地绝对路径，
    /// 这样模型既能知道引用的是哪张图，也能按路径读取内容。
    /// </summary>
    /// <param name="resolveAtName">摘要里 @ 目标的昵称解析；为空时保留 QQ 号。</param>
    public async Task<NapCatQuotedMessage?> FetchAsync(
        string quotedId,
        long selfId,
        Func<long, string?>? resolveAtName = null)
    {
        if (!_connection.IsConnected) return null;

        var response = await _connection.SendActionAsync(
                "get_msg",
                new Dictionary<string, object?> { ["message_id"] = quotedId })
            .ConfigureAwait(false);

        if (!NapCatResponses.TryGetData(response, out var data)) return null;

        var quotedUserId = PluginJson.GetInt64(data, "user_id");
        if (quotedUserId <= 0 && data.TryGetProperty("sender", out var quotedSender))
            quotedUserId = PluginJson.GetInt64(quotedSender, "user_id");

        var parsed = NapCatMessageParser.ParseMessage(
            data,
            selfId,
            collectAttachments: _config.DownloadAttachments,
            resolveAtName: resolveAtName);
        var text = parsed.Text;
        // 被引用的图片 / 文件下载成本地路径再压摘要，否则只剩「[图片]」，模型无从读取
        if (parsed.Attachments is { Count: > 0 } attachments)
            text = await _downloader.HydrateAsync(text, attachments).ConfigureAwait(false);

        return new NapCatQuotedMessage(
            quotedUserId > 0 && quotedUserId == selfId,
            NapCatMessageParser.GetSenderName(data, quotedUserId),
            Summarize(text));
    }

    /// <summary>上报给宿主的引用摘要，同时也是历史里展示的摘要：「发送者：正文摘要」；没反查到内容时返回 null。</summary>
    public static string? FormatQuote(NapCatQuotedMessage? quoted) =>
        quoted is { } value ? $"{value.Sender}：{value.Summary}" : null;

    /// <summary>记住已反查到的引用摘要，供远端历史渲染时直接使用。</summary>
    public void RememberQuote(string quotedId, string quote)
    {
        lock (_sync)
        {
            if (_quotes.ContainsKey(quotedId)) return;

            _quotes[quotedId] = quote;
            _quoteOrder.Enqueue(quotedId);
            while (_quoteOrder.Count > MaxQuotes)
                _quotes.Remove(_quoteOrder.Dequeue());
        }
    }

    /// <summary>取缓存的引用摘要，未反查过时返回 null。</summary>
    public string? TryGetQuote(string quotedId)
    {
        lock (_sync) return _quotes.GetValueOrDefault(quotedId);
    }

    /// <summary>
    /// 把被引用的正文压成一行短摘要，避免长文把历史记录撑爆。
    /// 方括号里的占位符（如「[图片 C:\...\x.png]」）不计入字数、也不会被截断：
    /// 路径一旦被砍掉，模型就读不到被引用的图片了。
    /// </summary>
    internal static string Summarize(string text)
    {
        var single = PluginText.ToSingleLine(text);
        if (single.Length == 0) return "[非文本消息]";

        var builder = new StringBuilder();
        var budget = QuotedSummaryLength;
        var truncated = false;
        for (var index = 0; index < single.Length;)
        {
            if (single[index] == '[')
            {
                var close = single.IndexOf(']', index + 1);
                if (close > index)
                {
                    // 占位符（含图片路径）无条件保留：即便正文已超字数，也不能漏掉后面的路径。
                    // 注意 budget 耗尽后不能 break——那会丢掉排在长文之后的图片占位符。
                    builder.Append(single, index, close - index + 1);
                    index = close + 1;
                    continue;
                }
            }

            if (budget == 0)
            {
                // 正文首次超限时补一个省略号；此后跳过普通字符，但继续扫描后面的占位符
                if (!truncated)
                {
                    builder.Append('…');
                    truncated = true;
                }
                index++;
                continue;
            }

            builder.Append(single[index]);
            budget--;
            index++;
        }

        return builder.ToString();
    }
}
