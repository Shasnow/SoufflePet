// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text;

namespace SoufflePet.Core.Chat;

/// <summary>会话回滚的结果种类；宿主据此映射桥的错误码。</summary>
public enum SessionRollbackStatus
{
    /// <summary>回滚成功。</summary>
    Ok,

    /// <summary>找不到目标轮次的检查点（旧会话、已被裁剪或参数无效）。</summary>
    NotFound,

    /// <summary>正在生成、压缩或还有排队的轮次，暂时不能回滚。</summary>
    Conflict,
}

/// <summary>
/// 一次统一回滚的结果：对话与文件一起还原。界面用 <see cref="Draft" /> 回填输入框。
/// </summary>
public sealed record SessionRollbackResult(
    SessionRollbackStatus Status,
    string Message,
    string? Draft = null,
    int RemovedMessages = 0,
    int RemovedTurns = 0,
    int RestoredFiles = 0,
    int DeletedFiles = 0,
    bool NoFileChanges = false,
    IReadOnlyList<string>? Failures = null)
{
    public bool Success => Status == SessionRollbackStatus.Ok;
}

/// <summary>命令面板里的一个可回滚检查点：序号、展示标签与说明。</summary>
public sealed record RollbackCheckpointInfo(string Id, int Ordinal, string Label, string Detail);

/// <summary>统一回滚：把某一轮提问之前的状态（对话、摘要、水位与文件）一起恢复。</summary>
public sealed partial class ChatSession
{
    /// <summary>
    /// 回滚到 <paramref name="checkpointId" /> 或 <paramref name="turnTime" /> 对应的检查点之前：
    /// 截断该轮及之后的对话、还原检查点记录的文件，并尽可能保留摘要与上下文档位。
    /// </summary>
    public Task<SessionRollbackResult> RollbackToCheckpointAsync(
        string? checkpointId,
        DateTimeOffset? turnTime,
        CancellationToken cancellationToken = default)
    {
        if (GuardRollback() is { } conflict) return Task.FromResult(conflict);

        try
        {
            var directory = SessionDirectory;
            var checkpoints = SessionCheckpoints.Load(directory);
            var target = ResolveRollbackTarget(checkpoints, checkpointId, turnTime);
            if (target is null)
                return Task.FromResult(new SessionRollbackResult(SessionRollbackStatus.NotFound,
                    checkpointId is { Length: > 0 }
                        ? $"没有找到检查点「{checkpointId}」。"
                        : "该时间点没有可回滚的检查点（旧会话不支持回滚）。"));

            if (target.Manifest.TurnTime is not { } boundary)
                return Task.FromResult(new SessionRollbackResult(SessionRollbackStatus.NotFound,
                    "这个检查点是旧版本生成的，缺少轮次时间，无法回滚对话。"));

            cancellationToken.ThrowIfCancellationRequested();

            // 先截断对话：确认目标轮仍存在后，后续文件还原才不会再遇到“找不到该轮”
            var cut = _memory.CutFromTime(boundary);
            if (cut.NotFound)
                return Task.FromResult(new SessionRollbackResult(SessionRollbackStatus.NotFound,
                    "没有找到该轮的用户消息，无法回滚。"));

            // 摘要只覆盖会话开头连续的若干轮：回滚后这段前缀仍完整时保留摘要，
            // 只有目标轮落在摘要覆盖范围内（或覆盖范围未知）才清除。
            var summaryKept = _memory.SummarySurvivesRollback(cut.RemainingUserTurns);
            if (!summaryKept) _memory.ClearSummary();

            // 摘要保留时只加载未被摘要覆盖的尾部；摘要被清除或不存在时按剩余轮次全量加载，
            // 不能沿用检查点在旧摘要下捕获的窄窗口，否则更早的轮次会从上下文与界面消失。
            var windowTurns = summaryKept && _memory.SummaryCoveredTurns is { } covered
                ? Math.Max(0, cut.RemainingUserTurns - covered)
                : 0;

            // 对话已截断：多文件还原不再响应取消，避免做到一半；逐文件失败会记入 Failures。
            var fileResult = SessionCheckpoints.Restore(
                directory, target.Id, null, CancellationToken.None);
            var noFileChanges = fileResult.CheckpointId is null;

            // 目标轮及之后的检查点已随对话一并截断，再留就会在命令面板里显示成「该轮提问已不可用」；
            // 必须在文件还原之后删除，否则还原选区会缺掉这些轮次记录的文件
            SessionCheckpoints.DropFromTurnTime(directory, boundary);

            var draft = cut.UserText ?? string.Empty;
            var removedMessages = RebuildAfterRollback(
                draft, windowTurns, target.Manifest.ContextInputTokens, boundary);

            var builder = new StringBuilder("已回滚到该轮提问之前");
            builder.Append("：删除 ").Append(removedMessages).Append(" 条消息");
            if (cut.RemovedCount > 0) builder.Append("（").Append(cut.RemovedCount).Append(" 条对话记录）");
            builder.Append("，还原 ").Append(fileResult.Restored.Count).Append(" 个文件，删除 ")
                .Append(fileResult.Deleted.Count).Append(" 个文件。");
            if (noFileChanges) builder.Append("\n该轮没有改动文件。");
            AppendFailures(builder, fileResult.Failures);

            return Task.FromResult(new SessionRollbackResult(
                SessionRollbackStatus.Ok,
                builder.ToString(),
                draft,
                removedMessages,
                cut.RemovedCount,
                fileResult.Restored.Count,
                fileResult.Deleted.Count,
                noFileChanges,
                fileResult.Failures));
        }
        finally
        {
            lock (_gate) _rollingBack = false;
            // 回滚期间排队的系统/平台轮次在历史重建完成后继续
            StartPendingTurns();
        }
    }

