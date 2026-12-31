// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.NapCat.Common;
using SoufflePet.Plugins.NapCat.Configuration;
using SoufflePet.Plugins.NapCat.Contracts;
using SoufflePet.Plugins.NapCat.Messaging;
using SoufflePet.Plugins.NapCat.Support;

namespace SoufflePet.Plugins.NapCat.History;

/// <summary>
/// 历史同步：连上 NapCat 后补拉离线期间的消息、取自身 QQ 号、回填群名，
/// 以及按需读取远端会话历史。全部走 action 请求，不直接接触 WebSocket。
/// </summary>
internal sealed class NapCatHistorySynchronizer
{
    /// <summary>一次读取历史时最多反查的合并转发条数，其余退回「[合并转发]」，避免堆积大量 action。</summary>
    private const int HistoryForwardBudget = 5;

    private readonly ILogger _logger;
    private readonly INapCatConnection _connection;
    private readonly INapCatHistoryStore _store;
    private readonly NapCatConfig _config;
    private readonly NapCatSelfIdentity _identity;
    private readonly NapCatForwardResolver _forwardResolver;
    private readonly NapCatQuoteTracker _quotes;

    /// <summary>补拉是否正在执行，避免重连抖动时并发拉取。</summary>
    private int _running;

    public NapCatHistorySynchronizer(
        ILogger logger,
        INapCatConnection connection,
        INapCatHistoryStore store,
        NapCatConfig config,
        NapCatSelfIdentity identity,
        NapCatForwardResolver forwardResolver,
        NapCatQuoteTracker quotes)
    {
        _logger = logger;
        _connection = connection;
        _store = store;
        _config = config;
        _identity = identity;
        _forwardResolver = forwardResolver;
        _quotes = quotes;
    }

    /// <summary>
    /// 连上 NapCat 后补拉已知会话的历史，把桌宠离线（或断线）期间的消息合并进本地缓存，
    /// 这样唤醒上下文、[quote:...] 与 [at:...] 都能看到这段时间的消息。
    /// </summary>
    public async Task BackfillAsync()
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;

