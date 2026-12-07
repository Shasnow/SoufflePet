// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Serilog;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SoufflePet.Core.Chat;

/// <summary>审批、提问、文件展示/编辑等交互回调。</summary>
public sealed partial class ChatSession
{
    /// <summary>提醒气泡里的单行摘要：折叠换行并截断，完整内容仍放在给模型的提示里。</summary>
    public static string PreviewNotice(string content)
    {
        var singleLine = content.ReplaceLineEndings(" ").Trim();
        return singleLine.Length <= PlatformNoticePreviewLength
            ? singleLine
            : singleLine[..PlatformNoticePreviewLength] + "…";
    }

    // ===== 审批 / 提问 / 展示文件 =====

    /// <summary>
    /// 审批 / 提问请求是否归属当前会话：优先看请求携带的会话 id；
    /// 老调用没有带 id 时退回异步上下文里的当前轮次。
    /// </summary>
    private bool TargetsThisSession(string? sessionId) =>
        sessionId is { Length: > 0 }
            ? string.Equals(sessionId, Id, StringComparison.Ordinal)
            : ReferenceEquals(CurrentTurn.Value, this);

    private void OnApprovalRequested(ToolApprovalRequest request)
    {
        // 事件是多播：非当前轮次的会话必须安静地忽略，绝不能在这里 Cancel，
        // 否则会先把真正发起审批的会话的请求取消掉。
        if (!TargetsThisSession(request.SessionId)) return;
        if (_disposed)
        {
            request.Cancel();
            return;
        }

        int index;
        MessageState message;
        lock (_gate)
        {
            if (!_generating || _approvalRequest is not null)
            {
                request.Cancel();
                return;
            }

            var action = ApprovalAction(request.ToolName);
            message = NewMessage(
                ChatMessageKinds.Approval,
                $"模型请求{action}，等待你的确认",
                approval: new ChatApprovalState(request.ToolName, request.Arguments, Pending: true));

            index = _reply is { } reply ? _messages.IndexOf(reply) : -1;
            if (index < 0) index = _messages.Count;
            var beforeId = index < _messages.Count ? _messages[index].Id : null;
            _messages.Insert(index, message);
            _approvalRequest = request;
            _approvalMessageId = message.Id;
            EmitLocked(new ChatOpMessageInsert(index, message.ToState(), beforeId));
        }

        request.Resolved += () => OnApprovalResolved(request);
        if (request.Outcome != ToolApprovalOutcome.Pending) OnApprovalResolved(request);
    }

    private void OnApprovalResolved(ToolApprovalRequest request)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_approvalRequest, request)) return;

            var message = _messages.FirstOrDefault(m => string.Equals(m.Id, _approvalMessageId, StringComparison.Ordinal));
            _approvalRequest = null;
            _approvalMessageId = null;
            if (message?.Approval is not { } approval) return;

            var outcome = request.Outcome switch
            {
                ToolApprovalOutcome.Approved => "approved",
                ToolApprovalOutcome.Rejected => "rejected",
                ToolApprovalOutcome.Canceled => "cancelled",
                _ => approval.Outcome,
            };
            message.Approval = approval with { Pending = false, Outcome = outcome };
            EmitLocked(new ChatOpMessagePatchOp(message.Id, new ChatMessagePatch(Approval: message.Approval)));
        }
    }

    private void OnQuestionAsked(UserQuestionRequest request)
    {
        // 同审批：非当前轮次的会话只忽略，不能替发起会话取消提问。
        if (!TargetsThisSession(request.SessionId)) return;
        if (_disposed)
        {
            request.Cancel();
            return;
        }

        ChatAskState ask;
        lock (_gate)
        {
            if (!_generating)
            {
                request.Cancel();
                return;
            }

            // 同一时间只保留一个面板：旧请求按取消处理，避免它的工具调用一直等
            _askRequest?.Cancel();

            var questions = request.Questions
                .Select(question => new ChatAskQuestionState(
                    question.Text,
                    question.Options.Select(option =>
                        new ChatAskOptionState(option.Text, option.Description)).ToList()))
                .ToList();

            _askRequest = request;
            _ask = new ChatAskState(NewMessageId("ask"), questions);
            ask = _ask;
            EmitLocked(new ChatOpAsk(ask));
        }

        request.Resolved += () => OnQuestionResolved(request);
        if (request.IsResolved) OnQuestionResolved(request);
    }

    private void OnQuestionResolved(UserQuestionRequest request)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_askRequest, request)) return;
            _askRequest = null;
            _ask = null;
            EmitLocked(new ChatOpAsk(null));
        }
    }

    private void OnFileShown(ChatFileDisplay display)
    {
        if (!ReferenceEquals(CurrentTurn.Value, this) || _disposed) return;

        try
        {
            int index;
            long? size = null;
            if (File.Exists(display.FilePath)) size = new FileInfo(display.FilePath).Length;

            var message = NewMessage(
                ChatMessageKinds.Attachment,
                string.Empty,
                attachment: new ChatAttachmentState(NewMessageId("att"), display.FileName,
                    display.FilePath, display.IsImage, null, size));

            lock (_gate)
            {
                index = _reply is { } reply ? _messages.IndexOf(reply) : -1;
                if (index < 0) index = _messages.Count;
                var beforeId = index < _messages.Count ? _messages[index].Id : null;
                _messages.Insert(index, message);
                EmitLocked(new ChatOpMessageInsert(index, message.ToState(), beforeId));
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "show local file {Path} failed", display.FilePath);
        }
    }

    private void OnFileEdited(ChatFileEdit edit)
    {
        if (!ReferenceEquals(CurrentTurn.Value, this) || _disposed) return;

        // 工具在返回前记录差异；这里按 callId 缓存，等 LlmToolCallEvent 到达时并入工具气泡
        lock (_gate) _pendingDiffs[edit.CallId] = edit.Diffs;
    }

    private IReadOnlyList<ChatFileDiffState>? TakePendingDiffs(string callId)
    {
        lock (_gate)
        {
            return _pendingDiffs.Remove(callId, out var diffs) && diffs.Count > 0 ? diffs : null;
        }
    }

    private static IReadOnlyList<UserAnswer> ParseAnswers(JsonElement payload)
    {
        var answers = new List<UserAnswer>();
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("answers", out var array)
            || array.ValueKind != JsonValueKind.Array)
            return answers;

        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var question = item.TryGetProperty("question", out var q) ? q.GetString() ?? string.Empty : string.Empty;
            var answer = item.TryGetProperty("answer", out var a) ? a.GetString() ?? string.Empty : string.Empty;
            if (answer.Trim().Length > 0) answers.Add(new UserAnswer(question, answer.Trim()));
        }

        return answers;
    }
}
