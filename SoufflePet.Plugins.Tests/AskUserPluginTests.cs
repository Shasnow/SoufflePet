// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.AskUser;

namespace SoufflePet.Plugins.Tests;

public sealed class AskUserPluginTests
{
    private sealed class FakeUi(Func<PluginUiView, PluginUiResult?> handler) : IPluginUi
    {
        public List<PluginUiView> Views { get; } = [];

        public Task<PluginUiResult?> ShowAsync(PluginUiView view, CancellationToken cancellationToken = default)
        {
            Views.Add(view);
            return Task.FromResult(handler(view));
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

    private static async Task<(AIFunction Tool, FakeUi Ui)> CreatePluginAsync(
        Func<PluginUiView, PluginUiResult?> handler)
    {
        var ui = new FakeUi(handler);
        var plugin = new AskUserPlugin();
        var context = new PluginContext(
            "ask-user",
            "unused",
            "unused",
            null,
            NullLogger.Instance,
            ui,
            (_, _) => Task.CompletedTask);
        await plugin.InitializeAsync(context, CancellationToken.None);

        var tools = new List<AIFunction>();
        plugin.BuildTools(tools);
        return (Assert.Single(tools), ui);
    }

    private static ValueTask<object?> InvokeAsync(AIFunction tool, AskUserQuestion[]? questions) =>
        tool.InvokeAsync(new AIFunctionArguments { ["questions"] = questions });

    private static string? Text(object? result) => result?.ToString();

    [Fact]
    public async Task RegistersAskUserTool()
    {
        var (tool, _) = await CreatePluginAsync(_ => null);
        Assert.Equal("ask_user", tool.Name);
    }

    [Fact]
    public async Task ProvidesDisplayTemplateForFirstQuestion()
    {
        var (tool, _) = await CreatePluginAsync(_ => null);

        Assert.True(tool.AdditionalProperties.TryGetValue("display", out var display));
        Assert.Equal("提问 · {questions[0].question}", display);
    }

    [Fact]
    public async Task EmptyQuestionsReturnFailureWithoutShowingUi()
    {
        var (tool, ui) = await CreatePluginAsync(_ => null);

        var result = await InvokeAsync(tool, []);

        Assert.Empty(ui.Views);
        Assert.Contains("questions 不能为空", Text(result));
    }

    [Fact]
    public async Task AsksEachQuestionInComposerPanelSlotAndJoinsAnswers()
    {
        var (tool, ui) = await CreatePluginAsync(view =>
            view.Description == "1 / 2"
                ? new PluginUiResult("opt:1", new Dictionary<string, string>())
                : new PluginUiResult("submit", new Dictionary<string, string> { ["answer"] = "没有更多" }));

        var questions = new[]
        {
            new AskUserQuestion
            {
                Question = "选哪个？",
                Options =
                [
                    new AskUserOption { Text = "A" },
                    new AskUserOption { Text = "B", Description = "第二个" },
                ],
            },
            new AskUserQuestion { Question = "补充说明？" },
        };

        var result = await InvokeAsync(tool, questions);

        Assert.Equal(2, ui.Views.Count);
        Assert.All(ui.Views, view => Assert.Equal(PluginUiSlots.ComposerPanel, view.Slot));
        Assert.Equal("需要你的确认", ui.Views[0].Title);
        Assert.Equal("1 / 2", ui.Views[0].Description);
        Assert.Equal("2 / 2", ui.Views[1].Description);

        static IEnumerable<PluginUiNode> Flatten(PluginUiNode node) =>
            node.Children is null ? [node] : [node, .. node.Children.SelectMany(Flatten)];

        var nodes = Flatten(ui.Views[0].Content).ToList();
        Assert.Contains(nodes, node => node.ActionId == "opt:1" && node.Description == "第二个");
        Assert.Contains(nodes, node => node.ActionId == "submit");
        Assert.Contains(nodes, node => node.ActionId == "cancel");
        Assert.Contains(nodes, node => node.Type == "textarea" && node.Field == "answer");

        Assert.Equal("用户已回答：\n1. 选哪个？\n→ B\n2. 补充说明？\n→ 没有更多", Text(result));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("cancel")]
    public async Task CancelledQuestionReturnsCancellationMessage(string? action)
    {
        var (tool, _) = await CreatePluginAsync(_ =>
            action is null ? null : new PluginUiResult(action, new Dictionary<string, string>()));

        var result = await InvokeAsync(tool,
        [
            new AskUserQuestion { Question = "选哪个？", Options = [new AskUserOption { Text = "A" }] },
        ]);

        Assert.Equal("用户没有回答提问（已取消）。", Text(result));
    }

    [Fact]
    public async Task EmptySubmitReasksInsteadOfCancelling()
    {
        var calls = 0;
        var (tool, ui) = await CreatePluginAsync(_ =>
            ++calls == 1
                ? new PluginUiResult("submit", new Dictionary<string, string> { ["answer"] = "  " })
                : new PluginUiResult("submit", new Dictionary<string, string> { ["answer"] = "补充" }));

        var result = await InvokeAsync(tool,
        [
            new AskUserQuestion { Question = "补充说明？" },
        ]);

        Assert.Equal(2, ui.Views.Count);
        Assert.Equal("用户已回答：\n1. 补充说明？\n→ 补充", Text(result));
    }
}
