// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.PlanTodo;

namespace SoufflePet.Plugins.Tests;

public sealed class PlanTodoPluginTests
{
    private sealed class FakeUi(
        Func<PluginUiView, PluginUiResult?>? showHandler = null,
        Func<PluginUiView, CancellationToken, Task<PluginUiResult?>>? asyncShowHandler = null) : IPluginUi
    {
        private readonly Func<PluginUiView, PluginUiResult?> _showHandler = showHandler ?? (_ => null);

        public List<PluginUiView> Views { get; } = [];

        public Dictionary<string, SessionSlot> SessionSlots { get; } = [];

        public int SessionSlotRegistrations { get; private set; }

        public Task<PluginUiResult?> ShowAsync(PluginUiView view, CancellationToken cancellationToken = default)
        {
            Views.Add(view);
            return asyncShowHandler is not null
                ? asyncShowHandler(view, cancellationToken)
                : Task.FromResult(_showHandler(view));
        }

        public Task RegisterSlotAsync(
            string slot,
            string id,
            PluginUiView view,
            Func<PluginUiResult, Task> onAction,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpdateSlotAsync(
            string slot,
            string id,
            PluginUiView view,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UnregisterSlotAsync(string slot, string id, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task RegisterSessionSlotAsync(
            string sessionId,
            string slot,
            string id,
            PluginUiView view,
            Func<PluginUiResult, Task> onAction,
            CancellationToken cancellationToken = default)
        {
            SessionSlotRegistrations++;
            SessionSlots[$"{sessionId}:{slot}:{id}"] = new SessionSlot(sessionId, slot, id, view, onAction);
            return Task.CompletedTask;
        }

        public Task UpdateSessionSlotAsync(
            string sessionId,
            string slot,
            string id,
            PluginUiView view,
            CancellationToken cancellationToken = default)
        {
            var key = $"{sessionId}:{slot}:{id}";
            if (SessionSlots.TryGetValue(key, out var old))
                SessionSlots[key] = old with { View = view };
            return Task.CompletedTask;
        }

        public Task UnregisterSessionSlotAsync(
            string sessionId,
            string slot,
            string id,
            CancellationToken cancellationToken = default)
        {
            SessionSlots.Remove($"{sessionId}:{slot}:{id}");
            return Task.CompletedTask;
        }
    }

    public sealed record SessionSlot(
        string SessionId,
        string Slot,
        string Id,
        PluginUiView View,
        Func<PluginUiResult, Task> OnAction);

    private sealed class Harness
    {
        public required PlanTodoPlugin Plugin { get; init; }
        public required FakeUi Ui { get; init; }
        public required string DataDirectory { get; init; }
        public string? SessionId { get; set; }
        public AIFunction Todo { get; set; } = null!;
        public AIFunction SubmitPlan { get; set; } = null!;
        public PluginSlashCommand PlanCommand { get; set; } = null!;

        public SessionSlot? Slot(string sessionId = "s1") =>
            Ui.SessionSlots.Values.FirstOrDefault(slot => slot.SessionId == sessionId);
    }

    private static async Task<Harness> CreateAsync(
        Func<PluginUiView, PluginUiResult?>? showHandler = null,
        string? dataDirectory = null,
        Func<PluginUiView, CancellationToken, Task<PluginUiResult?>>? asyncShowHandler = null)
    {
        dataDirectory ??= Path.Combine(Path.GetTempPath(), "souffle-plan-todo-" + Guid.NewGuid().ToString("N"));
        var ui = new FakeUi(showHandler, asyncShowHandler);
        var plugin = new PlanTodoPlugin();
        var harness = new Harness
        {
            Plugin = plugin,
            Ui = ui,
            DataDirectory = dataDirectory,
        };

        var context = new PluginContext(
            "plan-todo",
            "unused",
            dataDirectory,
            null,
            NullLogger.Instance,
            ui,
            (_, _) => Task.CompletedTask,
            () => harness.SessionId);
        await plugin.InitializeAsync(context, CancellationToken.None);

        var tools = new List<AIFunction>();
        plugin.BuildTools(tools);
        var commands = new List<PluginSlashCommand>();
        plugin.BuildCommands(commands);

        harness.Todo = Assert.Single(tools, tool => tool.Name == "todo");
        harness.SubmitPlan = Assert.Single(tools, tool => tool.Name == "submit_plan");
        harness.PlanCommand = Assert.Single(commands);
        return harness;
    }

    private static async Task<PluginCommandResult> RunPlanAsync(Harness harness, string argument = "", string sessionId = "s1") =>
        await harness.PlanCommand.Handler(new PluginCommandContext(sessionId, argument, false), CancellationToken.None);

    private static ValueTask<object?> InvokeTodoAsync(Harness harness, params PlanTodoItemInput[] items) =>
        harness.Todo.InvokeAsync(new AIFunctionArguments { ["items"] = items });

    private static ValueTask<object?> InvokeSubmitPlanAsync(Harness harness, string plan) =>
        harness.SubmitPlan.InvokeAsync(new AIFunctionArguments { ["plan"] = plan });

    private static string Text(object? result) => result?.ToString() ?? string.Empty;

    private static IEnumerable<PluginUiNode> Flatten(PluginUiNode node) =>
        node.Children is null ? [node] : [node, .. node.Children.SelectMany(Flatten)];

    private static string SlotText(Harness harness, string sessionId = "s1")
    {
        var slot = harness.Slot(sessionId);
        Assert.NotNull(slot);
        Assert.Equal(PluginUiSlots.ComposerPanel, slot!.Slot);
        return string.Join("\n", Flatten(slot.View.Content).Where(node => node.Type == "text").Select(node => node.Text));
    }

    [Fact]
    public async Task PlanCommandTogglesPlanModeAndUpdatesSlot()
    {
        var harness = await CreateAsync();
        harness.SessionId = "s1";

        Assert.Equal("plan", harness.PlanCommand.Name);
        Assert.False(harness.PlanCommand.AllowFromPlatform);
        Assert.True(harness.Plugin.Order < 0);
        Assert.Null(harness.Plugin.BuildUserMessageReminder("s1"));

        var entered = await RunPlanAsync(harness);
        Assert.True(entered.Success);
        Assert.Contains("已进入计划模式", entered.Message);
        Assert.Contains("计划模式", SlotText(harness));
        Assert.Contains("计划模式", harness.Plugin.BuildUserMessageReminder("s1"));
        Assert.Null(harness.Slot("s2"));

        var exited = await RunPlanAsync(harness);
        Assert.True(exited.Success);
        Assert.Contains("已退出计划模式", exited.Message);
        Assert.Null(harness.Slot());
        Assert.Null(harness.Plugin.BuildUserMessageReminder("s1"));
    }

    [Fact]
    public async Task PlanCommandRejectsArguments()
    {
        var harness = await CreateAsync();
        var result = await RunPlanAsync(harness, "off");
        Assert.False(result.Success);
        Assert.Contains("用法", result.Message);
        Assert.Null(harness.Slot());
    }

    [Fact]
    public async Task TodoUpdatesSlotAndPersistsPerSession()
    {
        var harness = await CreateAsync();
        harness.SessionId = "s1";

        var result = Text(await InvokeTodoAsync(
            harness,
            new PlanTodoItemInput { Content = "调研", Status = "completed" },
            new PlanTodoItemInput { Content = "实现", Status = "in_progress" },
            new PlanTodoItemInput { Content = "验证", Status = "pending" }));

        Assert.Contains("1/3 完成", result);
        Assert.Contains("✓ 调研", result);
        Assert.Contains("▸ 实现", result);
        Assert.Contains("○ 验证", result);
        Assert.Contains("任务进度 1/3", SlotText(harness));

        harness.SessionId = "s2";
        Assert.Null(harness.Slot("s2"));
        await InvokeTodoAsync(harness, new PlanTodoItemInput { Content = "另一个会话", Status = "pending" });
        Assert.Contains("任务进度 1/3", SlotText(harness, "s1"));
        Assert.Contains("另一个会话", SlotText(harness, "s2"));

        harness.SessionId = "s1";
        var cleared = Text(await InvokeTodoAsync(harness));
        Assert.Contains("已清空", cleared);
        Assert.Null(harness.Slot("s1"));
        Assert.NotNull(harness.Slot("s2"));
    }

    [Fact]
    public async Task CompletingAllTasksHidesTodoPanel()
    {
        var harness = await CreateAsync();
        harness.SessionId = "s1";
        await InvokeTodoAsync(harness,
            new PlanTodoItemInput { Content = "第一步", Status = "in_progress" },
            new PlanTodoItemInput { Content = "第二步", Status = "pending" });
        Assert.NotNull(harness.Slot());

        var result = Text(await InvokeTodoAsync(harness,
            new PlanTodoItemInput { Content = "第一步", Status = "completed" },
            new PlanTodoItemInput { Content = "第二步", Status = "completed" }));

        Assert.Contains("全部任务已完成", result);
        Assert.Null(harness.Slot());
    }

    [Fact]
    public async Task SlotCloseButtonHidesTodoPanelUntilNextUpdate()
    {
        var directory = Path.Combine(Path.GetTempPath(), "souffle-plan-todo-" + Guid.NewGuid().ToString("N"));
        var harness = await CreateAsync(dataDirectory: directory);
        harness.SessionId = "s1";
        await InvokeTodoAsync(harness, new PlanTodoItemInput { Content = "待办任务", Status = "pending" });
        var slot = harness.Slot();
        Assert.NotNull(slot);
        var close = Assert.Single(Flatten(slot!.View.Content), node => node.ActionId == "close-todos");
        Assert.Equal("关闭", close.Text);

        await slot.OnAction(new PluginUiResult("close-todos", new Dictionary<string, string>()));

        Assert.Null(harness.Slot());
        var restored = await CreateAsync(dataDirectory: directory);
        Assert.Null(restored.Slot());

        harness.SessionId = "s1";
        await InvokeTodoAsync(harness, new PlanTodoItemInput { Content = "新任务", Status = "pending" });
        Assert.Contains("新任务", SlotText(harness));
    }

    [Fact]
    public async Task SlotCloseButtonInPlanModeKeepsPlanPanelWithoutTodos()
    {
        var harness = await CreateAsync();
        harness.SessionId = "s1";
        await RunPlanAsync(harness);
        await InvokeTodoAsync(harness, new PlanTodoItemInput { Content = "待办任务", Status = "pending" });
        var slot = harness.Slot();
        Assert.NotNull(slot);

        await slot!.OnAction(new PluginUiResult("close-todos", new Dictionary<string, string>()));

        var text = SlotText(harness);
        Assert.Contains("计划模式", text);
        Assert.DoesNotContain("待办任务", text);
        Assert.DoesNotContain("任务进度", text);
    }

    [Fact]
    public async Task TodoRejectsInvalidListsWithoutReplacingExistingTasks()
    {
        var harness = await CreateAsync();
        harness.SessionId = "s1";
        await InvokeTodoAsync(harness, new PlanTodoItemInput { Content = "原任务", Status = "pending" });

        var invalidStatus = Text(await InvokeTodoAsync(harness,
            new PlanTodoItemInput { Content = "新任务", Status = "done" }));
        Assert.Contains("只能是", invalidStatus);
        Assert.Contains("原任务", SlotText(harness));

        var duplicateActive = Text(await InvokeTodoAsync(harness,
            new PlanTodoItemInput { Content = "A", Status = "in_progress" },
            new PlanTodoItemInput { Content = "B", Status = "in_progress" }));
        Assert.Contains("最多只能有一个", duplicateActive);
        Assert.Contains("原任务", SlotText(harness));

        var blank = Text(await InvokeTodoAsync(harness,
            new PlanTodoItemInput { Content = "  ", Status = "pending" }));
        Assert.Contains("缺少 content", blank);
    }

    [Fact]
    public async Task SubmitPlanApprovedExitsPlanMode()
    {
        var harness = await CreateAsync(_ => new PluginUiResult("approve", new Dictionary<string, string>()));
        harness.SessionId = "s1";
        await RunPlanAsync(harness);

        var result = Text(await InvokeSubmitPlanAsync(harness, "# 计划\n1. 修改文件"));

        Assert.Contains("已批准", result);
        Assert.Null(harness.Plugin.BuildUserMessageReminder("s1"));
        var view = Assert.Single(harness.Ui.Views);
        Assert.Equal(PluginUiSlots.ComposerPanel, view.Slot);
        Assert.Equal("计划待批准", view.Title);
        var nodes = Flatten(view.Content).ToList();
        Assert.Contains(nodes, node => node.Type == "code" && node.Text == "# 计划\n1. 修改文件");
        Assert.Contains(nodes, node => node.ActionId == "approve");
        Assert.Contains(nodes, node => node.ActionId == "reject");
        Assert.Contains(nodes, node => node.Type == "textarea" && node.Field == "feedback");
    }

    [Fact]
    public async Task SubmitPlanRejectedStaysInPlanModeAndReturnsFeedback()
    {
        var harness = await CreateAsync(_ => new PluginUiResult("reject",
            new Dictionary<string, string> { ["feedback"] = "先补测试" }));
        harness.SessionId = "s1";
        await RunPlanAsync(harness);

        var result = Text(await InvokeSubmitPlanAsync(harness, "计划"));

        Assert.Contains("先补测试", result);
        Assert.NotNull(harness.Plugin.BuildUserMessageReminder("s1"));
    }

    [Fact]
    public async Task SubmitPlanDismissedStaysInPlanMode()
    {
        var harness = await CreateAsync(_ => null);
        harness.SessionId = "s1";
        await RunPlanAsync(harness);

        var result = Text(await InvokeSubmitPlanAsync(harness, "计划"));

        Assert.Contains("未获批准", result);
        Assert.NotNull(harness.Plugin.BuildUserMessageReminder("s1"));
        Assert.Contains("计划模式", SlotText(harness));
    }

    [Fact]
    public async Task SubmitPlanOutsidePlanModeDoesNotShowUi()
    {
        var harness = await CreateAsync();
        harness.SessionId = "s1";

        var result = Text(await InvokeSubmitPlanAsync(harness, "计划"));

        Assert.Contains("当前不在计划模式", result);
        Assert.Empty(harness.Ui.Views);
    }

    [Fact]
    public async Task InterceptorBlocksMutatingToolsInPlanModeOnly()
    {
        var harness = await CreateAsync();
        harness.SessionId = "s1";
        await RunPlanAsync(harness);

        var called = false;
        Task<object?> Next(CancellationToken _)
        {
            called = true;
            return Task.FromResult<object?>("ok");
        }

        var blocked = await harness.Plugin.InvokeAsync(
            new ToolCallInfo("write_file", new AIFunctionArguments(), "s1", "call-1"), Next, CancellationToken.None);
        Assert.False(called);
        Assert.Contains("已拦截工具「write_file」", Text(blocked));

        var allowed = await harness.Plugin.InvokeAsync(
            new ToolCallInfo("read_file", new AIFunctionArguments(), "s1", "call-2"), Next, CancellationToken.None);
        Assert.True(called);
        Assert.Equal("ok", Text(allowed));

        called = false;
        await harness.Plugin.InvokeAsync(
            new ToolCallInfo("plan-todo__todo", new AIFunctionArguments(), "s1", "call-3"), Next, CancellationToken.None);
        Assert.True(called);

        called = false;
        await harness.Plugin.InvokeAsync(
            new ToolCallInfo("ask-user__ask_user", new AIFunctionArguments(), "s1", "call-4"), Next, CancellationToken.None);
        Assert.True(called);

        called = false;
        await harness.Plugin.InvokeAsync(
            new ToolCallInfo("pwsh", new AIFunctionArguments(), "s2", "call-5"), Next, CancellationToken.None);
        Assert.True(called);

        foreach (var spoofed in new[] { "other__todo", "evil__read_file", "x__web_search", "mcp_some_tool" })
        {
            called = false;
            var blockedAgain = await harness.Plugin.InvokeAsync(
                new ToolCallInfo(spoofed, new AIFunctionArguments(), "s1", "call-" + spoofed), Next, CancellationToken.None);
            Assert.False(called);
            Assert.Contains("已拦截", Text(blockedAgain));
        }
    }

    [Fact]
    public async Task RestoresPersistedStateAndSlotOnReload()
    {
        var directory = Path.Combine(Path.GetTempPath(), "souffle-plan-todo-" + Guid.NewGuid().ToString("N"));
        var first = await CreateAsync(dataDirectory: directory);
        first.SessionId = "s1";
        await RunPlanAsync(first);
        await InvokeTodoAsync(first, new PlanTodoItemInput { Content = "保留任务", Status = "pending" });

        var restored = await CreateAsync(dataDirectory: directory);

        Assert.Contains("计划模式", restored.Plugin.BuildUserMessageReminder("s1"));
        Assert.Contains("保留任务", SlotText(restored));
        Assert.Null(restored.Plugin.BuildUserMessageReminder("s2"));
    }

    [Fact]
    public async Task ExitingPlanModeCancelsPendingApproval()
    {
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = await CreateAsync(asyncShowHandler: async (_, cancellationToken) =>
        {
            shown.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return null;
        });
        harness.SessionId = "s1";
        await RunPlanAsync(harness);
        Assert.NotNull(harness.Plugin.BuildUserMessageReminder("s1"));

        var submit = InvokeSubmitPlanAsync(harness, "计划").AsTask();
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("等待批准", SlotText(harness));

        await RunPlanAsync(harness);

        var result = Text(await submit.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("计划模式已退出", result);
        Assert.DoesNotContain("仍处于计划模式", result);
        Assert.Null(harness.Slot());
        Assert.Null(harness.Plugin.BuildUserMessageReminder("s1"));
    }

    [Fact]
    public async Task ShutdownCancelsPendingApprovalAndStopsSlotOrFileWrites()
    {
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = await CreateAsync(asyncShowHandler: async (_, cancellationToken) =>
        {
            shown.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return null;
        });
        harness.SessionId = "s1";
        await RunPlanAsync(harness);
        var submit = InvokeSubmitPlanAsync(harness, "计划").AsTask();
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var registrations = harness.Ui.SessionSlotRegistrations;

        await harness.Plugin.ShutdownAsync(CancellationToken.None);

        var result = Text(await submit.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("插件已停用", result);
        Assert.Equal(registrations, harness.Ui.SessionSlotRegistrations);
    }

    [Fact]
    public async Task SessionDeletionClearsStateSlotAndFile()
    {
        var harness = await CreateAsync();
        harness.SessionId = "s1";
        await RunPlanAsync(harness);
        await InvokeTodoAsync(harness, new PlanTodoItemInput { Content = "任务", Status = "pending" });
        Assert.NotNull(harness.Slot());

        await harness.Plugin.OnSessionDeletedAsync("s1");

        Assert.Null(harness.Slot());
        Assert.Null(harness.Plugin.BuildUserMessageReminder("s1"));
        var sessionsDir = Path.Combine(harness.DataDirectory, "sessions");
        Assert.True(!Directory.Exists(sessionsDir) || Directory.GetFiles(sessionsDir).Length == 0);
    }

    [Fact]
    public async Task SlotExitButtonLeavesPlanMode()
    {
        var harness = await CreateAsync();
        harness.SessionId = "s1";
        await RunPlanAsync(harness);
        var slot = harness.Slot();
        Assert.NotNull(slot);

        await slot!.OnAction(new PluginUiResult("exit-plan", new Dictionary<string, string>()));

        Assert.Null(harness.Plugin.BuildUserMessageReminder("s1"));
        Assert.Null(harness.Slot());
    }
}
