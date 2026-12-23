// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Serilog;

namespace SoufflePet.Core.Conversation;

/// <summary>
/// 单个会话的上下文状态存储：<c>state.json</c> 里的上下文策略/水位 + <c>summary.md</c> 摘要正文。
/// 与对话记录（<see cref="TranscriptStore" />）分开：对话记录只追加/截断，这里只存"怎么派生上下文"。
/// </summary>
public sealed class ConversationStateStore
{
    private static readonly ILogger Logger = Log.ForContext<ConversationStateStore>();

    private readonly Lock _gate = new();
    private string _root;
    private string _summaryPath;
    private int _contextStartTurn;
    private int _summaryCoversThroughTurn;
    private string? _summary;
    private int? _contextInputTokens;
    private int? _contextEstimateAtCount;
    /// <summary>与实测值同源的上下文分项（落盘在 state.json）：重启后据此恢复「上下文构成」。</summary>
    private IReadOnlyList<PromptPart>? _contextParts;

    public ConversationStateStore(string sessionDirectory)
    {
        _root = Path.GetFullPath(sessionDirectory);
        _summaryPath = Path.Combine(_root, "summary.md");
        LoadState();
        LoadSummary();
    }

    /// <summary>会话目录。</summary>
    public string SessionDirectory => _root;

