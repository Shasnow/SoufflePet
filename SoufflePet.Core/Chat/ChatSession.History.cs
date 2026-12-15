// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SoufflePet.Core.Chat;

/// <summary>历史恢复、上下文窗口与压缩。</summary>
public sealed partial class ChatSession
{
    // ===== 历史与请求上下文 =====

    /// <summary>启动时把最近几轮对话（含工具调用记录）恢复到界面与请求历史里。</summary>
    private void LoadRecentHistory()
    {
        _pendingToolResults.Clear();
        var recent = _memory.RecentTurns(RestoreWindowTurns(), includeTools: true);
        if (recent.Count == 0)
        {
            AttachLoadedSummary();
            return;
        }

        void AddReasoning(string? reasoning, DateTimeOffset time)
        {
            if (string.IsNullOrEmpty(reasoning)) return;
            _messages.Add(NewMessage(ChatMessageKinds.Reasoning, reasoning,
                expanded: false, reasoningDone: true, time: time));
        }

        string? pendingAssistantText = null;

        for (var i = 0; i < recent.Count; i++)
        {
            var turn = recent[i];
            if (turn.InputTokens is { } accumulatedInput)
            {
                _usage = new ChatUsageState(
                    (_usage?.InputTokens ?? 0) + accumulatedInput,
                    (_usage?.OutputTokens ?? 0) + (turn.OutputTokens ?? 0),
                    (_usage?.CachedInputTokens ?? 0) + (turn.CachedInputTokens ?? 0),
                    turn.Model,
                    turn.Time);
            }

            if (string.Equals(turn.Role, ChatMemory.ToolRole, StringComparison.OrdinalIgnoreCase))
            {
                // 结果来自文件内容时内存里只有引用：请求历史先留空占位，
                // 真正要发请求前再按引用重读完整正文（ResolveLazyToolResults），避免打开会话时同步读盘
                var toolMessage = AddToolHistory(turn.CallId, turn.ToolName, turn.Arguments,
                    turn.Result ?? string.Empty, turn.Text, turn.Reasoning, pendingAssistantText);
                if (turn.Ref is not null && toolMessage is not null && !string.IsNullOrEmpty(turn.CallId))
                    _pendingToolResults.Add(new PendingToolResult(toolMessage, turn.CallId, turn));
                pendingAssistantText = null;
                AddReasoning(turn.Reasoning, turn.Time);

                var bubble = NewMessage(
                    ChatMessageKinds.Tool,
                    TruncateToolText(turn.Text),
                    expanded: false,
                    time: turn.Time,
                    tool: new ChatToolState(turn.ToolName ?? string.Empty, turn.Arguments ?? string.Empty,
                        turn.Result ?? string.Empty,
                        turn.Label ?? ToolDisplay.Describe(turn.ToolName, turn.Arguments),
                        turn.Diffs, turn.Ref));
                if (turn.InputTokens is { } toolInput)
                    bubble.Usage = new ChatUsageState(toolInput, turn.OutputTokens ?? 0,
                        turn.CachedInputTokens ?? 0, turn.Model, turn.Time);
                _messages.Add(bubble);

                // 展示文件的调用落盘后只剩工具记录：按参数与结果把当时插在工具气泡之后的文件气泡补回来
                if (ChatFileService.RestoreShownFile(turn.ToolName, turn.Arguments, turn.Result, _workspacePath)
                    is { } shown)
                {
                    _messages.Add(NewMessage(
                        ChatMessageKinds.Attachment,
                        string.Empty,
                        time: turn.Time,
                        attachment: new ChatAttachmentState(
                            NewMessageId("att"),
                            shown.FileName,
                            shown.FilePath,
                            shown.IsImage,
                            null,
                            File.Exists(shown.FilePath) ? new FileInfo(shown.FilePath).Length : null)));
                }

                continue;
            }

            var isUser = string.Equals(turn.Role, ChatMemory.UserRole, StringComparison.OrdinalIgnoreCase);
            var isPlatformNotice = isUser && turn.IsPlatformNotice;
            var bubbleText = turn.Display ?? turn.Text;

            var mergesIntoNextTool = !isUser
                && string.IsNullOrEmpty(turn.Reasoning)
                && i + 1 < recent.Count
                && string.Equals(recent[i + 1].Role, ChatMemory.ToolRole, StringComparison.OrdinalIgnoreCase);

            if (mergesIntoNextTool)
            {
                pendingAssistantText = turn.Text;
            }
            else if (!isUser && !string.IsNullOrEmpty(turn.Reasoning))
            {
                _history.Add(new ChatMessage(ChatRole.Assistant,
                    [new TextReasoningContent(turn.Reasoning), new TextContent(turn.Text)]));
                AddReasoning(turn.Reasoning, turn.Time);
            }
            else
            {
                var historyText = isUser ? turn.RequestText ?? turn.Text : turn.Text;
                _history.Add(new ChatMessage(isUser ? ChatRole.User : ChatRole.Assistant, historyText));
            }

            var kind = isPlatformNotice ? ChatMessageKinds.Notice
                : isUser ? ChatMessageKinds.User
                : ChatMessageKinds.Assistant;
            var restored = NewMessage(kind, DisplayText(bubbleText), time: turn.Time,
                // 只有系统/平台提醒需要「查看原文」：普通用户消息的原始文本就是正文（还可能带 @绝对路径），不必再下发一份
                rawText: isPlatformNotice ? turn.Text : null);
            if (!isUser && turn.InputTokens is { } input)
                restored.Usage = new ChatUsageState(input, turn.OutputTokens ?? 0,
                    turn.CachedInputTokens ?? 0, turn.Model, turn.Time);
            _messages.Add(restored);
        }

        AttachLoadedSummary();
    }

