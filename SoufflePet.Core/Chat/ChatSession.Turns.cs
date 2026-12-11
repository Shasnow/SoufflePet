// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Serilog;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SoufflePet.Core.Chat;

/// <summary>单轮生成循环、工具调用、用量与排队。</summary>
public sealed partial class ChatSession
{
    // ===== 会话轮次 =====

    private void StartTurn(
        ChatModelConfig model,
        string messageText,
        string displayText,
        bool isPlatformNotice,
        DateTimeOffset turnTime)
    {
        _turnTask = Task.Run(() => RunTurnSafelyAsync(model, messageText, displayText, isPlatformNotice, turnTime));
    }

    /// <summary>兜底：RunTurn 在进入自身 try/finally 之前出错时，不能让会话永远停在「生成中」。</summary>
    private async Task RunTurnSafelyAsync(
        ChatModelConfig model,
        string messageText,
        string? displayText,
        bool isPlatformNotice,
        DateTimeOffset turnTime)
    {
        try
        {
            await RunTurnAsync(model, messageText, displayText, isPlatformNotice, turnTime).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "chat turn failed before stream session={Session}", Id);
            lock (_gate)
            {
                _cts?.Dispose();
                _cts = null;
                _reply = null;
                _generating = false;
                EmitLocked(new ChatOpTurn(false));
            }

            CompleteIdleIfIdle();
        }
    }

    private void BeginTurnLocked()
    {
        // 旧的等待状态没结束就换新的，会让之前的等待者永远醒不来（例如排队轮次还在处理时又直接发消息）
        _idle?.TrySetResult();
        _generating = true;
        _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        EmitLocked(new ChatOpTurn(true));
    }

    /// <summary>
    /// 一轮对话：写历史/长期记忆、插入占位气泡、流式消费事件。
    /// 手输发送（用户气泡已插入）与平台消息/定时任务共用这条链路。
    /// </summary>
    private async Task RunTurnAsync(
        ChatModelConfig model,
        string messageText,
        string? displayText,
        bool isPlatformNotice,
        DateTimeOffset turnTime)
    {
        // 恢复历史时留下的预览工具结果，在真正发请求前补齐完整正文（懒加载，避免打开会话时同步读盘）
        ResolveLazyToolResults();
        var segment = string.Empty;
        string? pendingToolText = null;
        var roundReasoning = new StringBuilder();
        MessageState? thinking = null;
        MessageState? answered = null;
        LlmUsageEvent? usage = null;
        var toolBubbles = new Dictionary<string, MessageState>(StringComparer.Ordinal);
        CancellationToken token;
        string? workspacePath;

        MessageState reply;
        lock (_gate)
        {
            workspacePath = _workspacePath;
            messageText = messageText.Trim();
            var requestText = BuildUserRequestText(messageText);
            _history.Add(new ChatMessage(ChatRole.User, requestText));
            _memory.AddTurn(ChatMemory.UserRole, messageText, display: displayText,
                isPlatformNotice: isPlatformNotice, requestText: requestText, time: turnTime);

            reply = NewMessage(ChatMessageKinds.Assistant, string.Empty);
            _reply = reply;
            _messages.Add(reply);
            token = _cts?.Token ?? CancellationToken.None;
            EmitLocked(new ChatOpMessageAdd(reply.ToState()));
        }

        void CollapseThinking()
        {
            if (thinking is not { ReasoningDone: false } bubble) return;
            bubble.ReasoningDone = true;
            bubble.Expanded = false;
            Emit(new ChatOpMessagePatchOp(bubble.Id,
                new ChatMessagePatch(Expanded: false, ReasoningDone: true)));
        }

        bool CommitSegment(bool withReasoning, bool pendingForToolCall = false)
        {
            var hasReasoning = withReasoning && roundReasoning.Length > 0;
            var content = segment.Trim();
            if (content.Length == 0 && !hasReasoning) return false;

            if (pendingForToolCall)
            {
                pendingToolText = content;
                _memory.AddTurn(ChatMemory.AssistantRole, content);
                segment = string.Empty;
                return true;
            }

            List<AIContent> contents = [];
            string? reasoning = null;
            if (hasReasoning)
            {
                reasoning = roundReasoning.ToString().Trim();
                contents.Add(new TextReasoningContent(reasoning));
                roundReasoning.Clear();
            }

            contents.Add(new TextContent(content));
            _history.Add(new ChatMessage(ChatRole.Assistant, contents));
            _memory.AddTurn(ChatMemory.AssistantRole, content, reasoning: reasoning,
                inputTokens: usage?.InputTokens,
                outputTokens: usage?.OutputTokens,
                cachedInputTokens: usage?.CachedInputTokens,
                model: FormatModelLabel(model));
            segment = string.Empty;
            return true;
        }

        // 插入一条工具记录：没有正文时直接插在占位气泡前；
        // 已有正文则截断旧气泡并为后续回复新开一个占位气泡（两段正文之间夹工具记录）。
        void AddToolBubble(MessageState message)
        {
            CollapseThinking();
            thinking = null;

            int toolIndex;
            MessageState? fresh = null;
            int freshIndex = -1;
            string? toolBeforeId = null;
            string? freshBeforeId = null;
            lock (_gate)
            {
                var index = _messages.IndexOf(reply);
                if (index < 0) index = _messages.Count;

                if (segment.Trim().Length == 0)
                {
                    // 没有正文：工具记录插在占位气泡前，沿用同一个占位气泡
                    reply.Text = string.Empty;
                    toolBeforeId = index < _messages.Count ? _messages[index].Id : null;
                    _messages.Insert(index, message);
                    toolIndex = index;
                }
                else
                {
                    CommitSegment(withReasoning: false, pendingForToolCall: true);
                    toolBeforeId = index + 1 < _messages.Count ? _messages[index + 1].Id : null;
                    _messages.Insert(index + 1, message);
                    toolIndex = index + 1;

                    fresh = NewMessage(ChatMessageKinds.Assistant, string.Empty);
                    freshIndex = index + 2;
                    _reply = fresh;
                    reply = fresh;
                    freshBeforeId = freshIndex < _messages.Count ? _messages[freshIndex].Id : null;
                    _messages.Insert(freshIndex, fresh);
                }
            }

            Emit(new ChatOpMessageInsert(toolIndex, message.ToState(), toolBeforeId));
            if (fresh is not null) Emit(new ChatOpMessageInsert(freshIndex, fresh.ToState(), freshBeforeId));
        }

        try
        {
            CurrentTurn.Value = this;
            // 本轮对话内的相对路径、AGENTS.md、技能目录、命令工作目录都按本会话的工作区解析；
            // 用异步上下文而非进程 cwd，多个会话并发生成时互不干扰
            using var workspaceScope = WorkspaceContext.Enter(workspacePath);
            // 审批 / 提问请求带上发起会话 id，多会话并发时界面与路由都能准确归属
            using var sessionScope = ToolInvocationContext.EnterSession(Id);
            // 会话目录：文件检查点与 tool-results 都写到本轮会话目录
            using var sessionDirectoryScope = ToolInvocationContext.EnterSessionDirectory(_memory.SessionDirectory);
            // 本轮统一检查点：开始时即创建（记录轮次边界与当前上下文档位，供对话回滚），
            // 编辑工具首次改文件前再把旧内容快照到 checkpoints/（懒记录）
            using var checkpointScope = ToolInvocationContext.EnterCheckpoint(
                new TurnCheckpoint(_memory.SessionDirectory, turnTime,
                    _memory.WindowTurns, _memory.ContextInputTokens));
            // 上下文水位：以上一次响应返回的实际输入量判断，达到窗口 90% 时先把较早历史压成摘要。
            // 请求前不做本地估算：界面与压缩触发都只使用服务端报告的真实用量。
            int? usedTokens;
            lock (_gate) usedTokens = _contextTokensFromUsage;
            if (usedTokens is { } tokens
                && ContextCompaction.ShouldCompress(tokens, ResolveContextWindow(model)))
            {
                var outcome = await CompactCoreAsync(model, announceResult: true, token).ConfigureAwait(false);
                // 压缩失败时退回按轮数丢弃：否则这次请求仍按超窗的全量历史发出，只会换来上游的
                // 「上下文超长」错误，用户也看不出是在哪一步出的问题（失败原因已由压缩自己插了气泡）
                if (outcome.Status == CompactionStatus.Failed)
                    await DropOldestTurnsAfterFailureAsync().ConfigureAwait(false);
                else if (outcome.Status == CompactionStatus.NothingToCompact)
                    // 超窗的部分不在可丢弃的历史里（系统提示词/工具定义本身体积就很大，或历史只有一轮），
                    // 按轮数丢弃也腾不出空间，直接记日志，不做无谓的历史破坏
                    Logger.Warning("context over window but nothing to compact: history already within keep budget");
            }

            await foreach (var evt in _llm.StreamAsync(model, [.. _history], token, this)
                               .ConfigureAwait(false))
            {
                switch (evt)
                {
                    case LlmReasoningDelta reasoningDelta:
                        roundReasoning.Append(reasoningDelta.Text);
                        if (segment.Length == 0 && reply.Text.Length > 0)
                        {
                            reply.Text = string.Empty;
                            Emit(new ChatOpMessageText(reply.Id, "set", string.Empty));
                        }

                        if (thinking is null)
                        {
                            int index;
                            string? beforeId;
                            lock (_gate)
                            {
                                thinking = NewMessage(ChatMessageKinds.Reasoning, string.Empty,
                                    expanded: false, reasoningDone: false);
                                index = Math.Max(0, _messages.IndexOf(reply));
                                beforeId = index < _messages.Count ? _messages[index].Id : null;
                                _messages.Insert(index, thinking);
                            }

                            Emit(new ChatOpMessageInsert(index, thinking.ToState(), beforeId));
                        }

                        thinking.Text += reasoningDelta.Text;
                        Emit(new ChatOpMessageText(thinking.Id, "append", reasoningDelta.Text));
                        break;

                    case LlmTextDelta delta:
                        CollapseThinking();
                        segment += delta.Text;
                        var display = DisplayText(segment);
                        reply.Text = display;
                        answered = reply;
                        Emit(new ChatOpMessageText(reply.Id, "set", display));
                        break;

                    case LlmUsageEvent cumulative:
                        usage = cumulative;
                        // 每轮响应结束就用服务端报告的实际输入量更新水位：
                        // 工具循环的下一轮请求前，守卫据此判断是否需要压缩
                        ApplyUsage(cumulative);
                        break;

                    case LlmToolCallStartedEvent started:
                        var bubble = NewMessage(
                            ChatMessageKinds.Tool,
                            FormatToolStarted(started),
                            tool: new ChatToolState(started.Name, started.Arguments, "执行中…",
                                started.Label ?? ToolDisplay.Describe(started.Name, started.Arguments)));
                        bubble.Expanded = false;
                        toolBubbles[started.CallId] = bubble;
                        AddToolBubble(bubble);
                        break;

                    case LlmToolCallEvent call:
                        var toolText = FormatToolCall(call);
                        var toolLabel = call.Label ?? ToolDisplay.Describe(call.Name, call.Arguments);
                        var toolDiffs = TakePendingDiffs(call.CallId);
                        // 结果来自文件内容（read_file）时只在气泡与会话记录里留预览，
                        // 完整正文由请求历史持有（模型需要它），界面气泡直接链到原文件
                        var toolReference = call.Reference;
                        var toolResult = toolReference is null
                            ? call.Result
                            : ToolFileReference.Preview(call.Result);
                        if (toolBubbles.Remove(call.CallId, out var completed))
                        {
                            completed.Text = toolText;
                            // 执行中气泡可能已经由 Started 事件算过标题，事件没带标题时优先保留它
                            completed.Tool = new ChatToolState(call.Name, call.Arguments, toolResult,
                                call.Label ?? completed.Tool?.Label ?? toolLabel, toolDiffs, toolReference);
                            Emit(new ChatOpMessageText(completed.Id, "set", toolText));
                            Emit(new ChatOpMessagePatchOp(completed.Id,
                                new ChatMessagePatch(Tool: completed.Tool)));
                        }
                        else
                        {
                            var late = NewMessage(
                                ChatMessageKinds.Tool,
                                toolText,
                                tool: new ChatToolState(call.Name, call.Arguments, toolResult, toolLabel, toolDiffs,
                                    toolReference));
                            late.Expanded = false;
                            AddToolBubble(late);
                        }

                        var toolReasoning = roundReasoning.ToString().Trim() is { Length: > 0 } trimmed
                            ? trimmed
                            : null;
                        roundReasoning.Clear();
                        var assistantText = pendingToolText;
                        pendingToolText = null;
                        _memory.AddTurn(ChatMemory.ToolRole, toolText, call.CallId, call.Name, call.Arguments,
                            toolResult, toolReasoning, toolLabel: toolLabel, diffs: toolDiffs,
                            reference: toolReference);
                        AddToolHistory(call.CallId, call.Name, call.Arguments, call.Result, toolText,
                            toolReasoning, assistantText);
                        break;
                }
            }

            if (segment.Length == 0)
            {
                if (roundReasoning.Length > 0)
                {
                    reply.Text = BlankText;
                    Emit(new ChatOpMessageText(reply.Id, "set", BlankText));
                }
                else if (answered is null)
                {
                    reply.Text = "（没有收到回复）";
                    Emit(new ChatOpMessageText(reply.Id, "set", reply.Text));
                }
                else
                {
                    lock (_gate) _messages.Remove(reply);
                    Emit(new ChatOpMessageRemove(reply.Id));
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (segment.Length == 0 && reply.Text.Length == 0)
            {
                reply.Text = "（已停止）";
                Emit(new ChatOpMessageText(reply.Id, "set", reply.Text));
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "chat turn failed session={Session}", Id);
            var error = $"请求失败：{ex.Message}";
            reply.Text = segment.Length == 0 ? error : $"{segment}\n\n[{error}]";
            Emit(new ChatOpMessageText(reply.Id, "set", reply.Text));
        }
        finally
        {
            CurrentTurn.Value = null;
            lock (_gate) _pendingDiffs.Clear();
            CollapseThinking();

            // 停止或出错时仍在「执行中」的工具记录标记为中断
            foreach (var pending in toolBubbles.Values)
            {
                pending.Text += "\n（已中断）";
                pending.Tool = pending.Tool is { } tool
                    ? tool with { Result = tool.Result.Length > 0 ? $"{tool.Result}\n（已中断）" : "（已中断）" }
                    : new ChatToolState(string.Empty, string.Empty, "（已中断）");
                Emit(new ChatOpMessageText(pending.Id, "set", pending.Text));
                Emit(new ChatOpMessagePatchOp(pending.Id, new ChatMessagePatch(Tool: pending.Tool)));
            }

            // 工具调用被打断时，调用前的正文还没并进历史
            if (pendingToolText is { Length: > 0 } leftovers)
            {
                pendingToolText = null;
                var pendingReasoning = roundReasoning.ToString().Trim();
                roundReasoning.Clear();
                List<AIContent> contents = [];
                if (pendingReasoning.Length > 0) contents.Add(new TextReasoningContent(pendingReasoning));
                contents.Add(new TextContent(leftovers));
                _history.Add(new ChatMessage(ChatRole.Assistant, contents));
            }

            var committed = CommitSegment(withReasoning: true);
            _memory.SaveWindowTurns(CountHistoryUserTurns());

            if (usage is not null)
            {
                if (!committed)
                {
                    _memory.AttachUsageToLastTurn(turnTime, usage.InputTokens, usage.OutputTokens,
                        usage.CachedInputTokens, FormatModelLabel(model));
                }

                RecordUsage(model, usage, answered);
            }

            lock (_gate)
            {
                _cts?.Dispose();
                _cts = null;
                _reply = null;
                _generating = false;
                EmitLocked(new ChatOpTurn(false));
            }

            TrimMessages();
            RaiseSummary();
            CompleteIdleIfIdle();
            StartPendingTurns();
        }
    }

    private void RecordUsage(ChatModelConfig model, LlmUsageEvent usage, MessageState? bubble)
    {
        var label = FormatModelLabel(model);
        if (bubble is not null)
        {
            bubble.Usage = new ChatUsageState(usage.InputTokens, usage.OutputTokens, usage.CachedInputTokens,
                label, DateTimeOffset.Now);
            Emit(new ChatOpMessagePatchOp(bubble.Id, new ChatMessagePatch(Usage: bubble.Usage)));
        }

        ChatUsageState cumulative;
        lock (_gate)
        {
            var input = (_usage?.InputTokens ?? 0) + usage.InputTokens;
            var output = (_usage?.OutputTokens ?? 0) + usage.OutputTokens;
            var cached = (_usage?.CachedInputTokens ?? 0) + usage.CachedInputTokens;
            _usage = new ChatUsageState(input, output, cached, label, DateTimeOffset.Now);
            cumulative = _usage;
            EmitLocked(new ChatOpUsage(cumulative));
        }

        _statistics.AddUsage(usage.InputTokens, usage.OutputTokens, usage.CachedInputTokens);
    }

    // ===== 平台消息 / 定时任务 =====

    private void StartPendingTurns()
    {
        lock (_gate)
        {
            if (_disposed || _processingPending || _generating || _compacting || _rollingBack
                || _pendingTurns.Count == 0) return;
            _processingPending = true;
        }

        _pendingTask = ProcessPendingTurnsAsync();
    }

    private async Task ProcessPendingTurnsAsync()
    {
        try
        {
            while (true)
            {
                PendingTurn turn;
                DateTimeOffset turnTime;
                lock (_gate)
                {
                    if (_disposed || _generating || _compacting || _rollingBack || _pendingTurns.Count == 0) break;
                    turn = _pendingTurns.Dequeue();
                    _generating = true;
                    // 复用上一轮尚未完成的等待状态：等待者（子代理 wait_agent / 测试）要一直等到
                    // 包括排队消息在内的所有轮次结束，不能被中途替换成新的 TCS 而永远醒不来。
                    if (_idle is null || _idle.Task.IsCompleted)
                        _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _cts?.Dispose();
                    _cts = new CancellationTokenSource();
                    EmitLocked(new ChatOpTurn(true));

                    // 出队时才取时间：入队时刻可能早于上一轮记录，用入队时间当边界会误伤更早的轮次
                    turnTime = DateTimeOffset.Now;
                    var notice = NewMessage(ChatMessageKinds.Notice, turn.Display, rawText: turn.Prompt,
                        time: turnTime);
                    _messages.Add(notice);
                    EmitLocked(new ChatOpMessageAdd(notice.ToState()));
                }

                if (SelectedModel is not { } model || !IsUsable(model))
                {
                    lock (_gate)
                    {
                        var hint = NewMessage(ChatMessageKinds.Assistant, "当前没有可用的对话模型，无法执行这条提醒。");
                        _messages.Add(hint);
                        EmitLocked(new ChatOpMessageAdd(hint.ToState()));
                        _generating = false;
                        EmitLocked(new ChatOpTurn(false));
                    }

                    CompleteIdleIfIdle();
                    continue;
                }

                await RunTurnSafelyAsync(model, turn.Prompt, turn.Display, turn.IsPlatformNotice, turnTime)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_gate) _processingPending = false;
            CompleteIdleIfIdle();
            // 处理期间又来了新的系统对话：继续消费
            StartPendingTurns();
        }
    }

    private void CompleteIdleIfIdle()
    {
        lock (_gate)
        {
            if (_generating || _processingPending || _pendingTurns.Count > 0) return;
            _idle?.TrySetResult();
        }
    }
}