    private void EnsureDirectory()
    {
        try
        {
            if (!Directory.Exists(_root)) Directory.CreateDirectory(_root);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "create session directory failed path={Path}", _root);
        }
    }

    /// <summary>把之后的落盘指向新的会话目录（草稿切换工作区时用）。</summary>
    public void Repoint(string root)
    {
        string target;
        try
        {
            target = Path.GetFullPath(root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        lock (_gate)
        {
            if (string.Equals(_root, target, StringComparison.OrdinalIgnoreCase)) return;
            _root = target;
            _summaryPath = Path.Combine(target, "summary.md");
        }
    }

    // ===== 上下文策略 =====

    /// <summary>当前上下文策略（从第几轮之后进入上下文、摘要覆盖到第几轮）。</summary>
    public ContextPolicy ContextPolicy => new(_contextStartTurn, _summaryCoversThroughTurn);

    /// <summary>持久化上下文策略（与摘要正文分开：正文在 summary.md）。</summary>
    public void SaveContextPolicy(ContextPolicy policy)
    {
        int start;
        int covers;
        lock (_gate)
        {
            _contextStartTurn = Math.Max(0, policy.StartTurn);
            _summaryCoversThroughTurn = Math.Max(0, policy.SummaryCoversThroughTurn);
            start = _contextStartTurn;
            covers = _summaryCoversThroughTurn;
        }

        SessionStateFile.Update(_root, state =>
        {
            state.ContextStartTurn = start;
            state.SummaryCoversThroughTurn = covers;
        });
    }

    /// <summary>
    /// /clear：从当前用户轮数之后重新开始上下文并清空摘要与水位，一次落盘。
    /// 对话记录不动，界面/磁盘历史保留。
    /// </summary>
    public void ClearContext(int totalUserTurns)
    {
        int start;
        lock (_gate)
        {
            _contextStartTurn = Math.Max(0, totalUserTurns);
            _summaryCoversThroughTurn = 0;
            _summary = null;
            _contextInputTokens = null;
            _contextEstimateAtCount = null;
            _contextParts = null;
            start = _contextStartTurn;
        }

        SessionStateFile.Update(_root, state =>
        {
            state.ContextStartTurn = start;
            state.SummaryCoversThroughTurn = 0;
            state.ContextInputTokens = null;
            state.ContextEstimateAtCount = null;
            state.ContextParts = null;
        });
        DeleteSummaryFile();
    }

    // ===== 摘要 =====

    /// <summary>
    /// 之前压缩出的上下文摘要（带 <c>&lt;conversation_summary&gt;</c> 标记的整块文本，可直接挂进请求历史）；
    /// 重启后据此重建请求历史的前缀，避免摘要丢失。落盘的是纯 Markdown 正文，标记在读写时补上。
    /// </summary>
    public string? Summary => _summary;

    /// <summary>
    /// 写入/覆盖压缩摘要（<c>summary.md</c>）：文件里存的就是这段 Markdown 原文；
    /// 空文本等同于清除。
    /// </summary>
    public void SaveSummary(string summary)
    {
        summary = summary.Trim();
        if (summary.Length == 0)
        {
            ClearSummary();
            return;
        }

        lock (_gate) _summary = ContextCompaction.WrapSummary(summary);
        try
        {
            EnsureDirectory();
            File.WriteAllText(_summaryPath, summary);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "save context summary failed");
        }
    }

    /// <summary>清除压缩摘要（删除 summary.md 并把摘要覆盖轮次置 0，保留 StartTurn）。</summary>
    public void ClearSummary()
    {
        lock (_gate)
        {
            _summary = null;
            _summaryCoversThroughTurn = 0;
        }

        SessionStateFile.Update(_root, state => state.SummaryCoversThroughTurn = 0);
        DeleteSummaryFile();
    }

    private void DeleteSummaryFile()
    {
        try
        {
            if (File.Exists(_summaryPath)) File.Delete(_summaryPath);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "clear context summary failed");
        }
    }

    private void LoadSummary()
    {
        try
        {
            if (!File.Exists(_summaryPath)) return;
            var text = File.ReadAllText(_summaryPath).Trim();
            if (text.Length > 0) _summary = ContextCompaction.WrapSummary(text);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "load context summary failed");
        }
    }

    // ===== 上下文水位 =====

    /// <summary>
    /// 服务端实测的上下文占用 token 数（会话目录的 <c>state.json</c>）：重启后恢复水位。
    /// 历史被压缩或按轮数丢弃后它就不再对应现有上下文，由会话负责清除。
    /// </summary>
    public int? ContextInputTokens
    {
        get
        {
            lock (_gate) return _contextInputTokens;
        }
    }

    /// <summary>
    /// 记录上下文水位：服务端实测值、产生它时那一版请求的估算总量与同源分项一起写。
    /// 两个值都为 null 表示清空，与已有值完全相同时不重复写盘。
    /// </summary>
    public void SaveContextUsage(int? tokens, int? estimateAtCount, IReadOnlyList<PromptPart>? parts = null)
    {
        var input = tokens is > 0 ? tokens : null;
        var estimate = input is not null && estimateAtCount is > 0 ? estimateAtCount : null;
        var savedParts = input is not null && parts is { Count: > 0 } ? parts : null;

        lock (_gate)
        {
            if (_contextInputTokens == input && _contextEstimateAtCount == estimate
                && PartsEqual(_contextParts, savedParts)) return;
            _contextInputTokens = input;
            _contextEstimateAtCount = estimate;
            _contextParts = savedParts;
        }

        SessionStateFile.Update(_root, state =>
        {
            state.ContextInputTokens = input;
            state.ContextEstimateAtCount = estimate;
            state.ContextParts = savedParts is null ? null : [.. savedParts];
        });
    }

    /// <summary>产生已落盘实测值时同一版请求的本地估算总量。</summary>
    public int? ContextEstimateAtCount
    {
        get
        {
            lock (_gate) return _contextEstimateAtCount;
        }
    }

    /// <summary>与已落盘实测值同源的上下文分项。</summary>
    public IReadOnlyList<PromptPart>? ContextParts
    {
        get
        {
            lock (_gate) return _contextParts;
        }
    }

    private void LoadState()
    {
        var state = SessionStateFile.Read(_root);
        _contextStartTurn = Math.Max(0, state.ContextStartTurn ?? 0);
        _summaryCoversThroughTurn = Math.Max(0, state.SummaryCoversThroughTurn ?? 0);
        _contextInputTokens = state.ContextInputTokens;
        _contextEstimateAtCount = state.ContextEstimateAtCount;
        _contextParts = state.ContextParts;
    }

    private static bool PartsEqual(IReadOnlyList<PromptPart>? left, IReadOnlyList<PromptPart>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Count != right.Count) return false;

        for (var i = 0; i < left.Count; i++)
        {
            if (left[i] is not { } a || right[i] is not { } b) return false;
            if (a.Kind != b.Kind || a.Tokens != b.Tokens || a.Items.Count != b.Items.Count) return false;
            for (var j = 0; j < a.Items.Count; j++)
                if (a.Items[j] != b.Items[j]) return false;
        }

        return true;
    }
}
