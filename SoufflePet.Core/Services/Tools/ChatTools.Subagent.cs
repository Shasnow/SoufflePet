// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.ComponentModel;

namespace SoufflePet.Core.Services.Tools;

/// <summary>
/// 子代理工具：子代理运行在独立子会话里。subagent 创建后立即返回，
/// wait_agent 等待结果，send_message 继续给它派活。
/// </summary>
public sealed partial class ChatTools
{
    private Task<string> SpawnSubagent(
        [Description("Full prompt for the subagent: state the goal, scope and expected return format")]
        string prompt,
        [Description("One-line summary of the subagent task, used as the sub-session title and tool bubble label")]
        string description,
        [Description("Subagent name (optional; lets you refer to it by name later)")]
        string? name = null,
        [Description("Model key for the subagent (optional; empty reuses the parent conversation's model)")]
        string? modelKey = null,
        CancellationToken cancellationToken = default) =>
        _subagents.SpawnAsync(new SubagentRequest(prompt, description, name, modelKey), cancellationToken);

    private Task<string> WaitForAgent(
        [Description("Subagent name or conversation id to wait for (optional; empty waits for all direct subagents)")]
        string? agent = null,
        [Description("Maximum wait in seconds, default 30, allowed range 10-3600")]
        int timeoutSeconds = 30,
        CancellationToken cancellationToken = default) =>
        _subagents.WaitAsync(agent, timeoutSeconds, cancellationToken);

    private Task<string> SendMessageToAgent(
        [Description("Subagent name or conversation id")]
        string agent,
        [Description("Message to send to the subagent; queued while it is running")]
        string message,
        CancellationToken cancellationToken = default) =>
        _subagents.SendAsync(agent, message, cancellationToken);
}