    /// <summary>重启后把落盘的压缩摘要挂回请求历史的开头，保证摘要不随窗口重建而丢失。</summary>
    private void AttachLoadedSummary()
    {
        if (string.IsNullOrWhiteSpace(_memory.Summary)) return;

        var rebuilt = ContextCompaction.AttachSummary(_history, _memory.Summary);
        _history.Clear();
        _history.AddRange(rebuilt);
        // 这里不动上下文水位缓存：压缩时已经清过，之后写入的实际用量对应的就是「摘要 + 保留原文」这段历史
    }

    /// <summary>
    /// 组装真正发给模型的用户消息：只有开启时间感知时附加当前时间。
    /// 旧对话不再自动注入。
    /// </summary>
    private string BuildUserRequestText(string messageText)
    {
        if (!_settings.TimeAwarenessEnabled) return messageText;

        var now = DateTimeOffset.Now;
        var context = new StringBuilder()
            .Append("当前时间 ")
            .Append(now.ToString("yyyy-MM-dd HH:mm:ss dddd", CultureInfo.GetCultureInfo("zh-CN")))
            .Append(" UTC").Append(now.ToString("zzz"))
            .Append(' ').Append(TimeZoneInfo.Local.Id);

        return $"{messageText}\n\n{SystemInfoOpen}\n{context}\n{SystemInfoClose}";
    }

    private int CountHistoryUserTurns() =>
        _history.Count(message => message.Role == ChatRole.User);

    /// <summary>
    /// 按用户轮数丢弃较早的历史，只保留最近 <paramref name="keepTurns" /> 个提问。
    /// 唯一用途是压缩失败后的兜底（正常历史只按 token 预算压缩，不按轮数裁剪）。
    /// 返回丢弃的用户轮数，0 表示没有可丢的。
    /// </summary>
    private int DropOldestTurnsLocked(int keepTurns)
    {
        var keepFrom = 0;
        var kept = 0;
        for (var i = _history.Count - 1; i >= 0; i--)
        {
            if (_history[i].Role != ChatRole.User) continue;
            if (++kept != keepTurns) continue;
            keepFrom = i;
            break;
        }

        if (keepFrom <= 0) return 0;

        var dropped = _history.Take(keepFrom).Count(message => message.Role == ChatRole.User);
        var summary = _memory.Summary;
        _history.RemoveRange(0, keepFrom);
        // 兜底裁剪可能把承载摘要的首条用户消息一起删掉：按落盘的摘要重新挂回新开头，
        // 否则摘要只存在于磁盘、当前请求里反而丢了。
        if (!string.IsNullOrWhiteSpace(summary))
        {
            var rebuilt = ContextCompaction.AttachSummary(_history, summary);
            _history.Clear();
            _history.AddRange(rebuilt);
        }

        ClearContextUsage();
        _memory.SaveWindowTurns(keepTurns);
        return dropped;
    }

    /// <summary>
    /// 重启后恢复的历史窗口：有记录就按上次请求用的轮数恢复，第一次请求才能接上前缀缓存；
    /// 没有记录（会话还没完整跑过一轮）时全量恢复——现在不再按轮数裁剪，超了由 token 压缩兜住。
    /// </summary>
    private int RestoreWindowTurns()
    {
        var saved = _memory.WindowTurns;
        return saved > 0 ? saved : int.MaxValue;
    }