        try
        {
            if (!_connection.IsConnected) return;

            await EnsureSelfIdAsync().ConfigureAwait(false);
            // 群名要在补拉之前拿到：合并历史时写入的展示名、以及之后的消息展示都用它
            await BackfillGroupNamesAsync().ConfigureAwait(false);

            var conversations = _store.GetConversations();
            if (conversations.Count == 0) return;

            var total = 0;
            foreach (var conversation in conversations)
            {
                if (!NapCatConversationId.TryParse(conversation.ConversationId, out var target)) continue;
                // 白名单外的会话不补拉：这些消息本来也不会唤醒桌宠
                if (target.Kind == "group"
                    && _config.AllowedGroups.Count > 0
                    && !_config.AllowedGroups.Contains(target.Id)) continue;
                if (target.Kind == "private"
                    && _config.AllowedUsers.Count > 0
                    && !_config.AllowedUsers.Contains(target.Id)) continue;

                var messages = await FetchRemoteMessagesAsync(target).ConfigureAwait(false);
                if (messages.Count == 0) continue;

                _store.MergeHistory(conversation.ConversationId, messages);
                total += messages.Count;
            }

            _logger.LogInformation(
                "已从 NapCat 补拉 {Conversations} 个会话的历史，共 {Count} 条",
                conversations.Count,
                total);
        }
        catch (OperationCanceledException)
        {
            // 插件正在卸载，忽略
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "补拉 NapCat 历史消息失败");
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    /// <summary>
    /// 读取指定会话最近的消息：优先向 NapCat 查询历史（含插件启动前的消息），
    /// 未连接或查询失败时返回空列表，由调用方退回本地缓存。
    /// </summary>
    public async Task<IReadOnlyList<string>> FetchHistoryLinesAsync(
        (string Kind, long Id) conversation,
        int count)
    {
        try
        {
            if (await RequestHistoryMessagesAsync(conversation, count).ConfigureAwait(false)
                    is not { } messages)
                return [];

            var id = NapCatConversationId.Format(conversation.Kind, conversation.Id);
            // 远端历史同样先拿到自身 QQ 号：否则重启后 @ 机器人会被当成普通 at
            await EnsureSelfIdAsync().ConfigureAwait(false);
            var selfId = _identity.Value;
            // 本轮消息自带发送者名：先建好 QQ→昵称，刚连接、本地还没补拉时也能显示昵称
            var resolveAtName = NapCatAtNameResolver.Create(_store, id, CollectBatchNames(messages));
            var lines = new List<string>();
            // 合并转发要逐条调接口，一次读历史最多反查 5 条，其余退回「[合并转发]」
            var forwardBudget = HistoryForwardBudget;
            foreach (var message in messages.EnumerateArray())
            {
                if (message.ValueKind != JsonValueKind.Object) continue;

                var parsed = NapCatMessageParser.ParseMessage(
                    message,
                    selfId,
                    collectForwards: true,
                    resolveAtName: resolveAtName);
                var text = parsed.Text;
                // 只有 @ / 引用、没有正文的消息也是历史的一部分（展示行会写「无正文」）
                if (string.IsNullOrWhiteSpace(text) && !parsed.MentionsSelf && parsed.QuotedId is null) continue;

                if (parsed.Forwards is { Count: > 0 } historyForwards)
                {
                    if (forwardBudget > 0)
                    {
                        var batch = historyForwards.Take(forwardBudget).ToArray();
                        forwardBudget -= batch.Length;
                        text = await _forwardResolver.HydrateAsync(text, batch, resolveAtName)
                            .ConfigureAwait(false);
                    }

                    text = NapCatForwardResolver.Fallback(text, historyForwards);
                }

                var senderUserId = PluginJson.GetInt64(message, "user_id");
                var sender = NapCatMessageParser.GetSenderName(message, senderUserId);
                // @ 与引用同样是字段：引用摘要优先取反查缓存，没缓存过就只显示「引用」
                var quote = parsed.QuotedId is { } quotedHistoryId ? _quotes.TryGetQuote(quotedHistoryId) : null;
                lines.Add(NapCatStoredMessage.Format(
                    sender, text, parsed.MentionsSelf, quote, parsed.QuotedId is not null, senderUserId));
            }

            _logger.LogInformation("从 NapCat 读取会话 {Conversation} 的历史消息 {Count} 条", id, lines.Count);
            return lines;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取 NapCat 历史消息失败，改用本地缓存");
            return [];
        }
    }

