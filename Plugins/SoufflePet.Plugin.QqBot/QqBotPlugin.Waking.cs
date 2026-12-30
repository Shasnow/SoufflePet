// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;

using SoufflePet.Plugins.QqBot.Transport;

namespace SoufflePet.Plugins.QqBot;

/// <summary>被动回复上下文与冷却窗口。</summary>
public sealed partial class QqBotPlugin
{
    private string? RememberPassive(string conversationId, string? messageId)
    {
        if (string.IsNullOrEmpty(messageId)) return null;

        lock (_sync)
        {
            _passive[conversationId] = new PassiveReplyContext(messageId);
        }

        return messageId;
    }

    /// <summary>
    /// 唤醒桌宠：上报给宿主的是纯正文，会话 id、发送者昵称与稳定 id 各自单独传，
    /// 「@ 了你」用 <paramref name="mentionsSelf" /> 表达而不是拼进正文：
    /// 宿主据此识别平台命令、做管理员判定，并自己组装展示行与提示词。
    /// </summary>
    private void RaiseMentioned(
        string conversationId,
        string body,
        string sender,
        string? senderId,
        string? messageId,
        bool mentionsSelf = false,
        string? quote = null)
    {
        var handler = OnMentioned;
        if (handler is null) return;

        try
        {
            handler(this, new PlatformIncomingMessage(
                Id,
                body,
                sender,
                messageId,
                BuildWakeContext(conversationId, messageId),
                string.IsNullOrWhiteSpace(senderId) ? null : senderId,
                conversationId,
                mentionsSelf,
                quote,
                GetConversationName(conversationId)));
        }
        catch (Exception ex)
        {
            Context.Logger.LogWarning(ex, "唤醒桌宠失败");
        }
    }

    /// <summary>
    /// 把「桌宠上次回复之后、当前消息之前」的消息作为上下文交给宿主，模型不必再调
    /// get_platform_messages；条数受配置上限约束，超出时保留最近的部分。
    /// </summary>
    private string? BuildWakeContext(string conversationId, string? messageId)
    {
        var count = _wakeContextMessages;
        if (count <= 0) return null;

        var messages = GetMessagesSinceLastReply(conversationId, count, messageId);
        return messages.Count == 0
            ? null
            : string.Join('\n', messages.Select(message => message.FormatLine()));
    }

    private string? GetConversationName(string conversationId)
    {
        lock (_sync)
        {
            return _conversationNames.GetValueOrDefault(conversationId);
        }
    }

    private QqConversationTarget ParseTarget(string conversationId)
    {
        if (TryParseConversationId(conversationId, out var target)) return target;

        throw new ArgumentException(
            $"无法识别的会话 id「{conversationId}」，应形如 group:<group_openid> 或 private:<user_openid>。",
            nameof(conversationId));
    }

    private int CountPassiveSlots(QqConversationTarget target)
    {
        lock (_sync)
        {
            var context = _passive.GetValueOrDefault(ConversationKey(target));
            if (context is null) return 0;
            if (DateTimeOffset.Now - context.ReceivedAt > PassiveWindow(target.Kind)) return 0;

            return Math.Max(0, PassiveLimit(target.Kind) - context.ReplyCount);
        }
    }

    private QqPassiveReply? TryCreatePassiveReply(QqConversationTarget target)
    {
        lock (_sync)
        {
            var context = _passive.GetValueOrDefault(ConversationKey(target));
            if (context is null) return null;
            if (DateTimeOffset.Now - context.ReceivedAt > PassiveWindow(target.Kind)) return null;
            if (context.ReplyCount >= PassiveLimit(target.Kind)) return null;

            return new QqPassiveReply(context.MessageId, context.NextSeq);
        }
    }

    private void MarkPassiveSent(QqConversationTarget target, QqPassiveReply reply)
    {
        lock (_sync)
        {
            var context = _passive.GetValueOrDefault(ConversationKey(target));
            if (context is null || !string.Equals(context.MessageId, reply.MessageId, StringComparison.Ordinal))
                return;

            context.NextSeq = reply.Sequence + 1;
            context.ReplyCount++;
        }
    }

    private static TimeSpan PassiveWindow(QqConversationKind kind)
        => kind == QqConversationKind.Group ? PassiveGroupWindow : PassivePrivateWindow;

    private static int PassiveLimit(QqConversationKind kind)
        => kind == QqConversationKind.Group ? PassiveGroupLimit : PassivePrivateLimit;

    private static string ConversationKey(QqConversationTarget target)
        => target.Kind == QqConversationKind.Group
            ? $"group:{target.OpenId}"
            : $"private:{target.OpenId}";

}
