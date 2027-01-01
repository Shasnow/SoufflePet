// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Plugins.PlanTodo;

/// <summary>todo 工具接收的一条任务。</summary>
public sealed class PlanTodoItemInput
{
    [Description("Task content, one short sentence")]
    public string Content { get; set; } = string.Empty;

    [Description("Task status: pending, in_progress or completed")]
    public string Status { get; set; } = string.Empty;
}

/// <summary>/plan 命令、todo 工具与 submit_plan 工具。</summary>
public sealed partial class PlanTodoPlugin
{
    private async Task<PluginCommandResult> ExecutePlanCommandAsync(
        PluginCommandContext context,
        CancellationToken cancellationToken)
    {
        if (_disposed) return new PluginCommandResult(false, "计划与任务插件已停用。");
        if (string.IsNullOrWhiteSpace(context.SessionId))
            return new PluginCommandResult(false, "无法确定当前会话，/plan 未执行。");

        if (!string.IsNullOrWhiteSpace(context.Argument))
            return new PluginCommandResult(false, "用法：/plan（再次输入 /plan 退出计划模式，不需要参数）。");

        bool enabled;
        CancellationTokenSource? pendingApproval = null;
        lock (_gate)
        {
            var state = GetOrCreateStateLocked(context.SessionId);
            if (state.PlanMode)
            {
                LeavePlanModeLocked(state);
                pendingApproval = TakePendingApprovalLocked(context.SessionId);
                enabled = false;
            }
            else
            {
                state.PlanMode = true;
                state.AwaitingApproval = false;
                enabled = true;
            }
        }

        CancelSafely(pendingApproval);
        await SaveAsync(context.SessionId, cancellationToken).ConfigureAwait(false);
        await RefreshSlotAsync(context.SessionId, cancellationToken).ConfigureAwait(false);

        return enabled
            ? new PluginCommandResult(true,
                "已进入计划模式：模型将先只读调研并提交计划，你批准后才会开始执行。再次输入 /plan 可退出。")
            : new PluginCommandResult(true, "已退出计划模式，恢复正常工具权限。");
    }

    private async Task<string> TodoAsync(
        [Description("Complete task list; each item has content and status (pending, in_progress, completed); pass [] to clear")]
        PlanTodoItemInput[]? items,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) return "任务列表更新失败：计划与任务插件已停用。";

        var sessionId = Context.CurrentSessionId;
        if (string.IsNullOrWhiteSpace(sessionId))
            return "任务列表更新失败：当前没有会话上下文。";

        if (items is null)
            return "任务列表更新失败：items 不能为空；清空列表请传入空数组 []。";
        if (items.Length > MaxTodos)
            return $"任务列表更新失败：最多 {MaxTodos} 项，本次收到 {items.Length} 项。";

        var todos = new List<TodoEntry>(items.Length);
        var inProgress = 0;
        for (var index = 0; index < items.Length; index++)
        {
            var item = items[index];
            if (item is null)
                return $"任务列表更新失败：第 {index + 1} 项为空。";

            var content = (item.Content ?? string.Empty).Trim();
            if (content.Length == 0)
                return $"任务列表更新失败：第 {index + 1} 项缺少 content。";
            if (content.Length > MaxTodoLength)
                return $"任务列表更新失败：第 {index + 1} 项内容超过 {MaxTodoLength} 字。";

            var status = NormalizeStatus(item.Status);
            if (status is null)
                return $"任务列表更新失败：第 {index + 1} 项状态「{item.Status}」无效，只能是 pending、in_progress 或 completed。";
            if (status == StatusInProgress && ++inProgress > 1)
                return "任务列表更新失败：最多只能有一个进行中（in_progress）的任务。";

            todos.Add(new TodoEntry { Content = content, Status = status });
        }

        var done = todos.Count(item => item.Status == StatusCompleted);
        var allCompleted = todos.Count > 0 && done == todos.Count;
        lock (_gate) GetOrCreateStateLocked(sessionId).Todos = allCompleted ? [] : todos;

        await SaveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        await RefreshSlotAsync(sessionId, cancellationToken).ConfigureAwait(false);

        if (todos.Count == 0) return "已清空任务列表。";
        if (allCompleted)
            return $"全部任务已完成（{done}/{todos.Count}），任务列表面板已收起。";

        var builder = new StringBuilder($"已更新任务列表（{done}/{todos.Count} 完成）：");
        foreach (var item in todos)
        {
            var marker = item.Status switch
            {
                StatusCompleted => "✓",
                StatusInProgress => "▸",
                _ => "○",
            };
            builder.Append('\n').Append(marker).Append(' ').Append(item.Content);
            if (item.Status == StatusInProgress) builder.Append("（进行中）");
        }

