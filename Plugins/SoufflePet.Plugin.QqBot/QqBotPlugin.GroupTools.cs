// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.QqBot.Transport;

namespace SoufflePet.Plugins.QqBot;

/// <summary>群管理工具：群成员列表、成员禁言与移除。写操作只对 managedGroups 里的群开放。</summary>
public sealed partial class QqBotPlugin
{
    private const int MemberListMaxCount = 200;

    private void RegisterGroupTools(ICollection<AIFunction> tools)
    {
        tools.Add(AIFunctionFactory.Create(
            GroupMemberListAsync,
            "qqbot_group_member_list",
            "List members of a QQ group via the official bot API (requires the group member list capability)."));

        if (_managedGroups.Count == 0) return;

        tools.Add(AIFunctionFactory.Create(
            BanGroupMemberAsync,
            "qqbot_group_ban_member",
            "Mute or unmute a member in a managed QQ group. Requires the bot to be a group admin."));

        tools.Add(AIFunctionFactory.Create(
            KickGroupMemberAsync,
            "qqbot_group_kick_member",
            "Remove a member from a managed QQ group. Requires the bot to be a group admin with remove-member permission."));
    }

    private async Task<string> GroupMemberListAsync(
        [Description("Group openid (group_openid)")] string groupId,
        [Description("Target number of members to return, default 50, max 200; whole API pages are returned so a single page may exceed this value")] int count = 50,
        [Description("Pagination cursor returned by a previous call; leave empty for the first page")] string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var group = RequireGroupId(groupId);
        var limit = Math.Clamp(count, 1, MemberListMaxCount);
        var api = RequireApi();

        var (members, next) = await CollectMemberPagesAsync(
                cursor,
                limit,
                pageCursor => api.GetGroupMembersAsync(group, pageCursor, cancellationToken))
            .ConfigureAwait(false);

        var builder = new StringBuilder();
        builder.Append("群 ").Append(group).Append(" 成员（本次返回 ")
            .Append(members.Count).Append(" 人）：");
        if (members.Count == 0) builder.Append("\n（没有更多成员）");

        foreach (var member in members)
        {
            builder.Append('\n')
                .Append(member.MemberOpenId)
                .Append(" | ")
                .Append(member.Username.Length == 0 ? "（无昵称）" : member.Username)
                .Append(" | ")
                .Append(FormatRole(member.Role));
            if (member.Bot) builder.Append(" | 机器人");
        }

        if (next.Length > 0)
            builder.Append("\n还有更多成员，可用 cursor 参数继续拉取：").Append(next);

        return builder.ToString();
    }

    /// <summary>
    /// 按整页拉取成员：官方接口每页最多 30 条且 next_cursor 指向整页之后，
    /// 因此不能在页中间截断后继续使用该页的 next_cursor，否则会跳过被截断的成员。
    /// </summary>
    internal static async Task<(List<QqGroupMember> Members, string Next)> CollectMemberPagesAsync(
        string? cursor,
        int limit,
        Func<string?, Task<QqGroupMemberPage>> fetchPage)
    {
        var members = new List<QqGroupMember>();
        var next = cursor?.Trim() ?? string.Empty;
        while (members.Count < limit)
        {
            var page = await fetchPage(next).ConfigureAwait(false);
            if (page.Members.Count == 0)
            {
                next = page.NextCursor;
                break;
            }

            // 加上这一页会超过目标数量时停在页边界，保留指向该页开头的 next。
            // 第一页即使超过 limit 也整页返回，作为页大小下限。
            if (members.Count > 0 && members.Count + page.Members.Count > limit) break;

            members.AddRange(page.Members);
            next = page.NextCursor;
            if (next.Length == 0) break;
        }

        return (members, next);
    }

    private async Task<string> BanGroupMemberAsync(
        [Description("Group openid (group_openid)")] string groupId,
        [Description("Target member openid (member_openid)")] string memberOpenId,
        [Description("Mute duration in seconds; 0 or negative unmutes the member; max 30 days")] int durationSeconds,
        CancellationToken cancellationToken = default)
    {
        var group = RequireManagedGroup(groupId);
        var member = RequireMemberId(memberOpenId);
        var api = RequireApi();

        var seconds = await api
            .SetMemberMuteAsync(group, member, durationSeconds, cancellationToken)
            .ConfigureAwait(false);

        if (seconds == 0)
        {
            Context.Logger.LogInformation("已解除 QQ 群 {Group} 成员 {Member} 的禁言", group, member);
            return $"已解除群 {group} 成员 {member} 的禁言。";
        }

        var minutes = Math.Round(seconds / 60d, 1);
        Context.Logger.LogInformation(
            "已禁言 QQ 群 {Group} 成员 {Member} {Seconds} 秒", group, member, seconds);
        return $"已禁言群 {group} 成员 {member}，时长 {seconds} 秒（约 {minutes} 分钟）。";
    }

    private async Task<string> KickGroupMemberAsync(
        [Description("Group openid (group_openid)")] string groupId,
        [Description("Target member openid (member_openid)")] string memberOpenId,
        CancellationToken cancellationToken = default)
    {
        var group = RequireManagedGroup(groupId);
        var member = RequireMemberId(memberOpenId);
        var api = RequireApi();

        await api.RemoveGroupMembersAsync(group, [member], cancellationToken).ConfigureAwait(false);

        Context.Logger.LogInformation("已将成员 {Member} 移出 QQ 群 {Group}", member, group);
        return $"已将成员 {member} 移出群 {group}。";
    }

    private QqApiClient RequireApi()
        => _api ?? throw new InvalidOperationException(
            "QQ 机器人尚未配置 appId / clientSecret，无法调用群管理接口。");

    private static string RequireGroupId(string? groupId)
    {
        var value = groupId?.Trim() ?? string.Empty;
        if (value.Length == 0) throw new ArgumentException("需要提供群 openid。", nameof(groupId));
        return value;
    }

    private static string RequireMemberId(string? memberOpenId)
    {
        var value = memberOpenId?.Trim() ?? string.Empty;
        if (value.Length == 0) throw new ArgumentException("需要提供成员 openid。", nameof(memberOpenId));
        return value;
    }

    private string RequireManagedGroup(string? groupId)
    {
        var group = RequireGroupId(groupId);
        if (_managedGroups.Count == 0)
            throw new InvalidOperationException("未配置 managedGroups，群管理写操作未开放。");
        if (!_managedGroups.Contains(group))
            throw new InvalidOperationException($"群 {group} 不在 managedGroups 列表里，禁止执行群管理操作。");
        return group;
    }

    private static string FormatRole(string role)
        => role.ToLowerInvariant() switch
        {
            "owner" => "群主",
            "admin" => "管理员",
            "member" => "成员",
            _ => role.Length == 0 ? "未知角色" : role,
        };
}
