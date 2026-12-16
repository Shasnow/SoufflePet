// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.ComponentModel;

namespace SoufflePet.Core.Models;

/// <summary>ask_user 工具的问题参数：模型给出问题正文与预设选项，界面固定再附带一个自由输入项。</summary>
public sealed class AskUserQuestion
{
    [Description("The question text, one sentence")]
    public string Question { get; set; } = string.Empty;

    [Description("Preset options, 2-5 items; each is { text, description }, description optional")]
    public AskUserOption[]? Options { get; set; }
}

/// <summary>ask_user 工具的一个预设选项：文本 + 可选说明。</summary>
public sealed class AskUserOption
{
    [Description("Option text, keep it short; mark a recommended option with \"(recommended)\"")]
    public string Text { get; set; } = string.Empty;

    [Description("Optional explanation, one sentence")]
    public string? Description { get; set; }
}

/// <summary>要展示给用户的一个问题：问题正文 + 预设选项（界面会额外补一个自由输入项）。</summary>
public sealed record UserQuestion(string Text, IReadOnlyList<UserOption> Options);

/// <summary>界面上的一个选项：文本 + 可选说明（说明超长时界面截断，悬停看全文）。</summary>
public sealed record UserOption(string Text, string? Description = null);

/// <summary>用户对一个问题的回答。</summary>
public sealed record UserAnswer(string Question, string Answer);

/// <summary>
/// 一次提问请求：界面填完答案后调用 <see cref="Submit"/>，工具执行侧 await <see cref="Answered"/> 取结果；
/// 用户取消或对话被停止时结果为 null。
/// </summary>
public sealed class UserQuestionRequest
{
    private readonly TaskCompletionSource<IReadOnlyList<UserAnswer>?> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _resolved;

    public UserQuestionRequest(
        IReadOnlyList<UserQuestion> questions,
        string? sessionId = null,
        string? callId = null)
    {
        Questions = questions;
        SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        CallId = string.IsNullOrWhiteSpace(callId) ? null : callId;
    }

    public IReadOnlyList<UserQuestion> Questions { get; }

    /// <summary>发起提问的会话 id；非对话轮次内调用时为 null。</summary>
    public string? SessionId { get; }

    /// <summary>发起提问的工具调用 id；非对话轮次内调用时为 null。</summary>
    public string? CallId { get; }

    /// <summary>用户提交的答案；null 表示取消或对话被停止。</summary>
    public Task<IReadOnlyList<UserAnswer>?> Answered => _completion.Task;

    /// <summary>请求结束（提交或取消）时触发，界面据此收起提问面板。</summary>
    public event Action? Resolved;

    /// <summary>是否已经有结果；界面显示面板前用它挡掉「刚弹出就已经被取消」的请求。</summary>
    public bool IsResolved => Volatile.Read(ref _resolved) != 0;

    public void Submit(IReadOnlyList<UserAnswer> answers) => Complete(answers);

    public void Cancel() => Complete(null);

    private void Complete(IReadOnlyList<UserAnswer>? answers)
    {
        // 提交与取消可能同时发生（例如提交的瞬间按了停止），只认第一次
        if (Interlocked.Exchange(ref _resolved, 1) != 0) return;

        _completion.TrySetResult(answers);
        Resolved?.Invoke();
    }
}
