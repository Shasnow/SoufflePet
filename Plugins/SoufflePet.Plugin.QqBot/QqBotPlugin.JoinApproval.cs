// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugins.QqBot.Transport;

namespace SoufflePet.Plugins.QqBot;

/// <summary>入群申请事件处理：按配置的关键词规则自动同意或拒绝。</summary>
public sealed partial class QqBotPlugin
{
    private const int MaxTrackedJoinRequests = 200;
    private readonly QqRecentIdSet _handledJoinRequests = new(MaxTrackedJoinRequests);

    private async Task HandleJoinRequestAsync(JsonElement data)
    {
        if (!_autoApproveJoin) return;

        var groupOpenId = QqJson.GetString(data, "group_openid")?.Trim();
        if (string.IsNullOrEmpty(groupOpenId)) return;
        if (_approveGroups.Count > 0 && !_approveGroups.Contains(groupOpenId)) return;

        var memberOpenId = QqJson.GetString(data, "member_openid")?.Trim();
        if (string.IsNullOrEmpty(memberOpenId)) return;

        var joinRequestId = QqJson.GetString(data, "join_request_id")?.Trim();
        if (QqJoinApproval.IsAutoApproved(data))
        {
            Context.Logger.LogDebug(
                "QQ 群 {Group} 入群申请已由平台自动通过，跳过审批：{RequestId}",
                groupOpenId,
                joinRequestId);
            return;
        }

        var tracked = joinRequestId is { Length: > 0 };
        if (tracked && !_handledJoinRequests.TryAdd(joinRequestId!))
        {
            Context.Logger.LogDebug(
                "QQ 群 {Group} 入群申请重复推送，跳过审批：{RequestId}",
                groupOpenId,
                joinRequestId);
            return;
        }

        var username = QqJson.GetString(data, "username")?.Trim();
        if (string.IsNullOrEmpty(username)) username = memberOpenId;

        var comment = QqJoinApproval.ExtractComment(data);
        var decision = QqJoinApproval.Evaluate(comment, _approveKeywords, _rejectKeywords);
        if (decision == QqJoinDecision.LeaveToManual)
        {
            Context.Logger.LogInformation(
                "QQ 群 {Group} 入群申请未命中审批关键词，留给管理员手动处理：{User}（{Member}）验证消息：{Comment}",
                groupOpenId,
                username,
                memberOpenId,
                comment);
            return;
        }

        var api = _api;
        if (api is null)
        {
            if (tracked) _handledJoinRequests.Remove(joinRequestId!);
            Context.Logger.LogWarning("QQ 机器人尚未连接，跳过入群申请审批：{Member}", memberOpenId);
            return;
        }

        var approve = decision == QqJoinDecision.Approve;
        try
        {
            await api.ApproveJoinRequestAsync(
                    groupOpenId,
                    memberOpenId,
                    joinRequestId,
                    approve,
                    approve ? null : _rejectReason,
                    _cts.Token)
                .ConfigureAwait(false);

            Context.Logger.LogInformation(
                "QQ 群 {Group} 入群申请已{Action}：{User}（{Member}）验证消息：{Comment}",
                groupOpenId,
                approve ? "同意" : "拒绝",
                username,
                memberOpenId,
                comment);
        }
        catch (Exception ex)
        {
            if (tracked) _handledJoinRequests.Remove(joinRequestId!);
            Context.Logger.LogWarning(
                ex,
                "QQ 群 {Group} 入群申请自动{Action}失败：{Member}",
                groupOpenId,
                approve ? "同意" : "拒绝",
                memberOpenId);
        }
    }
}
