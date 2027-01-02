// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.NapCat.Common;
using SoufflePet.Plugins.NapCat.Configuration;
using SoufflePet.Plugins.NapCat.Contracts;

namespace SoufflePet.Plugins.NapCat.Features;

/// <summary>
/// 撤回消息：自己发送的消息 2 分钟内可以撤回，群管理员 / 群主撤回自己的消息不受时间限制；
/// 群聊里机器人是管理员 / 群主时，可以撤回其他普通成员的消息，同样不限发送时间，
/// 但撤不了管理员与群主的消息。撤回成功后同步从本地会话历史里删掉这条记录。
/// </summary>
internal sealed class NapCatMessageWithdraw
{
    /// <summary>QQ 允许撤回自己消息的时间窗口。</summary>
    private static readonly TimeSpan SelfWithdrawWindow = TimeSpan.FromMinutes(2);

    private readonly ILogger _logger;
    private readonly INapCatConnection _connection;
    private readonly NapCatConfig _config;
    private readonly INapCatHistoryStore _store;
    private readonly NapCatSelfIdentity _identity;

    public NapCatMessageWithdraw(
        ILogger logger,
        INapCatConnection connection,
        NapCatConfig config,
        INapCatHistoryStore store,
        NapCatSelfIdentity identity)
    {
        _logger = logger;
        _connection = connection;
        _config = config;
        _store = store;
        _identity = identity;
    }

    /// <summary>
    /// 撤回一条消息：<paramref name="messageId" /> 为空时，撤回自己在 <paramref name="conversationId" /> 里最近发送的一条。
    /// </summary>
    public async Task<string> WithdrawAsync(
        string? messageId,
        string? conversationId,
        CancellationToken cancellationToken)
    {
        if (!_connection.IsConnected)
            throw new InvalidOperationException("NapCat WebSocket 未连接，撤回没有执行。");

        var id = messageId?.Trim();
        if (id is not { Length: > 0 })
            return await WithdrawLatestSentAsync(conversationId, cancellationToken).ConfigureAwait(false);

        var data = await GetMessageAsync(id, cancellationToken).ConfigureAwait(false);
        var senderId = PluginJson.GetInt64(data, "user_id");
        if (senderId <= 0 && data.TryGetProperty("sender", out var sender))
            senderId = PluginJson.GetInt64(sender, "user_id");

        var selfId = _identity.Value;
        var groupId = PluginJson.GetInt64(data, "group_id");
        var messageType = PluginJson.GetString(data, "message_type");
        var isSelf = senderId > 0 && senderId == selfId;

        if (isSelf)
            await EnsureSelfWithdrawAllowedAsync(groupId, messageType, PluginJson.GetInt64(data, "time"), cancellationToken)
                .ConfigureAwait(false);
        else
            await EnsureAdminWithdrawAllowedAsync(groupId, messageType, senderId, cancellationToken)
                .ConfigureAwait(false);

        await SendDeleteAsync(id, cancellationToken).ConfigureAwait(false);

        // 撤回后消息不该再出现在后续的上下文里；找不到所属会话时只跳过本地删除
        var conversation = ResolveConversationKey(conversationId, groupId, messageType, selfId, senderId);
        if (conversation is not null) _store.RemoveMessage(conversation, id);

        _logger.LogInformation(
            "已撤回消息 {MessageId}：发起人 {SenderId}，群 {GroupId}，会话 {Conversation}",
            id,
            senderId,
            groupId,
            conversation ?? "未知");

        return isSelf
            ? $"已撤回自己发送的消息「{id}」。"
            : $"已撤回成员 {senderId} 在群 {groupId} 的消息「{id}」。";
    }

