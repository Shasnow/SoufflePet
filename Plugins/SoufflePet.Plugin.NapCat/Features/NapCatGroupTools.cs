// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SoufflePet.Plugins.NapCat.Configuration;

namespace SoufflePet.Plugins.NapCat.Features;

/// <summary>把群能力注册成宿主可调用的 AI 工具：成员列表始终可用，管理类工具仅在配置了可管理群时提供。</summary>
internal sealed class NapCatGroupTools
{
    private readonly NapCatGroupAdmin _admin;
    private readonly NapCatConfig _config;

    public NapCatGroupTools(NapCatGroupAdmin admin, NapCatConfig config)
    {
        _admin = admin;
        _config = config;
    }

    /// <summary>向宿主的工具集合注册群工具。</summary>
    public void Register(ICollection<AIFunction> tools)
    {
        // 成员列表是只读查询，不需要管理权限，任何群都可以查，用于确认要操作的对象
        tools.Add(AIFunctionFactory.Create(
            MemberListAsync,
            "qq_group_member_list",
            "List the members of a QQ group; use it to identify the target of an operation."));

        if (!_config.HasManagedGroups) return;

        tools.Add(AIFunctionFactory.Create(
            BanMemberAsync,
            "qq_group_ban_member",
            "Mute a member in a QQ group; set durationSeconds to 0 or a negative value to lift the mute."));

        tools.Add(AIFunctionFactory.Create(
            SetWholeBanAsync,
            "qq_group_ban_all",
            "Turn whole-group mute on or off for a QQ group."));

        tools.Add(AIFunctionFactory.Create(
            KickMemberAsync,
            "qq_group_kick_member",
            "Remove a member from a QQ group."));

        tools.Add(AIFunctionFactory.Create(
            SetCardAsync,
            "qq_group_set_card",
            "Change a member's group card in a QQ group."));
    }

    private Task<string> BanMemberAsync(
        [Description("Group number")] long groupId,
        [Description("QQ number of the member to mute")]
        long userId,
        [Description("Mute duration in seconds, max 2592000 (30 days); 0 or a negative value lifts the mute")]
        int durationSeconds,
        CancellationToken cancellationToken = default)
        => _admin.BanMemberAsync(groupId, userId, durationSeconds, cancellationToken);

    private Task<string> SetWholeBanAsync(
        [Description("Group number")] long groupId,
        [Description("true turns whole-group mute on, false turns it off")]
        bool enable,
        CancellationToken cancellationToken = default)
        => _admin.SetWholeBanAsync(groupId, enable, cancellationToken);

    private Task<string> KickMemberAsync(
        [Description("Group number")] long groupId,
        [Description("QQ number of the member to remove")]
        long userId,
        [Description("Whether to also reject the member's future join requests, default false")]
        bool rejectAddRequest = false,
        CancellationToken cancellationToken = default)
        => _admin.KickMemberAsync(groupId, userId, rejectAddRequest, cancellationToken);

    private Task<string> SetCardAsync(
        [Description("Group number")] long groupId,
        [Description("QQ number of the member whose card to change")]
        long userId,
        [Description("New group card; leave empty to clear it")]
        string card,
        CancellationToken cancellationToken = default)
        => _admin.SetCardAsync(groupId, userId, card, cancellationToken);

    private Task<string> MemberListAsync(
        [Description("Group number")] long groupId,
        [Description("Maximum number of members to return, default 50, max 2000")]
        int count = 50,
        [Description("Index of the first member to return (0-based), default 0; used for paging")]
        int offset = 0,
        CancellationToken cancellationToken = default)
        => _admin.GetMemberListAsync(groupId, count, offset, cancellationToken);
}
