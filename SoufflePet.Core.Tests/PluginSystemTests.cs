// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SoufflePet.Core.Services.Plugins;
using SoufflePet.Core.Services.Tools;
using SoufflePet.Plugin.Sdk;
using Xunit;

namespace SoufflePet.Core.Tests;

public sealed class ToolInterceptorPipelineTests
{
    private sealed class RecordingInterceptor(
        string name,
        List<string> log,
        Func<ToolCallInfo, Func<CancellationToken, Task<object?>>, CancellationToken, Task<object?>>? handler = null)
        : IToolInterceptor
    {
        public Task<object?> InvokeAsync(
            ToolCallInfo call,
            Func<CancellationToken, Task<object?>> next,
            CancellationToken cancellationToken)
        {
            log.Add(name);
            return handler is null ? next(cancellationToken) : handler(call, next, cancellationToken);
        }
    }

    private static string? Text(object? result) => result switch
    {
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        _ => result?.ToString(),
    };

    private static AIFunction CreateTool(Action onRun)
    {
        return AIFunctionFactory.Create(
            (string text) =>
            {
                onRun();
                return $"echo:{text}";
            },
            new AIFunctionFactoryOptions { Name = "echo", Description = "Echo tool" });
    }

    [Fact]
    public void WrapReturnsOriginalToolsWhenNoInterceptors()
    {
        var tools = new AITool[] { CreateTool(() => { }) };
        Assert.Same(tools, ToolInterceptorPipeline.Wrap(tools, []));
    }

    [Fact]
    public async Task WrappedFunctionPreservesMetadataAndRunsInterceptorsInOrder()
    {
        var log = new List<string>();
        var tool = CreateTool(() => log.Add("tool"));
        var wrapped = ToolInterceptorPipeline.Wrap(
            [tool],
            [new RecordingInterceptor("first", log), new RecordingInterceptor("second", log)]);

        var function = Assert.IsAssignableFrom<AIFunction>(wrapped[0]);
        Assert.Equal(tool.Name, function.Name);
        Assert.Equal(tool.Description, function.Description);
        Assert.Equal(tool.JsonSchema.GetRawText(), function.JsonSchema.GetRawText());

        var result = await function.InvokeAsync(new AIFunctionArguments { ["text"] = "hi" });
        Assert.Equal("echo:hi", Text(result));
        Assert.Equal(["first", "second", "tool"], log);
    }

    [Fact]
    public async Task InterceptorCanShortCircuitAndSeeCallInfo()
    {
        ToolCallInfo? captured = null;
        var ran = false;
        var interceptor = new RecordingInterceptor(
            "block",
            [],
            (call, _, _) =>
            {
                captured = call;
                return Task.FromResult<object?>("blocked");
            });

        using var session = ToolInvocationContext.EnterSession("s1");
        using var callScope = ToolInvocationContext.Enter("c1");
        var wrapped = ToolInterceptorPipeline.Wrap([CreateTool(() => ran = true)], [interceptor]);
        var result = await ((AIFunction)wrapped[0]).InvokeAsync(new AIFunctionArguments { ["text"] = "x" });

        Assert.Equal("blocked", Text(result));
        Assert.False(ran);
        Assert.NotNull(captured);
        Assert.Equal("echo", captured.ToolName);
        Assert.Equal("s1", captured.SessionId);
        Assert.Equal("c1", captured.CallId);
    }

    [Fact]
    public async Task InterceptorExceptionFailsClosed()
    {
        var ran = false;
        var interceptor = new RecordingInterceptor(
            "boom",
            [],
            (_, _, _) => throw new InvalidOperationException("boom"));
        var wrapped = ToolInterceptorPipeline.Wrap([CreateTool(() => ran = true)], [interceptor]);
        var result = await ((AIFunction)wrapped[0]).InvokeAsync(new AIFunctionArguments { ["text"] = "x" });

        Assert.Contains("工具拦截器处理失败", Text(result));
        Assert.False(ran);
    }