    /// <summary>撤回自己最近发送的一条消息；先按服务器返回的发送时间校验 2 分钟窗口。</summary>
    private async Task<string> WithdrawLatestSentAsync(string? conversationId, CancellationToken cancellationToken)
    {
        if (!NapCatConversationId.TryParse(conversationId ?? string.Empty, out var conversation))
            throw new ArgumentException(
                "撤回自己最近发送的消息时，需要提供会话 id（形如 group:12345 或 private:777）。",
                nameof(conversationId));

        var key = NapCatConversationId.Format(conversation.Kind, conversation.Id);
        var latest = _store.GetLastSentMessage(key, _identity.Value)
                     ?? throw new InvalidOperationException($"会话「{key}」里没有找到自己发送过的消息。");

        // 以服务器时间为主；取不到时退回本地记录时间（发送成功后立刻记录，误差只有几秒）
        var sentAt = await TryGetSentTimeAsync(latest.MessageId, cancellationToken).ConfigureAwait(false);
        var age = sentAt > 0
            ? DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(sentAt)
            : DateTimeOffset.UtcNow - latest.ReceivedAt;
        if (age > SelfWithdrawWindow)
        {
            // 超过 2 分钟：群管理员 / 群主仍可撤回自己的消息，私聊没有这个特权
            if (conversation.Kind != "group")
                throw new InvalidOperationException("自己最近一条消息已经超过 2 分钟，QQ 不允许撤回。");

            await EnsureSelfWithdrawByAdminAsync(conversation.Id, cancellationToken).ConfigureAwait(false);
        }

        await SendDeleteAsync(latest.MessageId, cancellationToken).ConfigureAwait(false);
        _store.RemoveMessage(key, latest.MessageId);

        _logger.LogInformation("已撤回自己最近发送的消息 {MessageId}（会话 {Conversation}）", latest.MessageId, key);
        return $"已撤回自己最近发送的消息「{latest.MessageId}」。";
    }

    /// <summary>
    /// 撤回自己消息的时间校验：2 分钟内直接允许；超过 2 分钟只允许群管理员 / 群主撤回。
    /// </summary>
    private async Task EnsureSelfWithdrawAllowedAsync(
        long groupId,
        string? messageType,
        long sentAtUnix,
        CancellationToken cancellationToken)
    {
        // 服务器没给发送时间时交给 delete_msg 判定
        if (sentAtUnix <= 0) return;

        var age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - sentAtUnix;
        if (age <= (long)SelfWithdrawWindow.TotalSeconds) return;

        if (messageType != "group" || groupId <= 0)
            throw new InvalidOperationException("自己发送的消息已超过 2 分钟，QQ 不允许撤回。");

        await EnsureSelfWithdrawByAdminAsync(groupId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>超过 2 分钟撤回自己的消息：只有群管理员 / 群主才允许。</summary>
    private async Task EnsureSelfWithdrawByAdminAsync(long groupId, CancellationToken cancellationToken)
    {
        var selfId = _identity.Value;
        if (selfId <= 0)
            throw new InvalidOperationException("还没有拿到机器人自己的 QQ 号，无法确认群管理权限，撤回已拒绝。");

        var role = await GetMemberRoleAsync(groupId, selfId, cancellationToken).ConfigureAwait(false);
        if (role is not ("admin" or "owner"))
            throw new InvalidOperationException("自己发送的消息已超过 2 分钟，且机器人在该群不是管理员，无法撤回。");
    }

    /// <summary>撤回他人消息：仅限群聊，机器人必须是管理员 / 群主，目标必须是普通成员。</summary>
    private async Task EnsureAdminWithdrawAllowedAsync(
        long groupId,
        string? messageType,
        long targetUserId,
        CancellationToken cancellationToken)
    {
        if (messageType != "group" || groupId <= 0)
            throw new InvalidOperationException("只能撤回自己发送的消息；撤回他人的消息仅支持群聊。");
        if (targetUserId <= 0)
            throw new InvalidOperationException("无法确认这条消息的发送者，撤回已拒绝。");

        if (!_config.CanManage(groupId))
            throw new InvalidOperationException($"群 {groupId} 不在允许管理的群列表中，撤回已拒绝。");

        var selfId = _identity.Value;
        if (selfId <= 0)
            throw new InvalidOperationException("还没有拿到机器人自己的 QQ 号，无法确认群管理权限，撤回已拒绝。");

        var selfRole = await GetMemberRoleAsync(groupId, selfId, cancellationToken).ConfigureAwait(false);
        if (selfRole is not ("admin" or "owner"))
            throw new InvalidOperationException($"机器人在群 {groupId} 里不是管理员，不能撤回其他成员的消息。");

        var targetRole = await GetMemberRoleAsync(groupId, targetUserId, cancellationToken).ConfigureAwait(false);
        if (targetRole.Length == 0)
            throw new InvalidOperationException($"无法确认成员 {targetUserId} 在群 {groupId} 的身份，撤回已拒绝。");
        if (targetRole is "admin" or "owner")
            throw new InvalidOperationException($"成员 {targetUserId} 是群主或管理员，机器人无法撤回其消息。");
    }

    /// <summary>用 get_msg 读取消息详情；取不到时抛出可读异常。</summary>
    private async Task<JsonElement> GetMessageAsync(string messageId, CancellationToken cancellationToken)
    {
        var response = await _connection
            .SendActionAsync("get_msg", MessageIdParameters(messageId), cancellationToken)
            .ConfigureAwait(false);

        return NapCatResponses.TryGetData(response, out var data)
            ? data
            : throw new InvalidOperationException($"没有找到消息「{messageId}」，可能已经被撤回或 id 不正确。");
    }

    /// <summary>只查发送时间，失败时返回 0（由调用方退回本地记录时间）。</summary>
    private async Task<long> TryGetSentTimeAsync(string messageId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _connection
                .SendActionAsync("get_msg", MessageIdParameters(messageId), cancellationToken)
                .ConfigureAwait(false);
            return NapCatResponses.TryGetData(response, out var data) ? PluginJson.GetInt64(data, "time") : 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "读取消息 {MessageId} 的发送时间失败，改用本地记录时间", messageId);
            return 0;
        }
    }

