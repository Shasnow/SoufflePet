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

/// <summary>网关心跳事件分发、群聊/单聊处理与唤醒判定。</summary>
public sealed partial class QqBotPlugin
{
    public override async Task ShutdownAsync(CancellationToken cancellationToken)
    {
        if (_stopped) return;
        _stopped = true;

        var qrTask = CancelQrConnectCore();

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放过，忽略
        }

        QqApiClient? api;
        QqGateway? gateway;
        CancellationTokenSource? gatewayCts;
        Task? pump;
        lock (_sync)
        {
            api = _api;
            gateway = _gateway;
            gatewayCts = _gatewayCts;
            pump = _pump;
            _api = null;
            _gateway = null;
            _gatewayCts = null;
            _pump = null;
        }

        if (gateway is not null)
            await gateway.CloseAsync().ConfigureAwait(false);

        if (pump is not null)
        {
            try
            {
                await pump.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Context.Logger.LogDebug("等待 QQ 网关退出超时");
            }
            catch (OperationCanceledException)
            {
                // 宿主正在退出，不阻塞
            }
            catch (Exception ex)
            {
                Context.Logger.LogDebug(ex, "等待 QQ 网关退出时出错");
            }
        }

        if (qrTask is not null)
        {
            try
            {
                await qrTask.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Context.Logger.LogDebug("等待 QQ 扫码任务退出超时");
            }
            catch (OperationCanceledException)
            {
                // 宿主正在退出，不阻塞
            }
            catch (Exception ex)
            {
                Context.Logger.LogDebug(ex, "等待 QQ 扫码任务退出时出错");
            }
        }

        gatewayCts?.Dispose();
        api?.Dispose();

        _cacheSaveTimer?.Dispose();
        _cacheSaveTimer = null;
        SaveConversationCacheIfDirty();

