// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Services.Tools;

/// <summary>
/// 当前工具调用/会话的异步上下文：调用 id、会话目录与 id、本轮检查点、本次调用记录的文件差异。
/// 工具（文件编辑等）记录副作用时据此把结果带回对应的工具事件，不依赖会话对象。
/// </summary>
internal static class ToolInvocationContext
{
    private static readonly AsyncLocal<string?> Holder = new();
    private static readonly AsyncLocal<string?> SessionDirectoryHolder = new();
    private static readonly AsyncLocal<string?> SessionIdHolder = new();
    private static readonly AsyncLocal<TurnCheckpoint?> CheckpointHolder = new();
    private static readonly AsyncLocal<List<Conversation.ChatFileDiffState>?> DiffsHolder = new();

    /// <summary>当前工具调用 id；不在工具调用内时为空字符串。</summary>
    public static string CurrentCallId => Holder.Value ?? string.Empty;

    /// <summary>当前会话的落盘目录：检查点、tool-results 等会话级数据都写到这里。</summary>
    public static string? SessionDirectory => SessionDirectoryHolder.Value;

    /// <summary>当前执行轮次所属的会话 id；不在对话轮次内时为空字符串。</summary>
    public static string CurrentSessionId => SessionIdHolder.Value ?? string.Empty;

    /// <summary>当前轮次的文件检查点；不在对话轮次内时为 null。</summary>
    public static TurnCheckpoint? CurrentCheckpoint => CheckpointHolder.Value;

    /// <summary>开始捕获本次工具调用产生的文件差异；释放时恢复上一层，捕获结果用 <see cref="TakeDiffs" /> 取走。</summary>
    public static IDisposable BeginDiffCapture()
    {
        var previous = DiffsHolder.Value;
        DiffsHolder.Value = [];
        return new DiffScope(previous);
    }

    /// <summary>记录本次调用产生的文件差异（没有在捕获范围内时静默忽略）。</summary>
    public static void RecordDiff(Conversation.ChatFileDiffState diff)
    {
        if (DiffsHolder.Value is not { } list) return;
        if (diff.Hunks.Count == 0 && !diff.Truncated) return;
        list.Add(diff);
    }

    /// <summary>取走本次调用捕获到的文件差异；没有时返回 null。</summary>
    public static IReadOnlyList<Conversation.ChatFileDiffState>? TakeDiffs() =>
        DiffsHolder.Value is { Count: > 0 } list ? [.. list] : null;

    /// <summary>在指定工具调用上下文中执行后续异步流程；释放返回值后恢复上一层设置。</summary>
    public static IDisposable Enter(string callId)
    {
        var previous = Holder.Value;
        Holder.Value = callId;
        return new Scope(previous);
    }

    /// <summary>设置当前会话的落盘目录；释放返回值后恢复。</summary>
    public static IDisposable EnterSessionDirectory(string? directory)
    {
        var previous = SessionDirectoryHolder.Value;
        SessionDirectoryHolder.Value = string.IsNullOrWhiteSpace(directory) ? null : directory;
        return new SessionDirectoryScope(previous);
    }

    /// <summary>标记当前异步流程属于哪个会话；释放返回值后恢复。</summary>
    public static IDisposable EnterSession(string? sessionId)
    {
        var previous = SessionIdHolder.Value;
        SessionIdHolder.Value = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        return new SessionScope(previous);
    }

    /// <summary>设置当前轮次的文件检查点；释放返回值后恢复。</summary>
    public static IDisposable EnterCheckpoint(TurnCheckpoint? checkpoint)
    {
        var previous = CheckpointHolder.Value;
        CheckpointHolder.Value = checkpoint;
        return new CheckpointScope(previous);
    }

    private sealed class Scope(string? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Holder.Value = previous;
        }
    }

    private sealed class SessionDirectoryScope(string? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            SessionDirectoryHolder.Value = previous;
        }
    }

    private sealed class SessionScope(string? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            SessionIdHolder.Value = previous;
        }
    }

    private sealed class CheckpointScope(TurnCheckpoint? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CheckpointHolder.Value = previous;
        }
    }

    private sealed class DiffScope(List<Conversation.ChatFileDiffState>? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            DiffsHolder.Value = previous;
        }
    }
}
