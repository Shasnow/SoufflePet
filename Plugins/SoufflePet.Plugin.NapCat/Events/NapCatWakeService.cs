// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Globalization;
using System.Linq;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.NapCat.Common;
using SoufflePet.Plugins.NapCat.Configuration;
using SoufflePet.Plugins.NapCat.Contracts;
using SoufflePet.Plugins.NapCat.Support;

namespace SoufflePet.Plugins.NapCat.Events;

/// <summary>
/// 唤醒上报：把内部消息组装成 <see cref="PlatformIncomingMessage" /> 交给宿主。
/// 正文始终是纯正文，会话 id、发送者与「@ 了你 / 引用」都走字段，不拼进正文。
/// </summary>
internal sealed class NapCatWakeService
{
    private readonly INapCatHistoryStore _store;
    private readonly NapCatConfig _config;
    private readonly NapCatSelfIdentity _identity;
    private readonly string _platformId;
    private readonly NapCatGroupNameResolver _groupNames;

    /// <summary>把组装好的消息交给宿主；异常处理由调用方（插件门面）负责。</summary>
    private readonly Action<PlatformIncomingMessage> _emit;

    public NapCatWakeService(
        INapCatHistoryStore store,
        NapCatConfig config,
        NapCatSelfIdentity identity,
        string platformId,
        NapCatGroupNameResolver groupNames,
        Action<PlatformIncomingMessage> emit)
    {
        _store = store;
        _config = config;
        _identity = identity;
        _platformId = platformId;
        _groupNames = groupNames;
        _emit = emit;
    }

    /// <summary>唤醒桌宠；装饰（@ 了你 / 引用）作为结构化字段上报，正文保持原样。</summary>
    public void RaiseMentioned(
        string conversationId,
        string body,
        string sender,
        long senderId,
        string? messageId,
        bool mentionsSelf,
        string? quote)
        => _emit(new PlatformIncomingMessage(
            _platformId,
            body,
            sender,
            messageId,
            BuildWakeContext(conversationId, body, messageId),
            senderId > 0 ? senderId.ToString(CultureInfo.InvariantCulture) : null,
            conversationId,
            mentionsSelf,
            quote,
            ConversationDisplayName(conversationId)));

    /// <summary>戳一戳命中响应：记入会话历史并唤醒桌宠；自动回戳由响应器自己发送。</summary>
    public void HandlePokeResponse(string conversationId, string body, string sender, long groupId)
    {
        if (groupId > 0) _groupNames.Request(groupId);

        var display = groupId > 0 ? _groupNames.GetDisplayName(groupId) : sender;
        _store.RecordMessage(conversationId, null, body, 0, sender, display, mentionsSelf: true);
        // 戳一戳本身就是直接冲着桌宠来的
        RaiseMentioned(conversationId, body, sender, 0, null, mentionsSelf: true, quote: null);
    }

    /// <summary>
    /// 把「桌宠上次回复之后、当前消息之前」的消息作为上下文交给宿主，模型不必再调
    /// get_platform_messages；条数仍受配置上限约束，超出时保留最近的部分。
    /// </summary>
    private string? BuildWakeContext(string conversationId, string body, string? messageId)
    {
        var count = _config.WakeContextMessages;
        if (count <= 0) return null;

        // currentMessageId 由历史存储统一排除：异步补全期间入队的新消息不会混进这条的上下文
        var messages = _store.GetMessagesSinceLastReply(conversationId, count, _identity.Value, messageId);
        var lines = messages.Select(item => item.FormatLine()).ToList();

        // 没有消息 id 时（戳一戳等）退回按正文去掉当前消息
        if (messageId is not { Length: > 0 }
            && lines.Count > 0
            && string.Equals(messages[^1].Text, body, StringComparison.Ordinal))
            lines.RemoveAt(lines.Count - 1);

        return lines.Count == 0 ? null : string.Join('\n', lines);
    }

    /// <summary>群会话的展示名（群名）；私聊没有单独的会话名，对方昵称已经由 sender 表达。</summary>
    private string? ConversationDisplayName(string conversationId)
        => NapCatConversationId.TryParse(conversationId, out var conversation)
           && conversation.Kind == "group"
            ? _store.GetConversationName(conversationId)
            : null;
}