    [Fact]
    public async Task ToolExceptionPassesThroughInterceptorsUnchanged()
    {
        var log = new List<string>();
        static string Boom(string text) => throw new InvalidOperationException("tool boom");
        var tool = AIFunctionFactory.Create(
            Boom,
            new AIFunctionFactoryOptions { Name = "boom", Description = "Boom" });
        var wrapped = ToolInterceptorPipeline.Wrap([tool], [new RecordingInterceptor("pass", log)]);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await ((AIFunction)wrapped[0]).InvokeAsync(new AIFunctionArguments { ["text"] = "x" }));

        Assert.Equal("tool boom", error.Message);
        Assert.Equal(["pass"], log);
    }
}

public sealed class PluginUiServiceTests
{
    private static PluginUiView View(string type = "button") => PluginUi.View(
        "标题",
        new PluginUiNode(type, Text: "内容", ActionId: type == "button" ? "ok" : null));

    [Fact]
    public async Task ShowWithoutSessionReturnsNull()
    {
        var service = new PluginUiService();
        var asked = false;
        service.UiRequested += _ => asked = true;

        var result = await service.ShowAsync("demo", View(), CancellationToken.None);

        Assert.Null(result);
        Assert.False(asked);
    }

    [Fact]
    public async Task RejectsUnknownNodeTypes()
    {
        var service = new PluginUiService();
        var asked = false;
        service.UiRequested += _ => asked = true;

        using var session = ToolInvocationContext.EnterSession("s1");
        var result = await service.ShowAsync("demo", View("script"), CancellationToken.None);

        Assert.Null(result);
        Assert.False(asked);
    }

    [Fact]
    public async Task ComposerPanelSlotIsAcceptedAndUnknownSlotRejected()
    {
        var service = new PluginUiService();
        PluginUiRequest? captured = null;
        service.UiRequested += request => captured = request;

        using var session = ToolInvocationContext.EnterSession("s1");

        Assert.Null(await service.ShowAsync(
            "demo",
            PluginUi.View("标题", PluginUi.Button("ok", "确定")) with { Slot = "unknown.slot" },
            CancellationToken.None));
        Assert.Null(captured);

        var pending = service.ShowAsync(
            "demo",
            PluginUi.View("标题", PluginUi.Button("ok", "确定")) with { Slot = PluginUiSlots.ComposerPanel },
            CancellationToken.None);
        Assert.NotNull(captured);
        Assert.Equal(PluginUiSlots.ComposerPanel, captured!.View.Slot);
        Assert.True(service.Cancel(captured.UiId, "demo"));
        Assert.Null(await pending);
    }

    [Fact]
    public async Task ImageNodeRequiresBase64DataUrl()
    {
        var service = new PluginUiService();
        PluginUiRequest? captured = null;
        service.UiRequested += request => captured = request;

        using var session = ToolInvocationContext.EnterSession("s1");

        Assert.Null(await service.ShowAsync(
            "demo",
            PluginUi.View("标题", PluginUi.Image("https://example.com/a.png")),
            CancellationToken.None));
        Assert.Null(captured);

        var pending = service.ShowAsync(
            "demo",
            PluginUi.View("标题", PluginUi.Image("data:image/svg+xml;base64,PHN2Zy8+", "示例图")),
            CancellationToken.None);
        Assert.NotNull(captured);
        Assert.True(service.Cancel(captured!.UiId, "demo"));
        Assert.Null(await pending);
    }

    [Fact]
    public async Task SubmitAndCancelResolveOnlyMatchingPlugin()
    {
        var service = new PluginUiService();
        PluginUiRequest? captured = null;
        service.UiRequested += request => captured = request;

        using (ToolInvocationContext.EnterSession("s1"))
        {
            var pending = service.ShowAsync("demo", View(), CancellationToken.None);
            Assert.NotNull(captured);
            Assert.False(service.Submit(captured!.UiId, "other", "ok", null));
            Assert.True(service.Submit(captured.UiId, "demo", "ok", new Dictionary<string, string> { ["k"] = "v" }));
            var result = await pending;
            Assert.Equal("ok", result!.ActionId);
            Assert.Equal("v", result.Values["k"]);
        }

        captured = null;
        using (ToolInvocationContext.EnterSession("s1"))
        {
            var pending = service.ShowAsync("demo", View(), CancellationToken.None);
            Assert.NotNull(captured);
            Assert.False(service.Cancel(captured!.UiId, "other"));
            Assert.True(service.Cancel(captured.UiId, "demo"));
            Assert.Null(await pending);
        }
    }

