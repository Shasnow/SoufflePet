// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Plugins.QqBot;

/// <summary>把撤回能力注册成宿主可调用的 AI 工具。</summary>
public sealed partial class QqBotPlugin
{
    /// <summary>QQ 允许撤回自己消息的时间窗口。</summary>
    private static readonly TimeSpan SelfRecallWindow = TimeSpan.FromMinutes(2);

    protected override void OnToolsBuilding(ICollection<AIFunction> tools)
    {
        tools.Add(AIFunctionFactory.Create(
            RecallMessageAsync,
            "qqbot_recall_message",
            "Recall a message sent by the bot itself. QQ official bots can only recall their own messages within 2 minutes of sending."));
        RegisterGroupTools(tools);
    }

    private async Task<string> RecallMessageAsync(
        [Description("Id of the message to recall; when empty, recalls the bot's latest message in that conversation")]
        string? messageId = null,
        [Description("Conversation id, e.g. group:<group_openid> or private:<user_openid>; required when messageId is empty")]
        string? conversationId = null,
        CancellationToken cancellationToken = default)
    {
        var api = _api ?? throw new InvalidOperationException(
            "QQ 机器人尚未配置 appId / clientSecret，无法撤回消息。");

        var id = messageId?.Trim();
        string key;
        if (id is { Length: > 0 })
        {
            key = TryParseConversationId(conversationId, out var target)
                ? ConversationKey(target)
                : FindConversationByMessageId(id)
                  ?? throw new ArgumentException(
                      "找不到消息所属会话，请同时提供 conversationId（形如 group:<group_openid> 或 private:<user_openid>）。",
                      nameof(conversationId));
        }
        else
        {
            if (!TryParseConversationId(conversationId, out var target))
                throw new ArgumentException(
                    "撤回机器人最近发送的消息时，需要提供会话 id（形如 group:<group_openid> 或 private:<user_openid>）。",
                    nameof(conversationId));

            key = ConversationKey(target);
            var latest = GetLastSentMessage(key)
                         ?? throw new InvalidOperationException($"会话「{key}」里没有找到机器人发送过的消息。");
            if (DateTimeOffset.UtcNow - latest.ReceivedAt > SelfRecallWindow)
                throw new InvalidOperationException("机器人最近一条消息已经超过 2 分钟，QQ 不允许撤回。");

            id = latest.MessageId;
        }

        if (id is not { Length: > 0 })
            throw new InvalidOperationException("无法确定要撤回的消息 id。");

        // 历史里能查到且不是机器人自己的消息时直接拒绝，避免误撤用户消息
        lock (_sync)
        {
            if (_history.TryGetValue(key, out var history))
            {
                var stored = history.LastOrDefault(message =>
                    string.Equals(message.MessageId, id, StringComparison.Ordinal));
                if (stored is not null && !IsSelfMessage(stored))
                    throw new InvalidOperationException("QQ 官方机器人只能撤回自己发送的消息。");
            }
        }

        var conversationTarget = ParseTarget(key);
        await api.RecallAsync(conversationTarget, id, cancellationToken).ConfigureAwait(false);
        RemoveMessage(key, id);

        Context.Logger.LogInformation("已撤回 QQ 消息 {MessageId}（会话 {Conversation}）", id, key);
        return $"已撤回机器人发送的消息「{id}」。";
    }
}
