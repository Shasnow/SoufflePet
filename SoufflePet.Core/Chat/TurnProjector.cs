// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text;
using Microsoft.Extensions.AI;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SoufflePet.Core.Chat;

/// <summary>
/// 一轮对话的事件投影：消费 <c>LlmStreamEvent</c>，更新界面气泡并把完成的段落/工具调用写入对话记录。
/// 只在 RunTurnAsync 的一轮内存在；对话记录与界面气泡各自只经 <c>TranscriptStore</c> / <c>MessageProjection</c> 变更。
/// </summary>
public sealed partial class ChatSession
{
    private sealed class TurnProjector(
        ChatSession session,
        ChatModelConfig model,
        DateTimeOffset turnTime,
        MessageState reply)
    {
        private string _segment = string.Empty;
        private readonly StringBuilder _roundReasoning = new();
        private string? _pendingToolText;
        private LlmUsageEvent? _usage;
        private MessageState? _thinking;
        private MessageState? _answered;
        private MessageState _reply = reply;
        private readonly Dictionary<string, MessageState> _toolBubbles = new(StringComparer.Ordinal);

        /// <summary>处理一个流事件：更新气泡、累积段落/思考/用量，工具完成时写入对话记录。</summary>
        public void Consume(LlmStreamEvent evt)
        {
            switch (evt)
            {
                case LlmReasoningDelta reasoningDelta:
                    _roundReasoning.Append(reasoningDelta.Text);
                    if (_segment.Length == 0 && _reply.Text.Length > 0)
                        session._projection.SetText(_reply, string.Empty);

                    if (_thinking is null)
                    {
                        lock (session._gate)
                        {
                            _thinking = NewMessage(ChatMessageKinds.Reasoning, string.Empty,
                                expanded: false, reasoningDone: false);
                            session._projection.Insert(
                                Math.Max(0, session._projection.IndexOf(_reply)), _thinking);
                        }
                    }

                    session._projection.AppendText(_thinking, reasoningDelta.Text);
                    break;

                case LlmTextDelta delta:
                    CollapseThinking();
                    _segment += delta.Text;
                    _answered = _reply;
                    session._projection.SetText(_reply, DisplayText(_segment));
                    break;

                case LlmUsageEvent cumulative:
                    _usage = cumulative;
                    // 每轮响应结束就用服务端报告的实际输入量更新水位：
                    // 工具循环的下一轮请求前，守卫据此判断是否需要压缩
                    session.ApplyUsage(cumulative);
                    break;

                case LlmToolCallStartedEvent started:
                    var bubble = NewMessage(
                        ChatMessageKinds.Tool,
                        FormatToolStarted(started),
                        tool: new ChatToolState(started.Name, started.Arguments, "执行中…",
                            started.Label ?? ToolDisplay.Describe(started.Name, started.Arguments)));
                    bubble.Expanded = false;
                    _toolBubbles[started.CallId] = bubble;
                    AddToolBubble(bubble);
                    break;

                case LlmToolCallEvent call:
                    var toolText = FormatToolCall(call);
                    var toolLabel = call.Label ?? ToolDisplay.Describe(call.Name, call.Arguments);
                    var toolDiffs = call.Diffs;
                    // 结果来自文件内容（read_file）时气泡与会话记录只留引用、不存正文：
                    // 完整正文只进请求历史（模型需要它），界面气泡直接链到原文件
                    var toolReference = call.Reference;
                    var toolResult = toolReference is null ? call.Result : string.Empty;
                    if (_toolBubbles.Remove(call.CallId, out var completed))
                    {
                        // 执行中气泡可能已经由 Started 事件算过标题，事件没带标题时优先保留它
                        var tool = new ChatToolState(call.Name, call.Arguments, toolResult,
                            call.Label ?? completed.Tool?.Label ?? toolLabel, toolDiffs, toolReference);
                        session._projection.SetText(completed, toolText);
                        session._projection.Patch(completed, new ChatMessagePatch(Tool: tool));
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

                    var toolReasoning = _roundReasoning.ToString().Trim() is { Length: > 0 } trimmed
                        ? trimmed
                        : null;
                    _roundReasoning.Clear();
                    var assistantText = _pendingToolText;
                    _pendingToolText = null;
                    session._transcript.AddTurn(TranscriptRoles.Tool, toolText, call.CallId, call.Name,
                        call.Arguments, toolResult, toolReasoning, toolLabel: toolLabel, diffs: toolDiffs,
                        reference: toolReference);
                    session.AddToolHistory(call.CallId, call.Name, call.Arguments, call.Result, toolText,
                        toolReasoning, assistantText);
                    break;
            }
        }

        private void CollapseThinking()
        {
            if (_thinking is not { ReasoningDone: false } bubble) return;
            session._projection.Patch(bubble, new ChatMessagePatch(Expanded: false, ReasoningDone: true));
        }

        /// <summary>提交当前正文段落：对话记录只在这里写一次助手记录。</summary>
        private bool CommitSegment(bool withReasoning, bool pendingForToolCall = false)
        {
            var hasReasoning = withReasoning && _roundReasoning.Length > 0;
            var content = _segment.Trim();
            if (content.Length == 0 && !hasReasoning) return false;

            string? reasoning = null;
            if (pendingForToolCall)
            {
                _pendingToolText = content;
            }
            else
            {
                List<AIContent> contents = [];
                if (hasReasoning)
                {
                    reasoning = _roundReasoning.ToString().Trim();
                    contents.Add(new TextReasoningContent(reasoning));
                    _roundReasoning.Clear();
                }

                contents.Add(new TextContent(content));
                session._history.Add(new ChatMessage(ChatRole.Assistant, contents));
            }

            // 唯一提交点：按段落/工具把助手记录写入对话记录
            session._transcript.AddTurn(TranscriptRoles.Assistant, content, reasoning: reasoning,
                inputTokens: pendingForToolCall ? null : _usage?.InputTokens,
                outputTokens: pendingForToolCall ? null : _usage?.OutputTokens,
                cachedInputTokens: pendingForToolCall ? null : _usage?.CachedInputTokens,
                model: pendingForToolCall ? null : FormatModelLabel(model));
            _segment = string.Empty;
            return true;
        }

        // 插入一条工具记录：没有正文时直接插在占位气泡前；
        // 已有正文则截断旧气泡并为后续回复新开一个占位气泡（两段正文之间夹工具记录）。
        private void AddToolBubble(MessageState message)
        {
            CollapseThinking();
            _thinking = null;

            lock (session._gate)
            {
                var index = session._projection.IndexOf(_reply);
                if (index < 0) index = session._projection.Count;

                if (_segment.Trim().Length == 0)
                {
                    // 没有正文：工具记录插在占位气泡前，沿用同一个占位气泡
                    _reply.Text = string.Empty;
                    session._projection.Insert(index, message);
                }
                else
                {
                    CommitSegment(withReasoning: false, pendingForToolCall: true);
                    session._projection.Insert(index + 1, message);

                    var fresh = NewMessage(ChatMessageKinds.Assistant, string.Empty);
                    session._reply = fresh;
                    _reply = fresh;
                    session._projection.Insert(index + 2, fresh);
                }
            }
        }

        /// <summary>流结束后的收尾：补空回复占位或移除空气泡。</summary>
        public void FinishStream()
        {
            if (_segment.Length != 0) return;

            if (_roundReasoning.Length > 0)
            {
                session._projection.SetText(_reply, BlankText);
            }
            else if (_answered is null)
            {
                session._projection.SetText(_reply, "（没有收到回复）");
            }
            else
            {
                lock (session._gate) session._projection.Remove(_reply);
            }
        }

        public void MarkStopped()
        {
            if (_segment.Length == 0 && _reply.Text.Length == 0)
                session._projection.SetText(_reply, "（已停止）");
        }

        public void MarkFailed(Exception ex)
        {
            var error = $"请求失败：{ex.Message}";
            session._projection.SetText(_reply, _segment.Length == 0 ? error : $"{_segment}\n\n[{error}]");
        }

        /// <summary>轮末清理：中断中的工具气泡、未提交正文、用量补记与累计。</summary>
        public void Teardown()
        {
            CollapseThinking();

            // 停止或出错时仍在「执行中」的工具记录标记为中断
            foreach (var pending in _toolBubbles.Values)
            {
                var text = pending.Text + "\n（已中断）";
                var tool = pending.Tool is { } current
                    ? current with { Result = current.Result.Length > 0 ? $"{current.Result}\n（已中断）" : "（已中断）" }
                    : new ChatToolState(string.Empty, string.Empty, "（已中断）");
                session._projection.SetText(pending, text);
                session._projection.Patch(pending, new ChatMessagePatch(Tool: tool));
            }

            // 工具调用被打断时，调用前的正文还没并进历史
            if (_pendingToolText is { Length: > 0 } leftovers)
            {
                _pendingToolText = null;
                var pendingReasoning = _roundReasoning.ToString().Trim();
                _roundReasoning.Clear();
                List<AIContent> contents = [];
                if (pendingReasoning.Length > 0) contents.Add(new TextReasoningContent(pendingReasoning));
                contents.Add(new TextContent(leftovers));
                session._history.Add(new ChatMessage(ChatRole.Assistant, contents));
            }

            var committed = CommitSegment(withReasoning: true);
            if (_usage is null) return;
            if (!committed)
            {
                session._transcript.AttachUsageToLastTurn(turnTime, _usage.InputTokens, _usage.OutputTokens,
                    _usage.CachedInputTokens, FormatModelLabel(model));
            }

            session.RecordUsage(model, _usage, _answered);
        }
    }
}