    [Fact]
    public async Task RegisterUpdateActionAndUnregisterSlots()
    {
        var service = new PluginUiService();
        var changes = 0;
        service.SlotsChanged += () => changes++;
        var actions = new List<PluginUiResult>();
        service.RegisterSlot(
            "demo",
            PluginUiSlots.ComposerLeading,
            "mode",
            View(),
            result =>
            {
                actions.Add(result);
                return Task.CompletedTask;
            });

        var entry = Assert.Single(service.Slots);
        Assert.Equal("demo", entry.PluginId);
        Assert.Equal(PluginUiSlots.ComposerLeading, entry.Slot);
        Assert.Equal(1, changes);

        Assert.True(service.UpdateSlot("demo", PluginUiSlots.ComposerLeading, "mode", View("text")));
        Assert.Equal("text", service.Slots[0].View.Content.Type);
        Assert.Equal(2, changes);

        Assert.True(await service.InvokeSlotActionAsync(
            entry.EntryId, "ok", new Dictionary<string, string> { ["k"] = "v" }));
        var action = Assert.Single(actions);
        Assert.Equal("ok", action.ActionId);
        Assert.Equal("v", action.Values["k"]);
        Assert.False(await service.InvokeSlotActionAsync("missing", "ok", null));

        service.UnregisterPlugin("demo");
        Assert.Empty(service.Slots);
        Assert.Equal(3, changes);
    }

    [Fact]
    public void InvalidSlotAndInvalidViewAreIgnored()
    {
        var service = new PluginUiService();
        service.RegisterSlot("demo", "unknown.slot", "x", View(), null);
        Assert.Empty(service.Slots);

        service.RegisterSlot("demo", PluginUiSlots.ComposerLeading, "x", View("script"), null);
        Assert.Empty(service.Slots);
    }

    [Fact]
    public async Task SidebarPageSlotValidatesTitleAndDispatchesAction()
    {
        var service = new PluginUiService();
        var actions = new List<PluginUiResult>();

        service.RegisterSlot("demo", PluginUiSlots.SidebarPage, "missing-title", PluginUi.View(null, PluginUi.Text("x")), null);
        Assert.Empty(service.Slots);

        service.RegisterSlot(
            "demo",
            PluginUiSlots.SidebarPage,
            "overview",
            PluginUi.Page("概览", PluginUi.Text("页面内容"), icon: "zap", description: "说明"),
            result =>
            {
                actions.Add(result);
                return Task.CompletedTask;
            });

        var entry = Assert.Single(service.Slots);
        Assert.Equal(PluginUiSlots.SidebarPage, entry.Slot);
        Assert.Equal("概览", entry.View.Title);
        Assert.Equal("zap", entry.View.Icon);
        Assert.False(entry.View.Dismissible);

        Assert.True(service.UpdateSlot(
            "demo",
            PluginUiSlots.SidebarPage,
            "overview",
            PluginUi.Page("新概览", PluginUi.Text("新内容"), icon: "settings")));
        Assert.Equal("新概览", service.Slots[0].View.Title);
        Assert.Equal("settings", service.Slots[0].View.Icon);

        Assert.True(await service.InvokeSlotActionAsync(entry.EntryId, "refresh", null));
        var action = Assert.Single(actions);
        Assert.Equal("refresh", action.ActionId);
    }

    [Fact]
    public async Task CancellationTokenCancelsPendingUi()
    {
        var service = new PluginUiService();
        PluginUiRequest? captured = null;
        service.UiRequested += request => captured = request;
        using var cts = new CancellationTokenSource();

        using var session = ToolInvocationContext.EnterSession("s1");
        var pending = service.ShowAsync("demo", View(), cts.Token);
        Assert.NotNull(captured);
        cts.Cancel();

        Assert.Null(await pending);
        Assert.True(captured!.IsResolved);
    }
}