    /// <summary>
    /// 工具循环的上下文守卫：每轮工具调用之后、下一次请求之前问一次窗口水位。超了就压缩，
    /// 并把重建后的历史交回给 <c>LlmChatService</c> 替换本次请求的消息列表。
    /// 压缩失败时**不**在这里按轮数丢弃：本轮工具循环还在跑，丢掉历史会让已经执行过的工具结果
    /// 与调用消息对不上；兜底交给下一轮对话按正常路径处理。
    /// </summary>
    async Task<IReadOnlyList<ChatMessage>?> IChatSession.CompactIfNeededAsync(
        CancellationToken cancellationToken)
    {
        ChatModelConfig? model;
        ChatContextUsageState? usage;
        lock (_gate)
        {
            if (_disposed || !_generating) return null;
            model = SelectedModelLocked();
            usage = ContextUsageLocked();
        }

        if (model is null || usage is not { Tokens: { } tokens }) return null;

        // 实测优先；没有实测时用「上次实测 + 估算增量」的锚定值，触发线随之收紧
        if (!ContextCompaction.ShouldCompress(tokens, usage.WindowTokens, usage.Counted)) return null;
        var outcome = await CompactCoreAsync(model, announceResult: true, cancellationToken).ConfigureAwait(false);
        if (!outcome.Compacted)
        {
            Logger.Warning("mid-turn compaction skipped reason={Reason}", outcome.Message);
            return null;
        }

        lock (_gate)
        {
            // 压缩替换了历史，等下一次响应再更新水位
            return [.. _history];
        }
    }

    /// <summary>按模型配置解析实际上下文窗口：模型未单独设置时用全局默认值。</summary>
    private int ResolveContextWindow(ChatModelConfig model) =>
        model.EffectiveContextWindow(_settings.DefaultContextWindowTokens);

    /// <summary>
    /// 请求结束后用服务端返回的实际输入量校准上下文水位：记下产生这个实测值时那一版请求的估算总量
    /// （请求在途时据此锚定），并按实测值等比缩放各分项。
    /// 校准基准只用 <see cref="LlmUsageEvent.LastInputTokens" />，不叠加缓存命中量：
    /// M.E.AI 的 InputTokenCount 本身就是含缓存的 prompt 总量，再相加会重复计数。
    /// </summary>
    private void ApplyUsage(LlmUsageEvent usage)
    {
        if (usage.LastInputTokens <= 0) return;

        var counted = (int)Math.Min(usage.LastInputTokens, int.MaxValue);
        int estimate;
        IReadOnlyList<PromptPart>? parts;
        ChatContextUsageState? state;
        lock (_gate)
        {
            estimate = ContextMeter.Total(_contextPartsEstimate);
            _contextTokensFromUsage = counted;
            _contextEstimateAtCount = estimate > 0 ? estimate : null;
            _contextPartsCounted = estimate > 0
                ? ContextMeter.Calibrate(_contextPartsEstimate, estimate, counted)
                : null;
            parts = _contextPartsCounted;
            state = ContextUsageLocked();
        }

        // 实测值、估算基线与同源分项合并成一次读改写：用量事件每轮都会到达，分开写会让落盘次数翻倍。
        // 分项一并落盘，重启后「上下文构成」不必等下一次请求重新组装才有内容。
        _memory.SaveContextUsage(counted, estimate > 0 ? estimate : null, parts);

        if (state is not null) Emit(new ChatOpContextUsage(state));
    }

    /// <summary>
    /// 历史被替换（压缩 / 按轮数丢弃 / 回滚）后，实测值与分项都不再对应现有上下文：
    /// 清空并落盘，下一次请求组装时立刻给出新的「≈ 估算」，水位不再有空白期。
    /// </summary>
    private void ClearContextUsage()
    {
        ChatContextUsageState? state;
        lock (_gate)
        {
            _contextTokensFromUsage = null;
            _contextEstimateAtCount = null;
            _contextPartsEstimate = [];
            _contextPartsCounted = null;
            state = ContextUsageLocked();
        }

        _memory.SaveContextUsage(null, null);

        // 水位变成未知也要推送：否则界面会一直停在历史被替换前的那份旧值
        Emit(new ChatOpContextUsage(state));
    }

    /// <summary>
    /// LLM 服务在请求组装完成、尚未发出时回调：记下这一版请求的分项估算并推给界面。
    /// 此时还没有实测值，界面显示「≈ 估算」；响应回来后由 <see cref="ApplyUsage" /> 校准。
    /// 总量一律由分项求和（与校准路径同一口径），<paramref name="estimate" /> 由调用方给出但不参与计算。
    /// </summary>
    void IChatSession.OnPromptComposed(IReadOnlyList<PromptPart> parts, int estimate)
    {
        ChatContextUsageState? state;
        lock (_gate)
        {
            _contextPartsEstimate = parts;
            state = ContextUsageLocked();
        }

        if (state is not null) Emit(new ChatOpContextUsage(state));
    }

    /// <summary>
    /// 手动压缩上下文：按 token 预算把较早的历史总结成摘要、只保留预算内的最近原文。
    /// 生成中或正在压缩时直接返回提示，不排队；可用 <see cref="StopAsync" />（`/stop`）中断。
    /// 过程中会自己插一条「正在压缩上下文…」，成功后另插一条摘要气泡（<see cref="AddSummaryAsync" />）；
    /// 结果文案交给调用方统一提示。
    /// </summary>
    public async Task<CompactionOutcome> CompactAsync(CancellationToken cancellationToken = default)
    {
        ChatModelConfig model;
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed) return new CompactionOutcome(CompactionStatus.Failed, "会话已关闭。");
            if (_compacting) return new CompactionOutcome(CompactionStatus.Failed, "正在压缩上下文，请稍候。");
            if (_generating) return new CompactionOutcome(CompactionStatus.Failed, "正在生成回复，稍后再压缩上下文。");
            if (SelectedModelLocked() is not { } selected)
                return new CompactionOutcome(CompactionStatus.Failed, "请先选择模型。");