    /// <summary>首次连上时先取一次自身 QQ 号，补拉的历史才能正确区分「自己发的」与「@ 了你」。</summary>
    private async Task EnsureSelfIdAsync()
    {
        if (_identity.Value > 0) return;

        try
        {
            var response = await _connection
                .SendActionAsync("get_login_info", new Dictionary<string, object?>())
                .ConfigureAwait(false);
            if (NapCatResponses.TryGetData(response, out var data))
            {
                var id = PluginJson.GetInt64(data, "user_id");
                _identity.TrySet(id);
            }
        }
        catch (OperationCanceledException)
        {
            // 正在卸载，忽略
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "补拉历史前获取自身 QQ 号失败");
        }
    }

    /// <summary>
    /// 连上后一次性读取群列表，把群名写进会话缓存：会话 id 只有群号，展示时认不出是哪个群。
    /// 只给已有历史或在白名单里的群写名字，避免把几百个没聊过的群塞进缓存。
    /// </summary>
    private async Task BackfillGroupNamesAsync()
    {
        try
        {
            var response = await _connection
                .SendActionAsync("get_group_list", new Dictionary<string, object?>())
                .ConfigureAwait(false);
            if (!NapCatResponses.TryGetDataArray(response, out var data)) return;

            var known = _store.GetConversations()
                .Select(item => item.ConversationId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var updated = 0;
            foreach (var group in data.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object) continue;

                var groupId = PluginJson.GetInt64(group, "group_id");
                if (groupId <= 0) continue;

                var conversationId = NapCatConversationId.ForGroup(groupId);
                if (!known.Contains(conversationId) && !_config.AllowedGroups.Contains(groupId)) continue;

                var name = PluginJson.GetString(group, "group_name");
                if (_store.SetConversationName(conversationId, name)) updated++;
            }

            if (updated > 0) _logger.LogInformation("已从 NapCat 读取 {Count} 个群的群名", updated);
        }
        catch (OperationCanceledException)
        {
            // 插件正在卸载，忽略
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取 NapCat 群列表失败");
        }
    }

    /// <summary>
    /// 向 NapCat 请求指定会话最近的历史消息，返回 messages 数组；
    /// 未连接、响应缺少 data 或 messages 不是数组时返回 null。
    /// </summary>
    private async Task<JsonElement?> RequestHistoryMessagesAsync(
        (string Kind, long Id) conversation,
        int count)
    {
        if (!_connection.IsConnected) return null;

        var isGroup = conversation.Kind == "group";
        var parameters = isGroup
            ? new Dictionary<string, object?>
            {
                ["group_id"] = conversation.Id,
                ["count"] = count,
            }
            : new Dictionary<string, object?>
            {
                ["user_id"] = conversation.Id,
                ["count"] = count,
            };

        // 历史只取正文、发送者与消息 id：不让 NapCat 逐条获取媒体 URL（旧视频取地址会报错），
        // 也不让它展开合并转发（插件按需用 get_forward_msg 反查）
        parameters["disable_get_url"] = true;
        parameters["parse_mult_msg"] = false;

        var response = await _connection.SendActionAsync(
                isGroup ? "get_group_msg_history" : "get_friend_msg_history",
                parameters)
            .ConfigureAwait(false);

        if (!NapCatResponses.TryGetData(response, out var data)) return null;
        if (!data.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
            return null;

        return messages;
    }

    /// <summary>
    /// 拉取会话最近的远端历史，转成可直接合并进本地缓存的记录。
    /// 不下载附件、不逐条反查合并转发与引用，避免启动时堆积大量 action。
    /// </summary>
    private async Task<IReadOnlyList<NapCatStoredMessage>> FetchRemoteMessagesAsync(
        (string Kind, long Id) conversation)
    {
        if (await RequestHistoryMessagesAsync(conversation, NapCatConversationStore.MaxHistoryMessages)
                .ConfigureAwait(false) is not { } messages)
            return [];

        var selfId = _identity.Value;
        var conversationId = NapCatConversationId.Format(conversation.Kind, conversation.Id);
        // 本轮消息里也带发送者名：即使对方这轮才第一次出现，正文里的 @ 也能显示昵称
        var resolveAtName = NapCatAtNameResolver.Create(_store, conversationId, CollectBatchNames(messages));

        var results = new List<NapCatStoredMessage>(messages.GetArrayLength());
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object) continue;

            var messageId = PluginJson.GetString(message, "message_id");
            if (string.IsNullOrWhiteSpace(messageId)) continue;

            var parsed = NapCatMessageParser.ParseMessage(
                message,
                selfId,
                collectForwards: true,
                resolveAtName: resolveAtName);
            var text = parsed.Text;
            // 只有 @ / 引用、没有正文的消息也保留，展示行会写「无正文」
            if (string.IsNullOrWhiteSpace(text) && !parsed.MentionsSelf && parsed.QuotedId is null) continue;

            if (parsed.Forwards is { Count: > 0 } forwards)
                text = NapCatForwardResolver.Fallback(text, forwards);

            var userId = PluginJson.GetInt64(message, "user_id");
            var seconds = PluginJson.GetInt64(message, "time");
            results.Add(new NapCatStoredMessage(
                messageId.Trim(),
                text,
                userId,
                NapCatMessageParser.GetSenderName(message, userId),
                seconds > 0 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : DateTimeOffset.UtcNow,
                parsed.MentionsSelf,
                parsed.QuotedId));
        }

        return results;
    }

    /// <summary>本轮拉到的消息里也带发送者名：先建好 QQ 号→昵称，供 @ 解析使用。</summary>
    private static Dictionary<long, string> CollectBatchNames(JsonElement messages)
    {
        var names = new Dictionary<long, string>();
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object) continue;

            var userId = PluginJson.GetInt64(message, "user_id");
            if (userId <= 0) continue;

            var name = NapCatMessageParser.GetSenderName(message, userId);
            // 名片/昵称都缺失时 GetSenderName 会退回 QQ 号，这类名字没有信息量
            if (!string.Equals(name, userId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
                names[userId] = name;
        }

        return names;
    }
}