        _cts.Dispose();
        _http.Dispose();
    }

    private async Task HandleDispatchAsync(string eventName, JsonElement data)
    {
        try
        {
            switch (eventName)
            {
                case "C2C_MESSAGE_CREATE":
                    await HandleC2CAsync(data).ConfigureAwait(false);
                    break;

                case "GROUP_AT_MESSAGE_CREATE":
                    // 逐条 @ 事件：内容已去掉 @ 前缀，必然是在叫机器人
                    await HandleGroupAsync(data, atBot: true).ConfigureAwait(false);
                    break;

                case "GROUP_MESSAGE_CREATE":
                    // 全量模式：群里每条消息都会推送，只有 @ 机器人时才唤醒桌宠
                    await HandleGroupAsync(data, atBot: false).ConfigureAwait(false);
                    break;

                case "GROUP_JOIN_REQUEST":
                    await HandleJoinRequestAsync(data).ConfigureAwait(false);
                    break;

                default:
                    break;
            }
        }
        catch (Exception ex)
        {
            Context.Logger.LogWarning(ex, "处理 QQ 事件 {Event} 失败", eventName);
        }
    }

    private async Task HandleC2CAsync(JsonElement data)
    {
        Context.Logger.LogDebug("收到 QQ 单聊事件：{data}", data);
        var openId = QqJson.GetString(data, "author", "user_openid");
        if (string.IsNullOrEmpty(openId)) return;
        if (_allowedUsers.Count > 0 && !_allowedUsers.Contains(openId)) return;

        var conversationId = $"private:{openId}";
        var rawMessageId = QqJson.GetString(data, "id");
        if (IsDuplicateMessage(rawMessageId)) return;

        var content = ParseContent(QqJson.GetString(data, "content"));
        var sender = ResolveSender(openId, EventUsername(data));
        var quotedContent = ExtractQuotedContent(data);
        var quote = quotedContent is null ? null : FormatQuote(quotedContent);
        var mentioned = quotedContent is not null && IsQuotingSelf(conversationId, quotedContent);

        // 命令只是控制指令：不写会话历史、不做附件补全，仍按原唤醒条件交给宿主执行
        if (IsCommand(content))
        {
            var commandMessageId = RememberPassive(conversationId, rawMessageId);
            if (_wakeOnPrivateMessage)
                RaiseMentioned(conversationId, content, sender, openId, commandMessageId, mentioned, quote);
            return;
        }

        var messageId = RememberPassive(conversationId, rawMessageId);
        var body = await BuildBodyAsync(content, data).ConfigureAwait(false);

        RecordMessage(conversationId, sender, body, null, rawMessageId, openId, quote: quote);

        if (_wakeOnPrivateMessage)
            RaiseMentioned(conversationId, body, sender, openId, messageId, mentioned, quote);
    }

    private async Task HandleGroupAsync(JsonElement data, bool atBot)
    {
        Context.Logger.LogDebug("收到 QQ 群聊事件（{Mode}）：{data}", atBot ? "@ 机器人" : "全量模式", data);
        var groupId = QqJson.GetString(data, "group_openid");
        if (string.IsNullOrEmpty(groupId)) return;
        if (_allowedGroups.Count > 0 && !_allowedGroups.Contains(groupId)) return;

        var sender = QqJson.GetString(data, "author", "member_openid");
        var senderLabel = sender is { Length: > 0 }
            ? ResolveSender(sender, EventUsername(data))
            : $"群#{ShortId(groupId)}";
        var conversationId = $"group:{groupId}";
        var rawMessageId = QqJson.GetString(data, "id");
        var duplicate = IsDuplicateMessage(rawMessageId);
        var content = ParseContent(QqJson.GetString(data, "content"));
        var quotedContent = ExtractQuotedContent(data);
        var quote = quotedContent is null ? null : FormatQuote(quotedContent);
        var quotedSelf = quotedContent is not null && IsQuotingSelf(conversationId, quotedContent);

        // @ 机器人与唤醒词优先；概率只对未命中的非重复消息掷一次，避免重复推送反复触发
        var mentioned = atBot || IsBotMentioned(data) || quotedSelf;
        var wake = mentioned || ContainsWakeWord(content);
        if (!wake && !duplicate && !_proactiveReplyBlockedGroups.Contains(groupId))
            wake = RollReplyChance();

        // 同一条消息可能同时以全量事件和 @ 事件推送：只记录一次，但 @ 事件仍可补唤醒
        if (duplicate && !wake) return;

        // 命令只是控制指令：不写会话历史、不做附件补全，仍按原唤醒条件交给宿主执行
        if (IsCommand(content))
        {
            var commandMessageId = RememberPassive(conversationId, rawMessageId);
            if (wake && TryMarkWoken(rawMessageId))
                RaiseMentioned(conversationId, content, senderLabel, sender, commandMessageId, mentioned, quote);
            return;
        }

        var messageId = RememberPassive(conversationId, rawMessageId);
        var body = await BuildBodyAsync(content, data).ConfigureAwait(false);

        if (!duplicate)
            RecordMessage(conversationId, senderLabel, body, null, rawMessageId, sender, quote: quote);

        // 全量模式下非 @ 消息只记录不唤醒，避免群里每句话都惊动桌宠
        if (wake && TryMarkWoken(rawMessageId))
            RaiseMentioned(conversationId, body, senderLabel, sender, messageId, mentioned, quote);
    }

    /// <summary>全量模式下判断消息是否 @ 了机器人：mentions 里带 bot=true 的用户。</summary>
    private static bool IsBotMentioned(JsonElement data)
    {
        if (!data.TryGetProperty("mentions", out var mentions)
            || mentions.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var item in mentions.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (item.TryGetProperty("bot", out var bot) && bot.ValueKind == JsonValueKind.True)
                return true;
        }

        return false;
    }

    /// <summary>官方可能重复推送同一 msg_id；返回 true 表示这条消息已经处理过。</summary>
    private bool IsDuplicateMessage(string? messageId)
    {
        if (string.IsNullOrEmpty(messageId)) return false;

        lock (_sync)
        {
            if (!_recentMessageIds.Add(messageId)) return true;

            _recentMessageIdOrder.Enqueue(messageId);
            while (_recentMessageIdOrder.Count > MaxRecentMessageIds)
                _recentMessageIds.Remove(_recentMessageIdOrder.Dequeue());
        }

        return false;
    }

    /// <summary>同一条消息只唤醒一次；返回 true 表示本次可以唤醒。</summary>
    private bool TryMarkWoken(string? messageId)
    {
        if (string.IsNullOrEmpty(messageId)) return true;

        lock (_sync)
        {
            if (!_wokenMessageIds.Add(messageId)) return false;

            _wokenMessageIdOrder.Enqueue(messageId);
            while (_wokenMessageIdOrder.Count > MaxRecentMessageIds)
                _wokenMessageIds.Remove(_wokenMessageIdOrder.Dequeue());
        }

        return true;
    }

    /// <summary>消息正文是否含有任一唤醒词（不区分大小写）；未配置唤醒词时始终返回 false。</summary>
    private bool ContainsWakeWord(string text)
    {
        foreach (var word in _wakeWords)
        {
            if (text.Contains(word, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>概率唤醒（仅群聊生效）：0 表示关闭。</summary>
    private bool RollReplyChance()
        => _replyProbability > 0 && Random.Shared.NextDouble() < _replyProbability;

}
