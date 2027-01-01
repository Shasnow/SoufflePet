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

    /// <summary>首屏还原的界面轮次记录数（与宿主 session.history 的分页大小一致）。</summary>
    private const int InitialVisibleMessages = 50;

    /// <summary>
    /// 启动时恢复首屏气泡与模型上下文：两者都按需从磁盘读取，
    /// 更早的界面历史由 <see cref="LoadOlderMessagesAsync" /> 在用户上翻时再加载。
    /// </summary>
    private void LoadRecentHistory()
    {
        _pendingToolResults.Clear();

        // 模型上下文：从 context policy 的起点开始派生，不再依赖窗口哨兵值
        var policy = _state.ContextPolicy;
        var contextTurns = _transcript.ReadContextTurns(
            policy.RawStartTurn, TranscriptStore.MaxTurnsInMemory, includeTools: true);
        // 界面：只还原最新一页气泡，更早的等用户滚动时再读
        var uiPage = _transcript.ReadRecentTurns(int.MaxValue, InitialVisibleMessages, includeTools: true);

        BuildContextHistory(contextTurns);
        _projection.Load(BuildUiBubbles(uiPage.Turns));
        _hasOlderMessages = uiPage.HasMore;
        AttachLoadedSummary();
    }

    /// <summary>按轮次记录重建请求历史（不含界面气泡）。</summary>
    private void BuildContextHistory(IReadOnlyList<TranscriptEntry> turns)
    {
        string? pendingAssistantText = null;
        for (var i = 0; i < turns.Count; i++)
        {
            var turn = turns[i];
            if (turn.InputTokens is { } accumulatedInput)
            {
                _usage = new ChatUsageState(
                    (_usage?.InputTokens ?? 0) + accumulatedInput,
                    (_usage?.OutputTokens ?? 0) + (turn.OutputTokens ?? 0),
                    (_usage?.CachedInputTokens ?? 0) + (turn.CachedInputTokens ?? 0),
                    turn.Model,
                    turn.Time);
            }

            if (string.Equals(turn.Role, TranscriptRoles.Tool, StringComparison.OrdinalIgnoreCase))
            {
                // 结果来自文件内容时内存里只有引用：请求历史先留空占位，
                // 真正要发请求前再按引用重读完整正文（ResolveLazyToolResults），避免打开会话时同步读盘
                var toolMessage = AddToolHistory(turn.CallId, turn.ToolName, turn.Arguments,
                    turn.Result ?? string.Empty, turn.Text, turn.Reasoning, pendingAssistantText);
                if (turn.Ref is not null && toolMessage is not null && !string.IsNullOrEmpty(turn.CallId))
                    _pendingToolResults.Add(new PendingToolResult(toolMessage, turn.CallId, turn));
                pendingAssistantText = null;
                continue;
            }

            var isUser = string.Equals(turn.Role, TranscriptRoles.User, StringComparison.OrdinalIgnoreCase);
            var mergesIntoNextTool = !isUser
                && string.IsNullOrEmpty(turn.Reasoning)
                && i + 1 < turns.Count
                && string.Equals(turns[i + 1].Role, TranscriptRoles.Tool, StringComparison.OrdinalIgnoreCase);
            if (mergesIntoNextTool)
            {
                pendingAssistantText = turn.Text;
            }
            else if (!isUser && !string.IsNullOrEmpty(turn.Reasoning))
            {
                _history.Add(new ChatMessage(ChatRole.Assistant,
                    [new TextReasoningContent(turn.Reasoning), new TextContent(turn.Text)]));
            }
            else
            {
                var historyText = isUser ? turn.RequestText ?? turn.Text : turn.Text;
                _history.Add(new ChatMessage(isUser ? ChatRole.User : ChatRole.Assistant, historyText));
            }
        }
    }

    /// <summary>把轮次记录还原成界面气泡（思考 / 工具 / 附件 / 平台提醒各按原样补回）。</summary>
    private List<MessageState> BuildUiBubbles(IReadOnlyList<TranscriptEntry> turns)
    {
        var bubbles = new List<MessageState>(turns.Count);
        foreach (var turn in turns)
        {
            var isUser = string.Equals(turn.Role, TranscriptRoles.User, StringComparison.OrdinalIgnoreCase);

            // 思考气泡属于界面，工具轮与带思考的助手消息都要补回
            if (!isUser && !string.IsNullOrEmpty(turn.Reasoning))
            {
                bubbles.Add(NewMessage(ChatMessageKinds.Reasoning, turn.Reasoning,
                    expanded: false, reasoningDone: true, time: turn.Time));
            }

            if (string.Equals(turn.Role, TranscriptRoles.Tool, StringComparison.OrdinalIgnoreCase))
            {
                var toolBubble = NewMessage(
                    ChatMessageKinds.Tool,
                    TruncateToolText(turn.Text),
                    expanded: false,
                    time: turn.Time,
                    tool: new ChatToolState(turn.ToolName ?? string.Empty, turn.Arguments ?? string.Empty,
                        turn.Result ?? string.Empty,
                        turn.Label ?? ToolDisplay.Describe(turn.ToolName, turn.Arguments),
                        turn.Diffs, turn.Ref));
                if (turn.InputTokens is { } toolInput)
                    toolBubble.Usage = new ChatUsageState(toolInput, turn.OutputTokens ?? 0,
                        turn.CachedInputTokens ?? 0, turn.Model, turn.Time);
                bubbles.Add(toolBubble);

                // 展示文件的调用落盘后只剩工具记录：按参数与结果把当时插在工具气泡之后的文件气泡补回来
                if (ChatFileService.RestoreShownFile(turn.ToolName, turn.Arguments, turn.Result, _workspacePath)
                    is { } shown)
                {
                    bubbles.Add(NewMessage(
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

            var isPlatformNotice = isUser && turn.IsPlatformNotice;
            var kind = isPlatformNotice ? ChatMessageKinds.Notice
                : isUser ? ChatMessageKinds.User
                : ChatMessageKinds.Assistant;
            var restored = NewMessage(kind, DisplayText(turn.Display ?? turn.Text), time: turn.Time,
                // 只有系统/平台提醒需要「查看原文」：普通用户消息的原始文本就是正文（还可能带 @绝对路径），不必再下发一份
                rawText: isPlatformNotice ? turn.Text : null);
            if (!isUser && turn.InputTokens is { } input)
                restored.Usage = new ChatUsageState(input, turn.OutputTokens ?? 0,
                    turn.CachedInputTokens ?? 0, turn.Model, turn.Time);
            bubbles.Add(restored);
        }

        return bubbles;
    }

    /// <summary>
    /// 从磁盘加载 <paramref name="beforeMessageId" /> 之前的一页消息并插入界面顶部；
    /// 返回新增消息与是否还有更早内容。游标失效（会话被回滚/重建）时返回空页。
    /// </summary>
    public async Task<ChatHistoryPage> LoadOlderMessagesAsync(
        string? beforeMessageId,
        int limit,
        CancellationToken cancellationToken)
    {
        if (limit <= 0) return new ChatHistoryPage([], false);

        DateTimeOffset cursor;
        lock (_gate)
        {
            var target = string.IsNullOrEmpty(beforeMessageId)
                ? _projection.First
                : _projection.FindById(beforeMessageId);
            if (target is null) return new ChatHistoryPage([], false);
            cursor = target.Time;
        }

        // 读盘放到线程池，避免长文件扫描卡住消息流与 UI 线程
        var page = await Task.Run(
            () => _transcript.ReadTurnsBefore(cursor, limit, includeTools: true, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            if (!string.IsNullOrEmpty(beforeMessageId)
                && _projection.FindById(beforeMessageId) is null)
                return new ChatHistoryPage([], false);

            var boundary = _projection.First?.Time;
            var turns = boundary is { } firstTime
                ? page.Turns.Where(turn => turn.Time < firstTime).ToList()
                : page.Turns.ToList();
            if (turns.Count == 0)
            {
                // 没有可前移的消息时不能继续声称还有更早内容，否则前端会用同一游标无限重试
                _hasOlderMessages = false;
                return new ChatHistoryPage([], false);
            }

            var bubbles = BuildUiBubbles(turns);
            _projection.Prepend(bubbles);
            _hasOlderMessages = page.HasMore;
            return new ChatHistoryPage([.. bubbles.Select(bubble => bubble.ToState())], page.HasMore);
        }
    }

    /// <summary>重启后把落盘的压缩摘要挂回请求历史的开头，保证摘要不随窗口重建而丢失。</summary>
    private void AttachLoadedSummary()
    {
        if (string.IsNullOrWhiteSpace(_state.Summary)) return;

        var rebuilt = ContextCompaction.AttachSummary(_history, _state.Summary);
        _history.Clear();
        _history.AddRange(rebuilt);
        // 这里不动上下文水位缓存：压缩时已经清过，之后写入的实际用量对应的就是「摘要 + 保留原文」这段历史
    }

    /// <summary>
    /// 组装真正发给模型的用户消息：开启时间感知时附加当前时间；插件按会话贡献的提醒作为独立的
    /// &lt;system_reminder&gt; 块追加在末尾（例如计划模式说明），不修改系统提示词。
    /// 旧对话不再自动注入。
    /// </summary>
    private string BuildUserRequestText(string messageText, string? pluginReminder = null)
    {
        var builder = new StringBuilder(messageText);
        if (_settings.TimeAwarenessEnabled)
        {
            var now = DateTimeOffset.Now;
            var context = new StringBuilder()
                .Append("当前时间 ")
                .Append(now.ToString("yyyy-MM-dd HH:mm:ss dddd", CultureInfo.GetCultureInfo("zh-CN")))
                .Append(" UTC").Append(now.ToString("zzz", CultureInfo.CurrentCulture))
                .Append(' ').Append(TimeZoneInfo.Local.Id);

            builder.Append("\n\n").Append(SystemInfoOpen).Append('\n').Append(context).Append('\n').Append(SystemInfoClose);
        }

        if (!string.IsNullOrWhiteSpace(pluginReminder))
        {
            builder.Append("\n\n").Append(SystemInfoOpen).Append('\n')
                .Append(pluginReminder.Trim()).Append('\n').Append(SystemInfoClose);
        }

        return builder.ToString();
    }

    /// <summary>读取已启用插件为本会话准备的本轮消息提醒；多个插件按顺序拼接，用空行分隔。</summary>
    private async Task<string?> BuildPluginReminderAsync(CancellationToken cancellationToken)
    {
        if (_plugins is null) return null;
        var reminders = await _plugins.BuildUserMessageRemindersAsync(Id, cancellationToken).ConfigureAwait(false);
        return reminders.Count == 0 ? null : string.Join("\n\n", reminders);
    }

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
        var summary = _state.Summary;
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
        var policy = _state.ContextPolicy;
        _state.SaveContextPolicy(new ContextPolicy(
            policy.RawStartTurn + dropped, policy.SummaryCoversThroughTurn));
        return dropped;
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
        _state.SaveContextUsage(counted, estimate > 0 ? estimate : null, parts);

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

        _state.SaveContextUsage(null, null);

        // 水位变成未知也要推送：否则界面会一直停在历史被替换前的那份旧值
        Emit(new ChatOpContextUsage(state));
    }

    /// <summary>
    /// 清空当前会话的模型上下文与压缩摘要，用于 <c>/clear</c>：聊天记录、会话、标题、工作区与文件
    /// 全部保持不变，只有模型从此「什么都不记得」；回滚检查点也一并清空（清空后它们已无意义）。
    /// 通过 <see cref="ContextPolicy.Clear" /> 记录清空边界，重启后从该边界之后派生上下文；
    /// 界面消息（<c>MessageProjection</c>）和累计用量（<c>_usage</c>）不动，所以只推上下文水位复位，不发 <c>session:reset</c>。
    /// 忙碌（生成 / 压缩 / 回滚 / 排队）时抛 <see cref="ChatSessionException" />，交给命令层转成失败结果。
    /// </summary>
    public void ClearContext()
    {
        ChatContextUsageState? state;
        lock (_gate)
        {
            EnsureIdleForHistoryEditLocked("正在生成回复或压缩上下文，先停止当前任务再清空上下文。");

            _history.Clear();
            _pendingToolResults.Clear();
            _reply = null;
            _contextTokensFromUsage = null;
            _contextEstimateAtCount = null;
            _contextPartsEstimate = [];
            _contextPartsCounted = null;

            // 从当前用户轮数之后重新开始，摘要与水位一并清掉；对话记录保持完整。
            _state.ClearContext(_transcript.CountUserTurns());
            // 清空上下文后旧检查点的回滚已无意义：一并删掉，避免 /rewind 列出「该轮提问已不可用」
            SessionCheckpoints.Clear(SessionDirectory);

            state = ContextUsageLocked();
        }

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
            if (_phase != SessionPhase.Idle)
                return new CompactionOutcome(CompactionStatus.Failed,
                    BusyText(_phase,
                        turn: "正在生成回复，稍后再压缩上下文。",
                        compacting: "正在压缩上下文，请稍候。",
                        rewind: "正在回滚会话，请稍候。"));
            if (SelectedModelLocked() is not { } selected)
                return new CompactionOutcome(CompactionStatus.Failed, "请先选择模型。");

            _phase = SessionPhase.Compacting;
            model = selected;
            // 压缩期间没有活动 turn（_cts 为空），所以单独建一个取消源挂给 /stop
            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _compactCts = cts;
        }

        try
        {
            return await CompactCoreAsync(model, announceResult: false, inTurn: false, cts.Token).ConfigureAwait(false);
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
                EndPhaseLocked(SessionPhase.Compacting);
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
        bool inTurn,
        CancellationToken cancellationToken)
    {
        // 压缩前先把懒加载的预览工具结果补齐，摘要输入才是完整正文
        ResolveLazyToolResults();
        List<ChatMessage> all;
        List<ChatMessage> tail;
        int discardedUserTurns;
        ContextPolicy oldPolicy;
        lock (_gate)
        {
            // 摘要输入是完整历史（含要保留的部分），这样摘要能看到全貌；tail 只用于替换后的历史
            all = [.. _history];
            oldPolicy = _state.ContextPolicy;
            var keepTokens = ContextCompaction.KeepTokens(ResolveContextWindow(model));
            // 切分点：优先按用户轮；只剩当前这一轮且它自身超预算时，保留本轮提问 + 最近一段工具往返
            var retained = ContextCompaction.SplitForCompaction(all, keepTokens);
            if (retained is null)
                return new CompactionOutcome(CompactionStatus.NothingToCompact, "当前上下文都落在保留预算内，无需压缩。");
            tail = retained;
            // 被摘要吞掉的用户消息数（上下文里从 RawStartTurn 之后的连续前缀）
            discardedUserTurns = all.Count(message => message.Role == ChatRole.User)
                - tail.Count(message => message.Role == ChatRole.User);
        }

        // 失败也要留下一条可见的结果气泡（否则「正在压缩…」会一直挂在界面上），
        // 成功时的结果气泡由 announceResult 决定：命令路径由 SlashCommands 统一提示，避免重复
        async Task<CompactionOutcome> FailAsync(string message)
        {
            if (announceResult)
            {
                if (inTurn) await AddProgressAsync(message).ConfigureAwait(false);
                else await AddNoticeAsync(message).ConfigureAwait(false);
            }

            return new CompactionOutcome(CompactionStatus.Failed, message);
        }

        // 压缩可能持续几分钟，且期间发送会被拒绝：开始、结果、失败与兜底提示都要插。
        // 轮内自动压缩属于本轮过程，统一用 Progress（否则 notice 会被前端当成轮次边界，把当前轮拆开）；
        // 手动压缩没有活动轮次，保持独立提示。
        if (inTurn) await AddProgressAsync("正在压缩上下文…").ConfigureAwait(false);
        else await AddNoticeAsync("正在压缩上下文…").ConfigureAwait(false);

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

        // 落盘只存正文（summary.md 是纯 Markdown，给人看的），标记由 ConversationStateStore 读写时补
        _state.SaveSummary(summary);
        // 摘要覆盖到「原上下文起点 + 被折叠的用户轮数」，后续请求与重启都按同一 policy 派生
        _state.SaveContextPolicy(
            new ContextPolicy(oldPolicy.StartTurn, oldPolicy.RawStartTurn + discardedUserTurns));
        RaiseSummary();

        // 压缩后旧的实际用量不再对应现有上下文：清空水位，下一次组装请求时立即恢复估算值
        ClearContextUsage();

        var message = $"已压缩上下文：保留最近 {keptTurns} 轮原文" +
                      $"（约 {TokenEstimator.EstimateMessages(tail)} token），摘要 {summary.Length} 字。";
        Logger.Information("context compaction done keptTurns={Turns} summaryChars={Chars} session={Session}",
            keptTurns, summary.Length, Id);
        if (announceResult)
        {
            if (inTurn) await AddProgressAsync(message).ConfigureAwait(false);
            else await AddNoticeAsync(message).ConfigureAwait(false);
        }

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
        // 兜底只在轮内自动压缩失败时触发，属于本轮过程；用 notice 会切段并打断折叠
        await AddProgressAsync($"上下文仍然吃紧，已按轮数丢弃较早的 {dropped} 轮对话。").ConfigureAwait(false);
        // 丢弃后旧的实际用量失效：清空水位，下一次组装请求时立即恢复估算值
        ClearContextUsage();
    }

    /// <summary>
    /// 恢复一条工具记录的完整结果：有文件引用时按引用重读（长度与内容哈希一致才采用）；
    /// 文件已变化或无法读取时回一条明确的「无法还原」提示，绝不把那时的旧正文当成读取结果。
    /// </summary>
    private static string RestoreToolResult(TranscriptEntry turn)
    {
        if (turn.Ref is not { } reference) return turn.Result ?? string.Empty;
        return ToolFileReference.Read(reference) ?? ToolFileReference.UnresolvedNotice;
    }

    /// <summary>一条待重读的工具结果：恢复历史时先放预览，等真正要发请求前再按引用刷新为完整正文。</summary>
    private readonly record struct PendingToolResult(ChatMessage Message, string CallId, TranscriptEntry Turn);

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

    // ===== 快照 =====

    /// <summary>是否正在生成回复（侧栏据此显示加载图标）。phase 为 volatile 字段，读取无需再加锁。</summary>
    public bool IsGenerating => _phase == SessionPhase.Turn;

    private ChatSessionSnapshot BuildSnapshotLocked() => new(
        Id,
        _projection.Messages.Select(message => message.ToState()).ToList(),
        _draft,
        SnapshotAttachmentsLocked(),
        _phase == SessionPhase.Turn,
        SnapshotModelsLocked(),
        _selectedModelKey,
        ReasoningEffortLevels.Normalize(_settings.ChatReasoningEffort),
        ToWorkspace(_workspacePath),
        SnapshotWorkspacesLocked(),
        _usage,
        ContextUsageLocked(),
        _hasOlderMessages);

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
                ContextCompaction.TriggerTokens(window, _settings.ContextCompactionTriggerPercent / 100.0, display.Counted),
                display.Tokens,
                display.Counted,
                display.Parts);
    }

    /// <summary>把当前上下文占用推给界面（模型切换后窗口大小可能变化）。</summary>
    private void EmitContextUsageLocked() =>
        EmitLocked(new ChatOpContextUsage(ContextUsageLocked()));

    private IReadOnlyList<ChatModelState> SnapshotModelsLocked() =>
        [.. _settings.ChatModels.Select(model => new ChatModelState(
            model.Key, model.Provider, model.Name, model.ModelId, model.SupportsReasoning))];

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
        // 记下这次自动截断的值：生成标题时据此判断用户是否已手动改名
        _autoTitle = _title;
    }

    /// <summary>把当前摘要推给管理器落盘（管理器创建子会话时也用它刷新草稿父会话）。</summary>
    internal void RaiseSummary()
    {
        ChatSessionSummary summary;
        lock (_gate)
        {
            var stats = _transcript.GetSummary();
            summary = new ChatSessionSummary(
                _title,
                _workspacePath,
                DateTimeOffset.Now,
                stats.MessageCount,
                stats.LastUserText,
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

    private void Emit(ChatOp op) => Emit([op]);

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
                return _phase != SessionPhase.Idle || _drainingPending || _pendingTurns.Count > 0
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
        ChatTools.ImageExtensions.Contains(Path.GetExtension(path));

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

    private static string NewMessageId(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    private static MessageState NewMessage(
        string kind,
        string text,
        bool? expanded = null,
        bool? reasoningDone = null,
        ChatToolState? tool = null,
        ChatAttachmentState? attachment = null,
        ChatPluginUiState? pluginUi = null,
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
            PluginUi = pluginUi,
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
            _titleCts?.Cancel();
        }

        _pluginUi.UiRequested -= OnPluginUiRequested;
        _pluginUi.UiResolved -= OnPluginUiResolved;
        _files.FileShown -= OnFileShown;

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

        // 标题生成可能仍在等辅助模型响应：会话销毁时一并等待它按取消结束
        Task? titleTask;
        lock (_gate) titleTask = _titleTask;
        if (titleTask is not null)
        {
            try
            {
                await titleTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "title generation ended during dispose session={Session}", Id);
            }
        }
    }
}
