// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace SoufflePet.Plugins.NapCat.Features;

/// <summary>把撤回能力注册成宿主可调用的 AI 工具。</summary>
internal sealed class NapCatRecallTools
{
    private readonly NapCatMessageRecall _recall;

    public NapCatRecallTools(NapCatMessageRecall recall) => _recall = recall;

    /// <summary>向宿主的工具集合注册撤回消息工具。</summary>
    public void Register(ICollection<AIFunction> tools)
    {
        tools.Add(AIFunctionFactory.Create(
            RecallAsync,
            "qq_recall_message",
            "撤回一条 QQ 消息：自己发送的消息 2 分钟内可以撤回，群管理员 / 群主撤回自己的消息不受时间限制；"
            + "群聊里机器人是管理员时可以撤回其他普通成员的消息（不限发送时间），"
            + "但撤不了群主与管理员的消息。"));
    }

    private Task<string> RecallAsync(
        [Description("要撤回的消息 id；留空时撤回自己在该会话最近发送的一条消息")]
        string? messageId = null,
        [Description("会话 id，形如 group:12345 或 private:777；messageId 留空时必填")]
        string? conversationId = null,
        CancellationToken cancellationToken = default)
        => _recall.RecallAsync(messageId, conversationId, cancellationToken);
}