        return builder.ToString();
    }

    private async Task<string> SubmitPlanAsync(
        [Description("The complete execution plan in Markdown, including the steps you will take")]
        string? plan,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) return "提交计划失败：计划与任务插件已停用。";

        var sessionId = Context.CurrentSessionId;
        if (string.IsNullOrWhiteSpace(sessionId))
            return "提交计划失败：当前没有会话上下文。";

        var text = (plan ?? string.Empty).Trim();
        if (text.Length == 0) return "提交计划失败：plan 不能为空。";
        if (text.Length > MaxPlanLength) return $"提交计划失败：计划内容不能超过 {MaxPlanLength} 字。";

        var approvalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            lock (_gate)
            {
                if (!_states.TryGetValue(sessionId, out var state) || !state.PlanMode)
                    return "当前不在计划模式，无需提交计划；请直接开始执行任务。";
                if (state.AwaitingApproval)
                    return "已有一个计划正在等待用户批准，请等待用户操作。";
                state.AwaitingApproval = true;
                _pendingApprovals[sessionId] = approvalCts;
            }

            await RefreshSlotAsync(sessionId, CancellationToken.None).ConfigureAwait(false);

            var view = new PluginUiView(
                "计划待批准",
                "批准后会退出计划模式并开始执行；需要调整时可填写意见后点击「要求修改」。",
                PluginUi.Stack(
                    8,
                    PluginUi.Code(text),
                    PluginUi.Textarea(FeedbackField, "拒绝时可填写修改意见…"),
                    PluginUi.Row(
                        8,
                        PluginUi.Button(RejectAction, "要求修改"),
                        PluginUi.Button(ApproveAction, "批准并执行", "primary"))),
                Dismissible: true)
            {
                Slot = PluginUiSlots.ComposerPanel,
            };

            PluginUiResult? result = null;
            try
            {
                result = await Context.Ui.ShowAsync(view, approvalCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                result = null;
            }
            catch (Exception ex)
            {
                Context.Logger.LogWarning(ex, "展示计划审批界面失败");
            }

            if (_disposed) return "插件已停用，计划未提交。";

            var approved = string.Equals(result?.ActionId, ApproveAction, StringComparison.Ordinal);
            var rejected = string.Equals(result?.ActionId, RejectAction, StringComparison.Ordinal);
            var feedback = rejected
                && result!.Values.TryGetValue(FeedbackField, out var raw)
                ? (raw ?? string.Empty).Trim()
                : string.Empty;

            bool stillPlanMode;
            lock (_gate)
            {
                if (_pendingApprovals.TryGetValue(sessionId, out var current)
                    && ReferenceEquals(current, approvalCts))
                {
                    _pendingApprovals.Remove(sessionId);
                }

                stillPlanMode = false;
                if (_states.TryGetValue(sessionId, out var state))
                {
                    state.AwaitingApproval = false;
                    if (approved) LeavePlanModeLocked(state);
                    stillPlanMode = state.PlanMode;
                }
            }

            await SaveAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            await RefreshSlotAsync(sessionId, CancellationToken.None).ConfigureAwait(false);

            if (approved)
                return "用户已批准计划，已退出计划模式。请先用 todo 工具把已批准的计划拆分为任务清单，再按计划执行并更新任务进度。";
            if (!stillPlanMode)
                return "计划模式已退出，计划未获批准，无需继续等待或提交计划；请等待用户的新指示。";
            if (rejected)
            {
                return feedback.Length > 0
                    ? $"用户要求修改计划：{feedback}"
                    : "用户拒绝了这个计划，但没有填写修改意见。请调整计划或先询问用户意见后重新提交。";
            }

            return "计划未获批准（用户关闭了确认框或等待已取消），仍处于计划模式。请等待用户指示，或修改后重新提交计划。";
        }
        finally
        {
            lock (_gate)
            {
                if (_pendingApprovals.TryGetValue(sessionId, out var current)
                    && ReferenceEquals(current, approvalCts))
                {
                    _pendingApprovals.Remove(sessionId);
                }
            }

            approvalCts.Dispose();
        }
    }

    private SessionState GetOrCreateStateLocked(string sessionId)
    {
        if (!_states.TryGetValue(sessionId, out var state))
        {
            state = new SessionState();
            _states[sessionId] = state;
        }

        return state;
    }
}
