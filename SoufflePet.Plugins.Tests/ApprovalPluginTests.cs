// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.Approval;

namespace SoufflePet.Plugins.Tests;

public sealed class ApprovalPluginTests
{
    private sealed class FakeUi : IPluginUi
    {
        private readonly Func<PluginUiView, PluginUiResult?> _handler;

        public FakeUi(Func<PluginUiView, PluginUiResult?> handler) => _handler = handler;

        public int Calls { get; private set; }

        public PluginUiView? LastView { get; private set; }

        public string? Slot { get; private set; }

        public string? SlotId { get; private set; }

        public PluginUiView? SlotView { get; private set; }

        public Func<PluginUiResult, Task>? SlotHandler { get; private set; }

        public Task<PluginUiResult?> ShowAsync(PluginUiView view, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastView = view;
            return Task.FromResult(_handler(view));
        }

        public Task RegisterSlotAsync(
            string slot,
            string id,
            PluginUiView view,
            Func<PluginUiResult, Task> onAction,
            CancellationToken cancellationToken = default)
        {
            Slot = slot;
            SlotId = id;
            SlotView = view;
            SlotHandler = onAction;
            return Task.CompletedTask;
        }

        public Task UpdateSlotAsync(
            string slot,
            string id,
            PluginUiView view,
            CancellationToken cancellationToken = default)
        {
            SlotView = view;
            return Task.CompletedTask;
        }

        public Task UnregisterSlotAsync(string slot, string id, CancellationToken cancellationToken = default)
        {
            Slot = null;
            SlotId = null;
            SlotView = null;
            SlotHandler = null;
            return Task.CompletedTask;
        }