            _compacting = true;
            model = selected;
            // 压缩期间没有活动 turn（_cts 为空），所以单独建一个取消源挂给 /stop
            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _compactCts = cts;
        }

        try
        {
            return await CompactCoreAsync(model, announceResult: false, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Logger.Information("context compaction cancelled session={Session}", Id);
            return new CompactionOutcome(CompactionStatus.Cancelled, "已取消压缩，历史保持原样。");
        }
        finally
        {
            lock (_gate)
            {
                _compacting = false;
                if (ReferenceEquals(_compactCts, cts)) _compactCts = null;
            }

            cts.Dispose();
            StartPendingTurns();
        }
    }

    /// <summary>
    /// 压缩实现：调用方须已确认当前可以压缩（非生成中）并给出模型。
    /// 拆分点只看 token 预算（<see cref="ContextCompaction.SplitForCompaction" />），与轮数无关：
    /// 摘要请求携带完整历史，替换后的历史 = 摘要块 + 预算内的最近原文；
    /// 只剩当前这一轮且它自身超预算时，保留本轮提问与最近一段工具往返，让同一轮内也能反复压缩。
    /// 摘要失败或为空时保留原上下文（<see cref="CompactionOutcome.Compacted" /> = false），
    /// 由调用方决定是否退回按轮数丢弃。
    /// </summary>
    private async Task<CompactionOutcome> CompactCoreAsync(
        ChatModelConfig model,
        bool announceResult,
        CancellationToken cancellationToken)
    {
        // 压缩前先把懒加载的预览工具结果补齐，摘要输入才是完整正文
        ResolveLazyToolResults();
        List<ChatMessage> all;
        List<ChatMessage> tail;
        int discardedUserTurns;
        int? previousCoverage;
        bool hadSummary;
        lock (_gate)
        {
            // 摘要输入是完整历史（含要保留的部分），这样摘要能看到全貌；tail 只用于替换后的历史
            all = [.. _history];
            var keepTokens = ContextCompaction.KeepTokens(ResolveContextWindow(model));
            // 切分点：优先按用户轮；只剩当前这一轮且它自身超预算时，保留本轮提问 + 最近一段工具往返
            var retained = ContextCompaction.SplitForCompaction(all, keepTokens);
            if (retained is null)
                return new CompactionOutcome(CompactionStatus.NothingToCompact, "当前上下文都落在保留预算内，无需压缩。");
            tail = retained;
            // 被摘要吞掉的用户消息数：旧摘要挂在首条用户消息上，它本身就代表之前已覆盖的前缀
            discardedUserTurns = all.Count(message => message.Role == ChatRole.User)
                - tail.Count(message => message.Role == ChatRole.User);
            previousCoverage = _memory.SummaryCoveredTurns;
            hadSummary = _memory.Summary is not null;
        }

        // 失败也要留下一条可见的结果气泡（否则「正在压缩…」会一直挂在界面上），
        // 成功时的结果气泡由 announceResult 决定：命令路径由 SlashCommands 统一提示，避免重复
        async Task<CompactionOutcome> FailAsync(string message)
        {
            if (announceResult) await AddNoticeAsync(message).ConfigureAwait(false);
            return new CompactionOutcome(CompactionStatus.Failed, message);
        }

        // 压缩可能持续几分钟，且期间发送会被拒绝：开始的气泡总是插
        await AddNoticeAsync("正在压缩上下文…").ConfigureAwait(false);

        var builder = new StringBuilder();
        try
        {
            // 不设超时：摘要长度不设上限，长会话可能生成很久；取消只跟随调用方
            await foreach (var evt in _llm
                           .SummarizeAsync(model, all, ContextCompaction.BuildSummaryInstruction(), cancellationToken)
                           .ConfigureAwait(false))
            {
                switch (evt)
                {
                    case LlmTextDelta delta:
                        builder.Append(delta.Text);
                        break;
                    // 压缩请求本身也是实打实的开销：计入会话用量与统计，别让它隐形
                    case LlmUsageEvent usage:
                        RecordUsage(model, usage, bubble: null);
                        Logger.Information("context compaction tokens input={Input} output={Output} session={Session}",
                            usage.InputTokens, usage.OutputTokens, Id);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 用户取消：交给上层中断流程处理，不要误报成压缩失败
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "context compaction failed");
            return await FailAsync($"压缩失败：{ex.Message}").ConfigureAwait(false);
        }

        var summary = builder.ToString().Trim();
        if (summary.Length == 0)
        {
            Logger.Warning("context compaction returned empty summary");
            return await FailAsync("压缩失败：模型没有返回摘要，已保留原上下文。").ConfigureAwait(false);
        }

        var block = ContextCompaction.WrapSummary(summary);
        int keptTurns;
        lock (_gate)
        {
            if (_disposed) return new CompactionOutcome(CompactionStatus.Failed, "会话已关闭。");
            keptTurns = tail.Count(message => message.Role == ChatRole.User);
            _history.Clear();
            _history.AddRange(ContextCompaction.AttachSummary(tail, block));
        }

        // 落盘只存正文（summary.md 是纯 Markdown，给人看的），标记由 ChatMemory 读写时补
        _memory.SaveSummary(summary);
        // 记录摘要覆盖的轮次：旧摘要没有覆盖信息时保持未知，回滚会保守清除
        _memory.SaveSummaryCoverage(previousCoverage is null && hadSummary
            ? null
            : (previousCoverage ?? 0) + discardedUserTurns);
        _memory.SaveWindowTurns(keptTurns);
        RaiseSummary();

        // 压缩后旧的实际用量不再对应现有上下文：清空水位，下一次组装请求时立即恢复估算值
        ClearContextUsage();

        var message = $"已压缩上下文：保留最近 {keptTurns} 轮原文" +
                      $"（约 {TokenEstimator.EstimateMessages(tail)} token），摘要 {summary.Length} 字。";
        Logger.Information("context compaction done keptTurns={Turns} summaryChars={Chars} session={Session}",
            keptTurns, summary.Length, Id);
        if (announceResult) await AddNoticeAsync(message).ConfigureAwait(false);
        // 摘要本体单独一条气泡：压缩只留下「摘要 + 最近原文」，用户得看得见被折叠掉的内容
        await AddSummaryAsync(summary).ConfigureAwait(false);
        return new CompactionOutcome(CompactionStatus.Compacted, message);
    }

    /// <summary>
    /// 压缩失败时的兜底：按 <see cref="SouffleSettings.HistoryKeepTurns" /> 丢弃较早的轮次，
    /// 让本次请求至少不会因为超窗直接失败。没有可丢的轮次时只记日志（失败原因压缩自己已经插了气泡）。
    /// </summary>
    private async Task DropOldestTurnsAfterFailureAsync()
    {
        int dropped;
        lock (_gate) dropped = DropOldestTurnsLocked(Math.Max(1, _settings.HistoryKeepTurns));

        if (dropped == 0)
        {
            Logger.Warning("context over window and nothing to drop after compaction failure session={Session}", Id);
            return;
        }

        Logger.Warning("context over window, dropped {Dropped} turns after compaction failure session={Session}",
            dropped, Id);
        await AddNoticeAsync($"上下文仍然吃紧，已按轮数丢弃较早的 {dropped} 轮对话。").ConfigureAwait(false);
        // 丢弃后旧的实际用量失效：清空水位，下一次组装请求时立即恢复估算值
        ClearContextUsage();
    }

    /// <summary>
    /// 恢复一条工具记录的完整结果：有文件引用时按引用重读（长度与内容哈希一致才采用）；
    /// 文件已变化或无法读取时回一条明确的「无法还原」提示，绝不把那时的旧正文当成读取结果。
    /// </summary>
    private static string RestoreToolResult(MemoryTurn turn)
    {
        if (turn.Ref is not { } reference) return turn.Result ?? string.Empty;
        return ToolFileReference.Read(reference) ?? ToolFileReference.UnresolvedNotice;
    }

    /// <summary>一条待重读的工具结果：恢复历史时先放预览，等真正要发请求前再按引用刷新为完整正文。</summary>
    private readonly record struct PendingToolResult(ChatMessage Message, string CallId, MemoryTurn Turn);

    /// <summary>
    /// 把恢复历史时留下的预览占位替换成按引用重读的完整正文（在真正发请求前调用）。
    /// 读盘放锁外，只有替换消息内容时才短暂持锁，避免阻塞界面读快照。
    /// </summary>
    private void ResolveLazyToolResults()
    {
        PendingToolResult[] pending;
        lock (_gate)
        {
            if (_pendingToolResults.Count == 0) return;
            pending = [.. _pendingToolResults];
            _pendingToolResults.Clear();
        }

        foreach (var item in pending)
        {
            var text = RestoreToolResult(item.Turn);
            lock (_gate)
            {
                item.Message.Contents.Clear();
                item.Message.Contents.Add(new FunctionResultContent(item.CallId, text));
            }
        }
    }

    private ChatMessage? AddToolHistory(
        string? callId,
        string? name,
        string? arguments,
        string? result,
        string fallbackText,
        string? reasoning = null,
        string? assistantText = null)
    {
        if (string.IsNullOrEmpty(callId) || string.IsNullOrEmpty(name) || result is null)
        {
            if (!string.IsNullOrEmpty(assistantText)) _history.Add(new ChatMessage(ChatRole.Assistant, assistantText));
            _history.Add(new ChatMessage(ChatRole.Assistant, fallbackText));
            return null;
        }

        List<AIContent> contents = [];
        if (!string.IsNullOrEmpty(reasoning)) contents.Add(new TextReasoningContent(reasoning));
        if (!string.IsNullOrEmpty(assistantText)) contents.Add(new TextContent(assistantText));
        contents.Add(new FunctionCallContent(callId, name, ParseArguments(arguments)));
        _history.Add(new ChatMessage(ChatRole.Assistant, contents));
        var toolMessage = new ChatMessage(ChatRole.Tool, [new FunctionResultContent(callId, result)]);
        _history.Add(toolMessage);
        return toolMessage;
    }

    private static Dictionary<string, object?>? ParseArguments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string TruncateToolText(string text)
    {
        const string marker = "\n结果：";
        var index = text.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0) return text;

        var head = text[..(index + marker.Length)];
        var result = text[(index + marker.Length)..];
        return result.Length <= ToolResultMaxLength ? text : head + result[..ToolResultMaxLength] + "…";
    }

    private static string DisplayText(string text) => text.Trim().Length == 0 ? BlankText : text;

    private void TrimMessages()
    {
        lock (_gate)
        {
            if (_messages.Count <= MaxVisibleMessages) return;

            var removed = _messages.Count - MaxVisibleMessages;
            var trimmed = 0;
            for (var i = 0; i < removed; i++)
            {
                var message = _messages[0];
                if (ReferenceEquals(message, _reply)) break;
                _messages.RemoveAt(0);
                EmitLocked(new ChatOpMessageRemove(message.Id));
                trimmed++;
            }

            if (trimmed > 0)
                Logger.Debug("session visible messages trimmed removed={Removed} left={Left}", trimmed, _messages.Count);
        }
    }

    // ===== 快照 =====

    /// <summary>是否正在生成回复（侧栏据此显示加载图标）。字段为 volatile，读取无需再加锁。</summary>
    public bool IsGenerating => _generating;

    private ChatSessionSnapshot BuildSnapshotLocked() => new(
        Id,
        _messages.Select(message => message.ToState()).ToList(),
        _draft,
        SnapshotAttachmentsLocked(),
        _generating,
        SnapshotModelsLocked(),
        _selectedModelKey,
        _approvalMode,
        ToWorkspace(_workspacePath),
        SnapshotWorkspacesLocked(),
        _usage,
        _ask,
        ContextUsageLocked());

    /// <summary>
    /// 当前上下文占用：没有选中模型（窗口未知）时为 null。
    /// 实测值与当前这一版请求的分项对得上时用实测值（<c>Counted = true</c>）；
    /// 请求已重新组装、新实测值还没回来时，用「上次实测 + 估算增量」锚定（<c>Counted = false</c>）；
    /// 连实测值都没有时直接显示估算。
    /// </summary>
    private ChatContextUsageState? ContextUsageLocked()
    {
        if (SelectedModelLocked() is not { } model) return null;
        var window = ResolveContextWindow(model);
        if (window <= 0) return null;

        // 三种显示口径（实测 / 锚定 / 估算）及其分项对齐都在 ContextMeter 里，这里只补窗口与触发线
        var display = ContextMeter.Resolve(
            _contextTokensFromUsage, _contextEstimateAtCount, _contextPartsEstimate, _contextPartsCounted);
        return display is null
            ? null
            : new ChatContextUsageState(
                _contextTokensFromUsage,
                window,
                ContextCompaction.TriggerTokens(window, display.Counted),
                display.Tokens,
                display.Counted,
                display.Parts);
    }

    /// <summary>把当前上下文占用推给界面（模型切换后窗口大小可能变化）。</summary>
    private void EmitContextUsageLocked() =>
        EmitLocked(new ChatOpContextUsage(ContextUsageLocked()));

    private IReadOnlyList<ChatModelState> SnapshotModelsLocked() =>
        [.. _settings.ChatModels.Select(model => new ChatModelState(
            model.Key, model.Provider, model.Name, model.ModelId))];

    private IReadOnlyList<ChatAttachmentState> SnapshotAttachmentsLocked() =>
        [.. _attachments.Select(entry => entry.ToState())];

    private IReadOnlyList<ChatWorkspaceState> SnapshotWorkspacesLocked()
    {
        var result = new List<ChatWorkspaceState>();
        foreach (var path in _settings.WorkspacePaths)
        {
            if (NormalizeDirectory(path) is not { } full) continue;
            if (result.Any(item => string.Equals(item.Path, full, StringComparison.OrdinalIgnoreCase))) continue;
            result.Add(new ChatWorkspaceState(full, _settings.WorkspaceDisplayName(full)));
        }

        return result;
    }

    private ChatModelConfig? SelectedModelLocked() =>
        _settings.ChatModels.FirstOrDefault(model => model.Key == _selectedModelKey);

    private ChatModelConfig? SelectedModel
    {
        get
        {
            lock (_gate) return SelectedModelLocked();
        }
    }

    private void MaybeUpdateTitleLocked(string text)
    {
        if (!string.Equals(_title, DefaultTitle, StringComparison.Ordinal) && _title.Length > 0) return;
        var line = text.ReplaceLineEndings(" ").Trim();
        if (line.Length == 0) return;
        // 首条消息恰好是后台收件箱标题时保留默认标题，避免普通会话被平台消息误认领
        if (DedicatedSessionTitles.IsReserved(line)) return;
        _title = line.Length <= TitleLength ? line : line[..TitleLength] + "…";
    }

    private void RaiseSummary()
    {
        ChatSessionSummary summary;
        lock (_gate)
        {
            var lastUser = _messages.LastOrDefault(message => message.Kind == ChatMessageKinds.User);
            summary = new ChatSessionSummary(
                _title,
                _workspacePath,
                DateTimeOffset.Now,
                _messages.Count,
                lastUser?.Text,
                _selectedModelKey);
        }

        try
        {
            SummaryChanged?.Invoke(summary);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "session summary subscriber failed id={Session}", Id);
        }
    }

    // ===== 工具方法 =====

    private void Emit(ChatOp op) => Emit(new[] { op });

    private void Emit(IReadOnlyList<ChatOp> ops) => Emit(new ChatOpBatch(Id, ops));

    private void Emit(ChatOpBatch batch)
    {
        if (batch.Ops.Count == 0) return;
        TouchActivity();
        try
        {
            OpsProduced?.Invoke(batch);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "chat op subscriber failed session={Session}", Id);
        }
    }

    private void TouchActivity() => Volatile.Write(ref _lastActivityMilliseconds, Environment.TickCount64);

    /// <summary>最近一次活动时间（毫秒时间戳），供管理器卸载闲置会话。</summary>
    internal long LastActivityMilliseconds => Volatile.Read(ref _lastActivityMilliseconds);

    /// <summary>是否正在生成/处理排队消息，忙碌的会话不能卸载。</summary>
    internal bool IsBusy
    {
        get
        {
            lock (_gate)
            {
                return _generating || _processingPending || _rollingBack || _pendingTurns.Count > 0
                    || _turnTask is { IsCompleted: false } || _pendingTask is { IsCompleted: false };
            }
        }
    }

    /// <summary>是否有未发送的草稿/附件；卸载会丢失这些输入，因此跳过。</summary>
    internal bool HasUnsavedInput
    {
        get
        {
            lock (_gate) return _draft.Length > 0 || _attachments.Count > 0;
        }
    }

    private void EmitLocked(ChatOp op) => Emit(op);

    private void PatchMessage(MessageState message, ChatMessagePatch patch)
    {
        lock (_gate) message.Apply(patch);
        Emit(new ChatOpMessagePatchOp(message.Id, patch));
    }

    private List<AttachmentEntry> SelectAttachmentsLocked(IReadOnlyList<string>? ids)
    {
        if (ids is null) return [.. _attachments];
        var set = ids.ToHashSet(StringComparer.Ordinal);
        return [.. _attachments.Where(attachment => set.Contains(attachment.Id))];
    }

    /// <summary>
    /// 清理附件目录中超过保留期的文件（含拖拽落盘的按会话子目录）。
    /// 由宿主动作在启动时调用一次，不挂在每次添加附件的热路径上；失败不影响主流程。
    /// </summary>
    public static void CleanupExpiredAttachments()
    {
        try
        {
            if (!Directory.Exists(AttachmentDirectory)) return;
            var threshold = DateTime.UtcNow - AttachmentRetention;
            foreach (var file in Directory.EnumerateFiles(AttachmentDirectory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) >= threshold) continue;
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Debug(ex, "delete expired attachment failed path={Path}", file);
                }
            }

            // 会话子目录里的文件删完后顺手移除空目录
            foreach (var directory in Directory.EnumerateDirectories(AttachmentDirectory))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Debug(ex, "delete empty attachment directory failed path={Path}", directory);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "cleanup attachments failed");
        }
    }

    /// <summary>删除会话时一并清掉该会话拖入的附件副本（含未完成的上传分块）。</summary>
    public static void DeleteSessionAttachments(string sessionId)
    {
        try
        {
            var directory = Path.Combine(AttachmentDirectory, sessionId);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "delete session attachments failed id={Id}", sessionId);
        }
    }

    private List<AttachmentEntry> PersistPendingImages(List<AttachmentEntry> attachments)
    {
        var result = new List<AttachmentEntry>(attachments.Count);
        foreach (var attachment in attachments)
        {
            if (attachment.Data is not { } data)
            {
                result.Add(attachment);
                continue;
            }

            try
            {
                Directory.CreateDirectory(AttachmentDirectory);
                var path = Path.Combine(AttachmentDirectory, attachment.Name);
                for (var index = 2; File.Exists(path); index++)
                {
                    path = Path.Combine(AttachmentDirectory,
                        $"{Path.GetFileNameWithoutExtension(attachment.Name)}-{index}.png");
                }

                File.WriteAllBytes(path, data);
                result.Add(attachment with
                {
                    Path = path,
                    Name = Path.GetFileName(path),
                    Data = null,
                    Size = data.Length,
                });
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "save pasted image {Name} failed", attachment.Name);
            }
        }

        return result;
    }

    private static bool IsImagePath(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp";

    private static string? NormalizeDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var full = Path.GetFullPath(path);
            return Directory.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private ChatWorkspaceState? ToWorkspace(string? path) =>
        path is { Length: > 0 } ? new ChatWorkspaceState(path, _settings.WorkspaceDisplayName(path)) : null;

    private static bool IsUsable(ChatModelConfig model) =>
        !string.IsNullOrWhiteSpace(model.ModelId)
        && Uri.TryCreate(model.BaseUrl.Trim(), UriKind.Absolute, out _);

    private static string FormatModelLabel(ChatModelConfig model) =>
        string.IsNullOrWhiteSpace(model.Provider)
            ? model.ModelId
            : $"{model.Provider.Trim()}/{model.ModelId}";

    private static string FormatToolStarted(LlmToolCallStartedEvent call)
    {
        var arguments = PreviewArguments(call.Arguments);
        return $"调用工具 {call.Name}{arguments}\n执行中…";
    }

    private static string FormatToolCall(LlmToolCallEvent call)
    {
        var arguments = PreviewArguments(call.Arguments);
        var result = call.Result.Length > ToolResultMaxLength
            ? call.Result[..ToolResultMaxLength] + "…"
            : call.Result;
        return $"调用工具 {call.Name}{arguments}\n结果：{result}";
    }

    /// <summary>工具参数的展示预览：编辑类工具可能带上整份文件内容，不能原样塞进消息文本。</summary>
    private static string PreviewArguments(string arguments)
    {
        if (arguments.Length == 0) return string.Empty;
        var preview = arguments.Length <= ToolArgumentsPreviewLength
            ? arguments
            : arguments[..ToolArgumentsPreviewLength] + "…";
        return $" {preview}";
    }

    /// <summary>审批气泡里的动作文案：不同工具用不同动词，未知工具回退到通用说法。</summary>
    private static string ApprovalAction(string toolName)
    {
        // 插件工具重名时宿主会加「插件id__」前缀，判断动作时只取原工具名
        var separator = toolName.LastIndexOf("__", StringComparison.Ordinal);
        var name = separator >= 0 ? toolName[(separator + 2)..] : toolName;
        return name switch
        {
            "pwsh" => "执行命令",
            "write_file" => "写入文件",
            "edit_file" => "编辑文件",
            "send_attachment" => "发送文件",
            "scheduled_task" => "操作定时任务",
            "mouse_click" or "mouse_drag" => "操作鼠标",
            "keyboard_press" or "keyboard_hotkey" or "keyboard_type" => "发送键盘输入",
            "browser_click" or "browser_type" or "browser_press_key" => "操作网页",
            _ => "调用工具",
        };
    }

    private static string ApprovalModeString(ToolApprovalMode mode) =>
        mode == ToolApprovalMode.FullAccess ? ChatApprovalModes.Full : ChatApprovalModes.Manual;

    private static string NewMessageId(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    private static MessageState NewMessage(
        string kind,
        string text,
        bool? expanded = null,
        bool? reasoningDone = null,
        ChatToolState? tool = null,
        ChatAttachmentState? attachment = null,
        ChatApprovalState? approval = null,
        DateTimeOffset? time = null,
        string? rawText = null) =>
        new()
        {
            Id = NewMessageId("m"),
            Kind = kind,
            Text = text,
            Time = time ?? DateTimeOffset.Now,
            Expanded = expanded,
            ReasoningDone = reasoningDone,
            Tool = tool,
            Attachment = attachment,
            Approval = approval,
            RawText = rawText,
        };

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _cts?.Cancel();
            _compactCts?.Cancel();
        }

        _toolAccess.ApprovalRequested -= OnApprovalRequested;
        _questions.QuestionAsked -= OnQuestionAsked;
        _files.FileShown -= OnFileShown;
        _files.FileEdited -= OnFileEdited;

        if (_turnTask is { } task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "chat turn ended during dispose session={Session}", Id);
            }
        }

        if (_pendingTask is { } pending)
        {
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "pending turn ended during dispose session={Session}", Id);
            }
        }
    }
}
