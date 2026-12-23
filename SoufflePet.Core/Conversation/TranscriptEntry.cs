// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Conversation;

/// <summary>对话记录的角色常量（与落盘 JSONL 的 Role 字段一致）。</summary>
public static class TranscriptRoles
{
    public const string User = "user";
    public const string Assistant = "assistant";

    /// <summary>工具调用记录（参与检索；启动时按标准 tool 消息重建请求上下文）。</summary>
    public const string Tool = "tool";
}

/// <summary>恢复界面/上下文用的一轮历史对话；工具记录的 CallId / ToolName / Arguments / Result 用于重建请求上下文。</summary>
public readonly record struct TranscriptEntry(
    DateTimeOffset Time,
    string Role,
    string Text,
    string? CallId = null,
    string? ToolName = null,
    string? Arguments = null,
    string? Result = null,
    string? Reasoning = null,
    string? Display = null,
    bool IsPlatformNotice = false,
    string? RequestText = null,
    long? InputTokens = null,
    long? OutputTokens = null,
    long? CachedInputTokens = null,
    string? Model = null,
    string? Label = null,
    IReadOnlyList<ChatFileDiffState>? Diffs = null,
    ChatToolRefState? Ref = null);

/// <summary>截断对话的结果：删除的记录数、目标轮用户文本（回填草稿）、是否未找到与截断后剩余的用户轮数。</summary>
public readonly record struct TranscriptCutResult(
    int RemovedCount,
    string? UserText,
    bool NotFound,
    int RemainingUserTurns = 0);

/// <summary>分页读取结果：一页轮次记录，以及该方向上是否还有更早内容。</summary>
public readonly record struct TranscriptPage(IReadOnlyList<TranscriptEntry> Turns, bool HasMore);