    /// <summary>读取群成员身份（owner / admin / member）；取不到时返回空串。</summary>
    private async Task<string> GetMemberRoleAsync(long groupId, long userId, CancellationToken cancellationToken)
    {
        var response = await _connection
            .SendActionAsync(
                "get_group_member_info",
                new Dictionary<string, object?>
                {
                    ["group_id"] = groupId,
                    ["user_id"] = userId,
                },
                cancellationToken)
            .ConfigureAwait(false);

        return NapCatResponses.TryGetData(response, out var data)
            ? (PluginJson.GetString(data, "role") ?? string.Empty).Trim()
            : string.Empty;
    }

    private Task SendDeleteAsync(string messageId, CancellationToken cancellationToken)
        => _connection.SendActionAsync("delete_msg", MessageIdParameters(messageId), cancellationToken);

    /// <summary>
    /// 撤回消息所属的会话 id：优先用调用方给的（私聊里自己发的消息无法从 get_msg 推出对方 QQ 号）。
    /// </summary>
    private static string? ResolveConversationKey(
        string? conversationId,
        long groupId,
        string? messageType,
        long selfId,
        long senderId)
    {
        if (NapCatConversationId.TryParse(conversationId ?? string.Empty, out var conversation))
            return NapCatConversationId.Format(conversation.Kind, conversation.Id);

        if (groupId > 0) return NapCatConversationId.ForGroup(groupId);
        // 私聊里只有对方的 QQ 号能推出会话；自己发的私聊消息推不出对方，交给调用方传 conversationId
        if (messageType == "private" && senderId > 0 && senderId != selfId)
            return NapCatConversationId.ForPrivate(senderId);
        return null;
    }

    /// <summary>
    /// message_id 在 OneBot 里是整数；平台偶尔给字符串，能转成整数就按整数发，否则原样发。
    /// </summary>
    private static Dictionary<string, object?> MessageIdParameters(string messageId)
        => new()
        {
            ["message_id"] = long.TryParse(messageId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value
                : messageId,
        };
}
