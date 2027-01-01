// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Microsoft.Extensions.AI;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SoufflePet.Core.Chat;

/// <summary>单轮生成循环、用量与排队；事件投影细节见 <see cref="TurnProjector" />。</summary>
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
                EndPhaseLocked(SessionPhase.Turn);
                EmitLocked(new ChatOpTurn(false));
            }

            CompleteIdleIfIdle();
        }
    }

    private void BeginTurnLocked()
    {
        // 旧的等待状态没结束就换新的，会让之前的等待者永远醒不来（例如排队轮次还在处理时又直接发消息）
        _idle?.TrySetResult();
        _phase = SessionPhase.Turn;
        _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        EmitLocked(new ChatOpTurn(true));
    }

    /// <summary>
    /// 一轮对话：写历史/对话记录、插入占位气泡、流式消费事件。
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
        var pluginReminder = await BuildPluginReminderAsync(CancellationToken.None).ConfigureAwait(false);
        CancellationToken token;
        string? workspacePath;

        MessageState reply;
        lock (_gate)
        {
            workspacePath = _workspacePath;
            messageText = messageText.Trim();
            var requestText = BuildUserRequestText(messageText, pluginReminder);
            _history.Add(new ChatMessage(ChatRole.User, requestText));
            _transcript.AddTurn(TranscriptRoles.User, messageText, display: displayText,
                isPlatformNotice: isPlatformNotice, requestText: requestText, time: turnTime);

            reply = NewMessage(ChatMessageKinds.Assistant, string.Empty);
            _reply = reply;
            token = _cts?.Token ?? CancellationToken.None;
            _projection.Add(reply);
        }

        var projector = new TurnProjector(this, model, turnTime, reply);
        var completed = false;
        try
        {
            // 本轮对话内的相对路径、AGENTS.md、技能目录、命令工作目录都按本会话的工作区解析；
            // 用异步上下文而非进程 cwd，多个会话并发生成时互不干扰
            using var workspaceScope = WorkspaceContext.Enter(workspacePath);
            // 插件 UI / 提问请求带上发起会话 id，多会话并发时界面与路由都能准确归属
            using var sessionScope = ToolInvocationContext.EnterSession(Id);
            // 会话目录：文件检查点与 tool-results 都写到本轮会话目录
            using var sessionDirectoryScope = ToolInvocationContext.EnterSessionDirectory(_transcript.SessionDirectory);
            // 本轮统一检查点：开始时即创建（记录轮次边界与当前上下文档位，供对话回滚），
            // 编辑工具首次改文件前再把旧内容快照到 checkpoints/（懒记录）
            using var checkpointScope = ToolInvocationContext.EnterCheckpoint(
                new TurnCheckpoint(_transcript.SessionDirectory, turnTime,
                    _state.ContextPolicy, _state.ContextInputTokens));

            // 回合开始前检查上下文预算（唯一的预算守卫；工具循环中途也用同一方法）
            await GuardContextBudgetAsync(allowDropOnFailure: true, token).ConfigureAwait(false);

            await foreach (var evt in _llm.StreamAsync(model, [.. _history], token, this)
                               .ConfigureAwait(false))
                projector.Consume(evt);

            projector.FinishStream();
            completed = true;
        }
        catch (OperationCanceledException)
        {
            projector.MarkStopped();
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "chat turn failed session={Session}", Id);
            projector.MarkFailed(ex);
        }
        finally
        {
            projector.Teardown();
            lock (_gate)
            {
                _cts?.Dispose();
                _cts = null;
                _reply = null;
                EndPhaseLocked(SessionPhase.Turn);
                EmitLocked(new ChatOpTurn(false));
            }

            RaiseSummary();
            CompleteIdleIfIdle();
            StartPendingTurns();
            // 首轮成功后按需用辅助模型补一个更贴切的标题（后台进行，不阻塞回合）
            if (completed) KickOffTitleGeneration();
        }
    }

    private void RecordUsage(ChatModelConfig model, LlmUsageEvent usage, MessageState? bubble)
    {
        var label = FormatModelLabel(model);
        if (bubble is not null)
        {
            _projection.Patch(bubble, new ChatMessagePatch(Usage: new ChatUsageState(
                usage.InputTokens, usage.OutputTokens, usage.CachedInputTokens, label, DateTimeOffset.Now)));
        }

        lock (_gate)
        {
            var input = (_usage?.InputTokens ?? 0) + usage.InputTokens;
            var output = (_usage?.OutputTokens ?? 0) + usage.OutputTokens;
            var cached = (_usage?.CachedInputTokens ?? 0) + usage.CachedInputTokens;
            _usage = new ChatUsageState(input, output, cached, label, DateTimeOffset.Now);
            var cumulative = _usage;
            EmitLocked(new ChatOpUsage(cumulative));
        }

        _statistics.AddUsage(usage.InputTokens, usage.OutputTokens, usage.CachedInputTokens);
    }

    // ===== 平台消息 / 定时任务 =====

    private void StartPendingTurns()
    {
        lock (_gate)
        {
            if (_disposed || _drainingPending || _phase != SessionPhase.Idle
                || _pendingTurns.Count == 0) return;
            _drainingPending = true;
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
                    if (_disposed || _phase != SessionPhase.Idle || _pendingTurns.Count == 0) break;
                    turn = _pendingTurns.Dequeue();
                    _phase = SessionPhase.Turn;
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
                    _projection.Add(notice);
                }

                if (SelectedModel is not { } model || !IsUsable(model))
                {
                    lock (_gate)
                    {
                        var hint = NewMessage(ChatMessageKinds.Assistant, "当前没有可用的对话模型，无法执行这条提醒。");
                        _projection.Add(hint);
                        EndPhaseLocked(SessionPhase.Turn);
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
            lock (_gate) _drainingPending = false;
            CompleteIdleIfIdle();
            // 处理期间又来了新的系统对话：继续消费
            StartPendingTurns();
        }
    }

    private void CompleteIdleIfIdle()
    {
        lock (_gate)
        {
            if (_phase != SessionPhase.Idle || _drainingPending || _pendingTurns.Count > 0) return;
            _idle?.TrySetResult();
        }
    }
}