        public Task RegisterSessionSlotAsync(
            string sessionId,
            string slot,
            string id,
            PluginUiView view,
            Func<PluginUiResult, Task> onAction,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpdateSessionSlotAsync(
            string sessionId,
            string slot,
            string id,
            PluginUiView view,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UnregisterSessionSlotAsync(
            string sessionId,
            string slot,
            string id,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static async Task<ApprovalPlugin> CreatePluginAsync(
        JsonElement? config,
        IPluginUi ui,
        Action<JsonElement>? onSaveConfiguration = null)
    {
        var plugin = new ApprovalPlugin();
        var context = new PluginContext(
            "approval",
            "unused",
            "unused",
            config,
            NullLogger.Instance,
            ui,
            (saved, _) =>
            {
                onSaveConfiguration?.Invoke(saved);
                return Task.CompletedTask;
            });
        await plugin.InitializeAsync(context, CancellationToken.None);
        return plugin;
    }

    private static JsonElement Config(string mode, params string[] tools) =>
        JsonSerializer.SerializeToElement(new { mode, tools });

    private static ToolCallInfo Call(string name, params (string Key, object? Value)[] args)
    {
        var arguments = new AIFunctionArguments();
        foreach (var (key, value) in args) arguments[key] = value;
        return new ToolCallInfo(name, arguments, "s1", "c1");
    }

    [Fact]
    public async Task ManualModeShowsUiAndRunsToolWhenAllowed()
    {
        var ui = new FakeUi(_ => new PluginUiResult("allow", new Dictionary<string, string>()));
        var plugin = await CreatePluginAsync(Config("manual", "pwsh"), ui);
        var ran = false;

        var result = await plugin.InvokeAsync(
            Call("pwsh", ("command", "echo hi")),
            _ =>
            {
                ran = true;
                return Task.FromResult<object?>("ok");
            },
            CancellationToken.None);

        Assert.Equal("ok", result);
        Assert.True(ran);
        Assert.Equal(1, ui.Calls);
        Assert.Equal("需要你的确认", ui.LastView!.Title);
        var buttons = ui.LastView.Content.Children!.SelectMany(node => node.Children ?? [])
            .Where(node => node.Type == "button")
            .Select(node => node.ActionId)
            .ToArray();
        Assert.Contains("allow", buttons);
        Assert.Contains("deny", buttons);
    }

    [Theory]
    [InlineData("deny")]
    [InlineData("__dismissed__")]
    public async Task ManualModeDoesNotRunToolWhenDeniedOrDismissed(string action)
    {
        var ui = new FakeUi(_ => action == "deny" ? new PluginUiResult(action, new Dictionary<string, string>()) : null);
        var plugin = await CreatePluginAsync(Config("manual", "pwsh"), ui);
        var ran = false;

        var result = await plugin.InvokeAsync(
            Call("pwsh", ("command", "echo hi")),
            _ =>
            {
                ran = true;
                return Task.FromResult<object?>("ok");
            },
            CancellationToken.None);

        Assert.False(ran);
        Assert.Contains("用户未允许调用 pwsh", result?.ToString());
    }

    [Fact]
    public async Task FullModeSkipsUi()
    {
        var ui = new FakeUi(_ => new PluginUiResult("deny", new Dictionary<string, string>()));
        var plugin = await CreatePluginAsync(Config("full", "pwsh"), ui);

        var result = await plugin.InvokeAsync(
            Call("pwsh", ("command", "echo hi")),
            _ => Task.FromResult<object?>("ok"),
            CancellationToken.None);

        Assert.Equal("ok", result);
        Assert.Equal(0, ui.Calls);
    }

    [Fact]
    public async Task ToolsOutsideListAndScheduledTaskGetAreNotPrompted()
    {
        var ui = new FakeUi(_ => new PluginUiResult("deny", new Dictionary<string, string>()));
        var plugin = await CreatePluginAsync(Config("manual", "pwsh", "scheduled_*"), ui);

        Assert.Equal("ok", await plugin.InvokeAsync(Call("read_file"), _ => Task.FromResult<object?>("ok"), CancellationToken.None));
        Assert.Equal("ok", await plugin.InvokeAsync(Call("scheduled_task", ("action", "get")), _ => Task.FromResult<object?>("ok"), CancellationToken.None));
        Assert.Equal(0, ui.Calls);

        var denied = await plugin.InvokeAsync(
            Call("scheduled_task", ("action", "delete")),
            _ => Task.FromResult<object?>("ok"),
            CancellationToken.None);
        Assert.Contains("用户未允许", denied?.ToString());
        Assert.Equal(1, ui.Calls);
    }

    [Fact]
    public async Task RegistersComposerSlotAndActionSwitchesModeAndPersists()
    {
        JsonElement? saved = null;
        var ui = new FakeUi(_ => null);
        var plugin = await CreatePluginAsync(Config("manual", "pwsh"), ui, config => saved = config);

        Assert.Equal(PluginUiSlots.ComposerLeading, ui.Slot);
        Assert.Equal("popover", ui.SlotView!.Content.Type);
        Assert.Equal("手动审批", ui.SlotView.Content.Text);
        Assert.NotNull(ui.SlotHandler);

        await ui.SlotHandler!(new PluginUiResult("full", new Dictionary<string, string>()));

        Assert.Equal("完全权限", ui.SlotView!.Content.Text);
        Assert.NotNull(saved);
        Assert.Equal("full", saved!.Value.GetProperty("mode").GetString());

        var ran = false;
        var result = await plugin.InvokeAsync(
            Call("pwsh", ("command", "echo hi")),
            _ =>
            {
                ran = true;
                return Task.FromResult<object?>("ok");
            },
            CancellationToken.None);

        Assert.Equal("ok", result);
        Assert.True(ran);
        Assert.Equal(0, ui.Calls);
    }

    [Fact]
    public async Task PrefixedPluginToolStillMatchesPolicy()
    {
        var ui = new FakeUi(_ => new PluginUiResult("deny", new Dictionary<string, string>()));
        var plugin = await CreatePluginAsync(Config("manual", "pwsh", "scheduled_task"), ui);

        var denied = await plugin.InvokeAsync(
            Call("foo__pwsh", ("command", "echo hi")),
            _ => Task.FromResult<object?>("ok"),
            CancellationToken.None);
        Assert.Contains("用户未允许", denied?.ToString());
        Assert.Equal(1, ui.Calls);

        var allowed = await plugin.InvokeAsync(
            Call("foo__scheduled_task", ("action", "get")),
            _ => Task.FromResult<object?>("ok"),
            CancellationToken.None);
        Assert.Equal("ok", allowed);
        Assert.Equal(1, ui.Calls);
    }

    [Fact]
    public async Task DefaultToolsCoverPreviouslyControlledTools()
    {
        var ui = new FakeUi(_ => new PluginUiResult("allow", new Dictionary<string, string>()));
        var plugin = await CreatePluginAsync(null, ui);
        string[] tools =
        [
            "pwsh",
            "send_platform_attachment",
            "scheduled_task",
            "mouse_click",
            "mouse_drag",
            "keyboard_press",
            "keyboard_hotkey",
            "keyboard_type",
            "browser_click",
            "browser_type",
            "browser_press_key",
        ];

        foreach (var tool in tools)
        {
            var call = tool == "scheduled_task"
                ? Call(tool, ("action", "create"), ("content", "x"), ("time", "09:00"))
                : Call(tool);
            Assert.Equal("ok", await plugin.InvokeAsync(
                call,
                _ => Task.FromResult<object?>("ok"),
                CancellationToken.None));
        }

        Assert.Equal(tools.Length, ui.Calls);
    }

    [Fact]
    public async Task ToolListSplitsFullWidthSeparatorsInArrayAndString()
    {
        var arrayUi = new FakeUi(_ => null);
        var arrayPlugin = await CreatePluginAsync(Config("manual", "pwsh，scheduled_task"), arrayUi);
        Assert.Contains("用户未允许", (await arrayPlugin.InvokeAsync(
            Call("scheduled_task", ("action", "delete"), ("id", "t")),
            _ => Task.FromResult<object?>("ok"),
            CancellationToken.None))?.ToString());
        Assert.Equal(1, arrayUi.Calls);

        var stringUi = new FakeUi(_ => null);
        var stringConfig = JsonSerializer.SerializeToElement(new { mode = "manual", tools = "pwsh；scheduled_task" });
        var stringPlugin = await CreatePluginAsync(stringConfig, stringUi);
        Assert.Contains("用户未允许", (await stringPlugin.InvokeAsync(
            Call("pwsh", ("command", "echo hi")),
            _ => Task.FromResult<object?>("ok"),
            CancellationToken.None))?.ToString());
        Assert.Equal(1, stringUi.Calls);
    }

    [Fact]
    public async Task InvalidModeFallsBackToManual()
    {
        var ui = new FakeUi(_ => null);
        var plugin = await CreatePluginAsync(Config("unknown", "pwsh"), ui);

        var result = await plugin.InvokeAsync(
            Call("pwsh", ("command", "echo hi")),
            _ => Task.FromResult<object?>("ok"),
            CancellationToken.None);

        Assert.Equal(1, ui.Calls);
        Assert.Contains("用户未允许", result?.ToString());
    }
}
