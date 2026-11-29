// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.NapCat.Common;
using SoufflePet.Plugins.NapCat.Contracts;
using SoufflePet.Plugins.NapCat.Support;

namespace SoufflePet.Plugins.NapCat.Events;

/// <summary>
/// 消息补全：先下载附件并把本地路径写回正文，再反查合并转发内容，最后反查引用内容，
/// 并按需要唤醒桌宠。异步执行，避免下载/网络等待阻塞接收循环。
/// </summary>
internal sealed class NapCatMessageEnricher
{
    private readonly ILogger _logger;
    private readonly INapCatHistoryStore _store;
    private readonly NapCatAttachmentDownloader _downloader;
    private readonly NapCatForwardResolver _forwardResolver;
    private readonly NapCatQuoteTracker _quotes;
    private readonly NapCatWakeService _wake;
    private readonly NapCatSelfIdentity _identity;

    public NapCatMessageEnricher(
        ILogger logger,
        INapCatHistoryStore store,
        NapCatAttachmentDownloader downloader,
        NapCatForwardResolver forwardResolver,
        NapCatQuoteTracker quotes,
        NapCatWakeService wake,
        NapCatSelfIdentity identity)
    {
        _logger = logger;
        _store = store;
        _downloader = downloader;
        _forwardResolver = forwardResolver;
        _quotes = quotes;
        _wake = wake;
        _identity = identity;
    }

    /// <summary>补全一条刚入队的消息，并在需要时唤醒桌宠。</summary>
    public async Task FinalizeAsync(
        string conversationId,
        string body,
        string sender,
        long senderId,
        string? messageId,
        NapCatParsedMessage parsed,
        bool wake)
    {
        try
        {
            if (parsed.Attachments is { Count: > 0 } attachments)
            {
                var hydrated = await _downloader.HydrateAsync(body, attachments).ConfigureAwait(false);
                if (!string.Equals(hydrated, body, StringComparison.Ordinal))
                {
                    _store.PatchMessage(conversationId, messageId, body, hydrated);
                    body = hydrated;
                }
            }

            if (parsed.Forwards is { Count: > 0 } forwards)
            {
                var hydrated = await _forwardResolver
                    .HydrateAsync(body, forwards, NapCatAtNameResolver.Create(_store, conversationId))
                    .ConfigureAwait(false);
                if (!string.Equals(hydrated, body, StringComparison.Ordinal))
                {
                    _store.PatchMessage(conversationId, messageId, body, hydrated);
                    body = hydrated;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "处理消息附件或合并转发失败");
        }

        if (parsed.QuotedId is { } quotedId)
        {
            await EnrichQuoteAsync(quotedId, conversationId, body, sender, senderId, messageId, parsed, wake)
                .ConfigureAwait(false);
            return;
        }

        if (wake)
            _wake.RaiseMentioned(conversationId, body, sender, senderId, messageId, parsed.MentionsSelf, null);
    }

    /// <summary>
    /// 反查被引用的消息：引用摘要作为结构化字段（<see cref="PlatformIncomingMessage.Quote" />）上报给宿主，
    /// 同时写回本地历史记录并缓存，供之后读历史 / 远端历史时拼成「（引用 发送者：摘要）」。
    /// 补完再按需要唤醒桌宠。反查在接收循环之外执行，避免等待自身响应造成死锁。
    /// </summary>
    private async Task EnrichQuoteAsync(
        string quotedId,
        string conversationId,
        string body,
        string sender,
        long senderId,
        string? messageId,
        NapCatParsedMessage parsed,
        bool wake)
    {
        try
        {
            var quoted = await _quotes
                .FetchAsync(
                    quotedId,
                    _identity.Value,
                    NapCatAtNameResolver.Create(_store, conversationId))
                .ConfigureAwait(false);

            // 摘要只进字段与历史渲染，正文始终是对方写的内容
            var quote = NapCatQuoteTracker.FormatQuote(quoted);
            if (quote is not null)
            {
                _store.PatchQuote(conversationId, messageId, quote);
                _quotes.RememberQuote(quotedId, quote);
            }

            // 引用了桌宠自己说的话，等同于在叫桌宠：也算「消息直接指向你」
            var mentionsSelf = parsed.MentionsSelf || quoted?.IsSelf == true;
            if (wake || mentionsSelf)
                _wake.RaiseMentioned(conversationId, body, sender, senderId, messageId, mentionsSelf, quote);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "处理被引用消息 {QuotedId} 失败", quotedId);
            if (wake)
                _wake.RaiseMentioned(conversationId, body, sender, senderId, messageId, parsed.MentionsSelf, null);
        }
    }
}
