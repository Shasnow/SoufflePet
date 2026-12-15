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
            "读取指定 QQ 群的成员列表，用于确认要操作的对象。"));

        if (!_config.HasManagedGroups) return;

        tools.Add(AIFunctionFactory.Create(
            BanMemberAsync,
            "qq_group_ban_member",
            "在指定 QQ 群里禁言某个成员；durationSeconds 填 0 或负数表示解除禁言。"));

        tools.Add(AIFunctionFactory.Create(
            SetWholeBanAsync,
            "qq_group_ban_all",
            "开启或关闭指定 QQ 群的全员禁言。"));

        tools.Add(AIFunctionFactory.Create(
            KickMemberAsync,
            "qq_group_kick_member",
            "把指定 QQ 群的某个成员移出群。"));

        tools.Add(AIFunctionFactory.Create(
            SetCardAsync,
            "qq_group_set_card",
            "修改指定 QQ 群中某个成员的群名片。"));
    }

    private Task<string> BanMemberAsync(
        [Description("群号")] long groupId,
        [Description("要禁言的成员 QQ 号")]
        long userId,
        [Description("禁言时长（秒），最长 2592000（30 天）；填 0 或负数表示解除禁言")]
        int durationSeconds,
        CancellationToken cancellationToken = default)
        => _admin.BanMemberAsync(groupId, userId, durationSeconds, cancellationToken);

    private Task<string> SetWholeBanAsync(
        [Description("群号")] long groupId,
        [Description("true 开启全员禁言，false 关闭")]
        bool enable,
        CancellationToken cancellationToken = default)
        => _admin.SetWholeBanAsync(groupId, enable, cancellationToken);

    private Task<string> KickMemberAsync(
        [Description("群号")] long groupId,
        [Description("要移出群的成员 QQ 号")]
        long userId,
        [Description("是否同时拒绝该成员再次加群，默认 false")]
        bool rejectAddRequest = false,
        CancellationToken cancellationToken = default)
        => _admin.KickMemberAsync(groupId, userId, rejectAddRequest, cancellationToken);

    private Task<string> SetCardAsync(
        [Description("群号")] long groupId,
        [Description("要修改群名片的成员 QQ 号")]
        long userId,
        [Description("新的群名片；留空表示清空")]
        string card,
        CancellationToken cancellationToken = default)
        => _admin.SetCardAsync(groupId, userId, card, cancellationToken);

    private Task<string> MemberListAsync(
        [Description("群号")] long groupId,
        [Description("本次最多返回多少名成员，默认 50，上限 2000")]
        int count = 50,
        [Description("从第几名成员开始返回（从 0 开始），默认 0；用于翻页")]
        int offset = 0,
        CancellationToken cancellationToken = default)
        => _admin.GetMemberListAsync(groupId, count, offset, cancellationToken);
}
