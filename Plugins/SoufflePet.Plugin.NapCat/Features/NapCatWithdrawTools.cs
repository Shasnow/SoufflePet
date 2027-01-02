// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace SoufflePet.Plugins.NapCat.Features;

/// <summary>把撤回能力注册成宿主可调用的 AI 工具。</summary>
internal sealed class NapCatWithdrawTools
{
    private readonly NapCatMessageWithdraw _withdraw;

    public NapCatWithdrawTools(NapCatMessageWithdraw withdraw) => _withdraw = withdraw;

    /// <summary>向宿主的工具集合注册撤回消息工具。</summary>
    public void Register(ICollection<AIFunction> tools)
    {
        tools.Add(AIFunctionFactory.Create(
            WithdrawAsync,
            "qq_withdraw_message",
            "Withdraw a QQ message: your own messages can be withdrawn within 2 minutes, while group admins / owners have no time limit for their own messages; "
            + "in group chats, a bot that is an admin can withdraw other regular members' messages (no time limit), "
            + "but cannot withdraw messages from the group owner or admins."));
    }

    private Task<string> WithdrawAsync(
        [Description("Id of the message to withdraw; when empty, withdraws your latest message in that conversation")]
        string? messageId = null,
        [Description("Conversation id, e.g. group:12345 or private:777; required when messageId is empty")]
        string? conversationId = null,
        CancellationToken cancellationToken = default)
        => _withdraw.WithdrawAsync(messageId, conversationId, cancellationToken);
}
