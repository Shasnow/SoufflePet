// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Plugins.PlanTodo;

/// <summary>
/// 计划与任务插件：提供 /plan 命令切换计划模式、todo 工具维护任务清单、
/// submit_plan 工具提交执行计划并等待用户批准；计划模式下通过工具拦截器只放行只读工具。
/// </summary>
public sealed partial class PlanTodoPlugin : PluginBase, IToolInterceptor, IPromptContextContributor, ISessionLifecycle
{
    private const string PlanCommandName = "plan";
    private const string TodoToolName = "todo";
    private const string SubmitPlanToolName = "submit_plan";
    private const string SlotId = "status";
    private const string ExitPlanAction = "exit-plan";
    private const string ApproveAction = "approve";
    private const string RejectAction = "reject";
    private const string FeedbackField = "feedback";
    private const int MaxTodos = 20;
    private const int MaxTodoLength = 300;
    private const int MaxPlanLength = 6000;

    internal const string StatusPending = "pending";
    internal const string StatusInProgress = "in_progress";
    internal const string StatusCompleted = "completed";

    private const string ActiveReminder = "【计划模式】当前会话处于计划模式：你只能进行只读调研（使用只读文件/检索类工具），"
        + "写文件、执行命令、浏览器或电脑操作、子代理等有副作用的工具都会被宿主拦截。"
        + "请先用 todo 工具列出计划步骤，再用 submit_plan 工具提交完整执行计划并等待用户批准；"
        + "只有 submit_plan 返回用户已批准后才可以开始执行。用户要求修改时，按意见调整计划后重新提交。"
        + "此说明只对当前这一轮用户消息有效，后续轮次以每轮实际附带的说明为准。";

    /// <summary>计划模式允许调用的只读内置工具（精确匹配；未知工具默认拦截）。</summary>
    private static readonly HashSet<string> ReadOnlyTools = new(StringComparer.Ordinal)
    {
        "read_file",
        "grep",
        "glob",
        "show_file",
        "read_skill",
        "get_expressions",
        "list_plugins",
        "list_sessions",
        "get_session_history",
        "list_platform_conversations",
        "get_platform_messages",
        "list_scheduled_tasks",
        "get_statistics",
        "web_search",
    };

    /// <summary>计划模式下额外放行的交互/规划工具（精确匹配）。</summary>
    private static readonly HashSet<string> PlanTools = new(StringComparer.Ordinal)
    {
        TodoToolName,
        SubmitPlanToolName,
        "ask_user",
    };

    /// <summary>宿主重名时会按确定的「插件id__工具名」改写，这里只认这几个已知归属的前缀名。</summary>
    private static readonly HashSet<string> PrefixedPlanTools = new(StringComparer.Ordinal)
    {
        "plan-todo__todo",
        "plan-todo__submit_plan",
        "ask-user__ask_user",
        "web-search__web_search",
    };

    private readonly Lock _gate = new();
    private readonly Dictionary<string, SessionState> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _pendingApprovals = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _persistGate = new(1, 1);
    private volatile bool _disposed;

    /// <summary>插件被停用/卸载时立即取消所有等待中的计划审批，并阻止后续回调再写 UI 或状态文件。</summary>
    public override Task ShutdownAsync(CancellationToken cancellationToken)
    {
        _disposed = true;

        List<CancellationTokenSource> pending;
        lock (_gate)
        {
            pending = [.. _pendingApprovals.Values];
            _pendingApprovals.Clear();
        }

        foreach (var cts in pending) CancelSafely(cts);
        return Task.CompletedTask;
    }

    internal sealed class SessionState
    {
        public bool PlanMode { get; set; }

        public bool AwaitingApproval { get; set; }

        public List<TodoEntry> Todos { get; set; } = [];
    }

    internal sealed class TodoEntry
    {
        public string Content { get; set; } = string.Empty;

        public string Status { get; set; } = StatusPending;
    }

    private sealed class PersistedState
    {
        public string SessionId { get; set; } = string.Empty;

        public bool PlanMode { get; set; }

        public List<TodoEntry> Todos { get; set; } = [];
    }

    protected override Task OnInitializedAsync(CancellationToken cancellationToken) =>
        RestoreStatesAsync(cancellationToken);

    protected override void OnToolsBuilding(ICollection<AIFunction> tools)
    {
        tools.Add(AIFunctionFactory.Create(
            TodoAsync,
            new AIFunctionFactoryOptions
            {
                Name = TodoToolName,
                Description = "Create or update the task checklist for the current work. Always pass the complete list of tasks "
                    + "with their current status (pending, in_progress, completed); pass an empty list to clear. "
                    + "The list is shown to the user as a progress panel above the message input.",
            }));
        tools.Add(AIFunctionFactory.Create(
            SubmitPlanAsync,
            new AIFunctionFactoryOptions
            {
                Name = SubmitPlanToolName,
                Description = "Submit the implementation plan for user approval. Only available in plan mode. "
                    + "Shows the plan in the UI and blocks until the user approves or asks for changes; "
                    + "after approval plan mode ends and you may start executing the plan.",
            }));
    }

    protected override void OnCommandsBuilding(ICollection<PluginSlashCommand> commands)
    {
        commands.Add(new PluginSlashCommand(
            PlanCommandName,
            "进入或退出计划模式",
            "切换当前会话的计划模式：开启后模型只能使用只读工具调研，先制定计划并提交给你批准，批准前不会修改文件或执行有副作用的工具；" +
            "再次输入 /plan 退出计划模式。",
            ExecutePlanCommandAsync,
            AllowFromPlatform: false));
    }

    public string? BuildUserMessageReminder(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;

        lock (_gate)
        {
            return _states.TryGetValue(sessionId, out var state) && state.PlanMode ? ActiveReminder : null;
        }
    }

    /// <summary>计划模式的只读拦截先于审批确认等其它拦截器执行，避免计划模式下先弹出确认框再被拦截。</summary>
    public int Order => -100;

    public async Task<object?> InvokeAsync(
        ToolCallInfo call,
        Func<CancellationToken, Task<object?>> next,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(call.SessionId) || !IsPlanMode(call.SessionId))
            return await next(cancellationToken).ConfigureAwait(false);

        if (IsAllowedInPlanMode(call.ToolName))
            return await next(cancellationToken).ConfigureAwait(false);

        return $"计划模式中已拦截工具「{call.ToolName}」：当前只能使用只读工具、todo、submit_plan 与 ask_user。"
            + "请先完成只读调研，用 todo 规划步骤，并调用 submit_plan 提交计划等待用户批准后再执行。";
    }

    private bool IsPlanMode(string sessionId)
    {
        lock (_gate) return _states.TryGetValue(sessionId, out var state) && state.PlanMode;
    }

    private static bool IsAllowedInPlanMode(string toolName) =>
        ReadOnlyTools.Contains(toolName) || PlanTools.Contains(toolName) || PrefixedPlanTools.Contains(toolName);

    private static string? NormalizeStatus(string? status)
    {
        var value = (status ?? string.Empty).Trim().ToLowerInvariant();
        return value is StatusPending or StatusInProgress or StatusCompleted ? value : null;
    }
}