    /// <summary>
    /// 列出命令面板可展示的回滚目标（带轮次边界，最近在前，编号 1 为最新）；
    /// 让 `/rollback ` 的参数阶段直接给出候选，而不必先执行一次无参命令。
    /// </summary>
    public IReadOnlyList<RollbackCheckpointInfo> ListRollbackCheckpoints(int limit = 20)
    {
        if (limit <= 0) return [];

        var checkpoints = SessionCheckpoints.LoadRollbackable(SessionDirectory).Take(limit).ToList();
        if (checkpoints.Count == 0) return [];

        // 一次扫盘取回全部检查点的标题，避免逐个检查点重复反序列化整份对话文件
        var titles = _memory.FindUserTurnTexts(
            checkpoints.Select(checkpoint => checkpoint.Manifest.TurnTime.GetValueOrDefault()));
        return [.. checkpoints.Select((checkpoint, index) =>
        {
            var turnTime = checkpoint.Manifest.TurnTime.GetValueOrDefault();
            titles.TryGetValue(turnTime, out var title);
            return new RollbackCheckpointInfo(
                checkpoint.Id,
                index + 1,
                $"{index + 1}. {FormatTurnPreview(title)}",
                $"{turnTime.ToLocalTime():yyyy-MM-dd HH:mm} · {checkpoint.Manifest.Files.Count} 个文件");
        })];
    }

    /// <summary>把用户提问压成候选标签：折叠换行与连续空白，超长截断。</summary>
    private static string FormatTurnPreview(string? text, int maxLength = 28)
    {
        if (string.IsNullOrWhiteSpace(text)) return "（该轮提问已不可用）";

        var compact = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= maxLength ? compact : compact[..maxLength] + "…";
    }

    /// <summary>生成中、压缩中、还有排队轮次或已经在回滚时拒绝再次回滚，避免状态互相覆盖。</summary>
    private SessionRollbackResult? GuardRollback()
    {
        lock (_gate)
        {
            if (_disposed)
                return new SessionRollbackResult(SessionRollbackStatus.Conflict, "会话已关闭。");
            if (_generating || _compacting || _processingPending || _rollingBack
                || _pendingTurns.Count > 0)
                return new SessionRollbackResult(SessionRollbackStatus.Conflict,
                    "正在生成回复或压缩上下文，先停止当前任务再回滚。");

            _rollingBack = true;
        }

        return null;
    }

    private static StoredCheckpoint? ResolveRollbackTarget(
        IReadOnlyList<StoredCheckpoint> checkpoints,
        string? checkpointId,
        DateTimeOffset? turnTime)
    {
        if (checkpointId is { Length: > 0 })
        {
            return checkpoints.FirstOrDefault(checkpoint =>
                string.Equals(checkpoint.Id, checkpointId, StringComparison.Ordinal));
        }

        if (turnTime is { } boundary)
        {
            return checkpoints.FirstOrDefault(checkpoint =>
                checkpoint.Manifest.TurnTime == boundary);
        }

        return null;
    }

