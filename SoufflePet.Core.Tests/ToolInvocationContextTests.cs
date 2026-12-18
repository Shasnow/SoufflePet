// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SoufflePet.Core.Services.Plugins;
using SoufflePet.Plugin.Sdk;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>工具上下文：会话 id / 调用 id 随异步流程隔离，并带到插件 UI 与提问请求上。</summary>
public sealed class ToolInvocationContextTests
{
    [Fact]
    public async Task SessionScopeIsIsolatedBetweenConcurrentFlows()
    {
        using var outer = ToolInvocationContext.EnterSession("outer");

        var first = RunInSessionAsync("first");
        var second = RunInSessionAsync("second");

        Assert.Equal("first", await first);
        Assert.Equal("second", await second);
        Assert.Equal("outer", ToolInvocationContext.CurrentSessionId);
    }

    [Fact]
    public void SessionScopeRestoresPreviousValue()
    {
        using (ToolInvocationContext.EnterSession("a"))
        {
            Assert.Equal("a", ToolInvocationContext.CurrentSessionId);
            using (ToolInvocationContext.EnterSession("b"))
                Assert.Equal("b", ToolInvocationContext.CurrentSessionId);
            Assert.Equal("a", ToolInvocationContext.CurrentSessionId);
        }

        Assert.Equal(string.Empty, ToolInvocationContext.CurrentSessionId);
    }

    [Fact]
    public async Task PluginUiRequestCarriesSessionAndCallId()
    {
        var service = new PluginUiService();
        PluginUiRequest? captured = null;
        service.UiRequested += request =>
        {
            captured = request;
            request.Submit(new PluginUiResult("ok", new Dictionary<string, string>()));
        };

        using var session = ToolInvocationContext.EnterSession("session-a");
        using var call = ToolInvocationContext.Enter("call-1");
        var result = await service.ShowAsync(
            "demo",
            PluginUi.View("提示", PluginUi.Button("ok", "确定")),
            CancellationToken.None);

        Assert.NotNull(captured);
        Assert.Equal("session-a", captured.SessionId);
        Assert.Equal("call-1", captured.CallId);
        Assert.Equal("ok", result!.ActionId);
    }

    [Fact]
    public async Task QuestionRequestCarriesSessionAndCallId()
    {
        var service = new UserQuestionService();
        UserQuestionRequest? captured = null;
        service.QuestionAsked += request =>
        {
            captured = request;
            request.Submit([]);
        };

        using var session = ToolInvocationContext.EnterSession("session-b");
        using var call = ToolInvocationContext.Enter("call-2");
        var answers = await service.AskAsync(
            [new UserQuestion("继续吗？", [])],
            CancellationToken.None);

        Assert.NotNull(answers);
        Assert.NotNull(captured);
        Assert.Equal("session-b", captured.SessionId);
        Assert.Equal("call-2", captured.CallId);
    }

    private static async Task<string> RunInSessionAsync(string sessionId)
    {
        using var scope = ToolInvocationContext.EnterSession(sessionId);
        await Task.Delay(20);
        return ToolInvocationContext.CurrentSessionId;
    }
}