    /// <summary>
    /// 回滚后用落盘记录重建界面消息与请求历史，返回被移除的可见消息数。
    /// 草稿替换为用户提问原文；windowTurns 是当前摘要仍然有效时未被覆盖的尾部轮数
    /// （0 表示没有摘要、按剩余轮次全量加载）。
    /// 上下文水位按重建后的历史重新估算，不再直接沿用检查点记录的值——那是该轮开始时上一轮响应的
    /// 输入量，压缩后可能已被清空，沿用 null 会让下一轮完全跳过压缩。
    /// 估算只覆盖请求历史，不含系统提示词与工具定义，所以当 <paramref name="measuredInputTokens" />
    /// （服务端实测，含这两部分）不低于估算值时仍以实测为准；否则按估算显示（不标成实测）。
    /// </summary>
    private int RebuildAfterRollback(string draft, int windowTurns, int? measuredInputTokens,
        DateTimeOffset boundary)
    {
        // 先恢复窗口再重建历史：LoadRecentHistory 会按恢复后的轮数取窗口，前缀与检查点一致；
        // 水位传 null 表示未知，重建完再按历史体量重新写入
        _memory.RestoreContextWindow(windowTurns, null);

        int removedMessages;
        lock (_gate)
        {
            // 懒加载下界面只保留首页，不能再拿重建前后的数量差统计；直接数被回滚边界覆盖的已加载消息
            removedMessages = _messages.Count(message => message.Time >= boundary);
            _messages.Clear();
            _history.Clear();
            _usage = null;
            _reply = null;
            _draft = draft;
            _contextTokensFromUsage = null;
            _contextEstimateAtCount = null;
            _contextPartsEstimate = [];
            _contextPartsCounted = null;

            LoadRecentHistory();

            // 窗口轮数同步到现有历史，重启后的首次请求不会按旧水位裁剪
            _memory.SaveWindowTurns(CountHistoryUserTurns());
        }

        // 带引用的工具结果重建时只是空占位，正文要等发请求前才读盘；先补全再估算，
        // 否则大段文件内容会被算成 0，水位明显偏低
        ResolveLazyToolResults();

        int? measuredUsage;
        lock (_gate)
        {
            // 估算漏掉系统提示词与工具定义（不在请求历史里，体积却不小），检查点里的实测值包含它们。
            // 实测不低于本地估算时用实测（更接近真实请求量）；本地估算更大时仍按估算显示，
            // 但**不能**混进实测字段——否则界面会把带误差的估算当成精确值展示。
            var estimate = TokenEstimator.EstimateMessages(_history);
            measuredUsage = measuredInputTokens is { } measured && measured >= estimate ? measured : null;

            _contextTokensFromUsage = measuredUsage;
            // 分项已经对不上重建后的历史：历史体量先单独成一条估算分项，下一次组装请求时再补齐
            List<PromptPart> parts = [];
            if (measuredUsage is null && estimate > 0)
                parts.Add(new PromptPart(ContextPartKinds.Chat, estimate,
                    [new PromptPartItem("重建后的历史", null, estimate)]));
            _contextPartsEstimate = parts;
            _contextEstimateAtCount = null;
            _contextPartsCounted = null;
        }

        // 只落盘服务端实测值；估算值等下一次请求组装时重建，重启后不会被当成精确值
        _memory.SaveContextUsage(measuredUsage, null);

        ChatMessageState[] messages;
        ChatUsageState? usage;
        ChatContextUsageState? contextUsage;
        string draftValue;
        lock (_gate)
        {
            messages = [.. _messages.Select(message => message.ToState())];
            usage = _usage;
            contextUsage = ContextUsageLocked();
            draftValue = _draft;
        }

        Emit(new ChatOpSessionReset(draftValue, messages, usage, contextUsage));
        RaiseSummary();
        return removedMessages;
    }

    private static void AppendFailures(StringBuilder builder, IReadOnlyList<string> failures)
    {
        if (failures.Count == 0) return;

        builder.Append("\n失败 ").Append(failures.Count).Append(" 个文件：");
        foreach (var failure in failures.Take(10)) builder.Append("\n- ").Append(failure);
        if (failures.Count > 10)
            builder.Append("\n- …（另有 ").Append(failures.Count - 10).Append(" 个）");
    }
}
