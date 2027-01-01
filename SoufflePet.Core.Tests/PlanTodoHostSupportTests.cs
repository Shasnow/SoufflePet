// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using SoufflePet.Core.Chat;
using SoufflePet.Core.Services.Plugins;
using SoufflePet.Plugin.Sdk;
using Xunit;

namespace SoufflePet.Core.Tests;

public sealed class PlanTodoHostSupportTests
{
    private sealed class FakePluginService : IPluginService
    {
        public IReadOnlyList<PluginDescriptor> Plugins => [];
        public IReadOnlyList<string> SearchDirectories => [];
        public string InstallDirectory => string.Empty;
        public event EventHandler? Changed { add { } remove { } }

        public string? Reminder { get; set; }
        public string? LastSessionId { get; private set; }
        public List<string> DeletedSessions { get; } = [];

        public Task<IReadOnlyList<AITool>> GetToolsAsync(
            IReadOnlyCollection<string>? reservedNames = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AITool>>([]);

        public IReadOnlyList<IToolInterceptor> GetToolInterceptors() => [];

        public Task<IReadOnlyList<PluginCommandRegistration>> GetCommandsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PluginCommandRegistration>>([]);

        public Task<IReadOnlyList<string>> BuildUserMessageRemindersAsync(
            string sessionId,
            CancellationToken cancellationToken = default)
        {
            LastSessionId = sessionId;
            return Task.FromResult<IReadOnlyList<string>>(
                string.IsNullOrWhiteSpace(Reminder) ? [] : [Reminder]);
        }

        public Task NotifySessionDeletedAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            DeletedSessions.Add(sessionId);
            return Task.CompletedTask;
        }

        public ResponsePipeline CreateResponsePipeline(string modelId) => new([]);

        public Task SetEnabledAsync(string pluginId, bool enabled, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SaveConfigAsync(string pluginId, JsonElement config, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public void Discover() { }
        public PluginInstallResult Install(string archivePath) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class FakeLlm : ILlmChatService
    {
        public List<IReadOnlyList<ChatMessage>> Histories { get; } = [];
        public List<IReadOnlyList<ChatMessage>> Summaries { get; } = [];

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            ChatModelConfig model,
            IReadOnlyList<ChatMessage> history,
            [EnumeratorCancellation] CancellationToken cancellationToken,
            IChatSession? session = null)
        {
            Histories.Add([.. history]);
            await Task.Yield();
            yield return new LlmTextDelta("好的");
        }

        public async IAsyncEnumerable<LlmStreamEvent> SummarizeAsync(
            ChatModelConfig model,
            IReadOnlyList<ChatMessage> history,
            string instruction,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Summaries.Add([.. history]);
            await Task.Yield();
            yield return new LlmTextDelta("摘要");
        }
    }

    private sealed class FakeStatistics : IStatisticsService
    {
        public string UsageText => string.Empty;
        public UsageSnapshot Usage => default;
        public GlobalUsageSnapshot GlobalUsage => default;
        public void AddUsage(long inputTokens, long outputTokens, long cachedInputTokens) { }
        public void AddPoke() { }
        public void AddHeadPat() { }
        public void AddConversation() { }
        public IReadOnlyList<StatisticItem> Snapshot() => [];
    }

    [Fact]
    public async Task SessionSlotsAreScopedAndComposerPanelRequiresSession()
    {
        var service = new PluginUiService();
        var view = PluginUi.View(null, PluginUi.Text("状态"));
        var actions = new List<string>();

        service.RegisterSlot("demo", PluginUiSlots.ComposerPanel, "panel", view, _ => Task.CompletedTask);
        Assert.Empty(service.Slots);

        service.RegisterSessionSlot("demo", "s1", PluginUiSlots.ComposerPanel, "panel", view,
            result => { actions.Add(result.ActionId); return Task.CompletedTask; });
        service.RegisterSessionSlot("demo", "s2", PluginUiSlots.ComposerPanel, "panel", view,
            _ => Task.CompletedTask);

        Assert.Equal(2, service.Slots.Count);
        var s1 = Assert.Single(service.Slots, entry => entry.SessionId == "s1");
        Assert.Equal(PluginUiSlots.ComposerPanel, s1.Slot);
        Assert.NotEqual(s1.EntryId, service.Slots.Single(entry => entry.SessionId == "s2").EntryId);

        var updated = PluginUi.View(null, PluginUi.Text("已更新"));
        Assert.True(service.UpdateSessionSlot("demo", "s1", PluginUiSlots.ComposerPanel, "panel", updated));
        Assert.Equal("已更新", service.Slots.Single(entry => entry.SessionId == "s1").View.Content.Text);
        Assert.False(service.UpdateSlot("demo", PluginUiSlots.ComposerPanel, "panel", updated));

        Assert.True(await service.InvokeSlotActionAsync(s1.EntryId, "exit-plan", null));
        Assert.Equal(["exit-plan"], actions);

        Assert.True(service.UnregisterSessionSlot("demo", "s1", PluginUiSlots.ComposerPanel, "panel"));
        Assert.DoesNotContain(service.Slots, entry => entry.SessionId == "s1");
        Assert.Contains(service.Slots, entry => entry.SessionId == "s2");

        service.RegisterSessionSlot("demo", "s2", PluginUiSlots.ComposerLeading, "mode", view, _ => Task.CompletedTask);
        Assert.True(service.UnregisterSession("s2"));
        Assert.DoesNotContain(service.Slots, entry => entry.SessionId == "s2");
    }

    [Fact]
    public async Task SessionScopedLeadingSlotIsAllowedButSidebarIsNot()
    {
        var service = new PluginUiService();
        var view = PluginUi.View(null, PluginUi.Text("入口"));
        service.RegisterSessionSlot("demo", "s1", PluginUiSlots.ComposerLeading, "mode", view, _ => Task.CompletedTask);
        service.RegisterSessionSlot("demo", "s1", PluginUiSlots.SidebarPage, "page", PluginUi.Page("页面", view.Content),
            _ => Task.CompletedTask);

        var entry = Assert.Single(service.Slots);
        Assert.Equal(PluginUiSlots.ComposerLeading, entry.Slot);
        Assert.Equal("s1", entry.SessionId);
    }

    [Fact]
    public async Task ChatSessionAppendsPluginReminderToUserMessage()
    {
        var root = TempDirectory.Create("soufflepet-reminder-tests");
        try
        {
            var settings = new SouffleSettings { ChatMemoryEnabled = false, TimeAwarenessEnabled = false };
            settings.ChatProviders.Add(new ChatProviderConfig
            {
                Name = "deepseek",
                BaseUrl = "https://example.test/v1",
                ApiKey = "k",
                Models = [new ChatProviderModel { ModelId = "deepseek-chat", Name = "DeepSeek Chat", IsActive = true }],
            });
            settings.RebuildChatModels();
            settings.ChatModelKey = settings.ChatModels[0].Key;

            var plugins = new FakePluginService();
            var llm = new FakeLlm();
            var store = new ChatSessionStore(Path.Combine(root, "sessions"), Path.Combine(root, "memory.json"));
            var factory = new ChatSessionFactory(
                settings,
                llm,
                new PluginUiService(),
                new ChatFileService(),
                new FakeStatistics(),
                plugins);
            await using var manager = new ChatSessionManager(settings, factory, store);
            var session = manager.ActiveSession!;

            await session.SendAsync("普通消息", null, CancellationToken.None);
            await session.WaitForIdleAsync();
            var baseline = Assert.Single(llm.Histories.First(), message => message.Role == ChatRole.User);
            Assert.Equal("普通消息", baseline.Text);
            Assert.DoesNotContain("system_reminder", baseline.Text);

            plugins.Reminder = "【计划模式】只读调研";
            await session.SendAsync("计划任务", null, CancellationToken.None);
            await session.WaitForIdleAsync();

            Assert.Equal(session.Id, plugins.LastSessionId);
            var user = Assert.Single(llm.Histories.Last(),
                message => message.Role == ChatRole.User && (message.Text ?? string.Empty).Contains("计划任务"));
            Assert.EndsWith("<system_reminder>\n【计划模式】只读调研\n</system_reminder>", user.Text);
        }
        finally
        {
            TempDirectory.Delete(root);
        }
    }

    [Fact]
    public async Task DiscardedDraftNotifiesPluginsForCleanup()
    {
        var root = TempDirectory.Create("soufflepet-draft-cleanup-tests");
        try
        {
            var settings = new SouffleSettings { ChatMemoryEnabled = false, TimeAwarenessEnabled = false };
            settings.ChatProviders.Add(new ChatProviderConfig
            {
                Name = "deepseek",
                BaseUrl = "https://example.test/v1",
                ApiKey = "k",
                Models = [new ChatProviderModel { ModelId = "deepseek-chat", Name = "DeepSeek Chat", IsActive = true }],
            });
            settings.RebuildChatModels();
            settings.ChatModelKey = settings.ChatModels[0].Key;

            var plugins = new FakePluginService();
            var llm = new FakeLlm();
            var store = new ChatSessionStore(Path.Combine(root, "sessions"), Path.Combine(root, "memory.json"));
            var factory = new ChatSessionFactory(
                settings,
                llm,
                new PluginUiService(),
                new ChatFileService(),
                new FakeStatistics(),
                plugins);
            await using var manager = new ChatSessionManager(settings, factory, store);

            var promoted = manager.ActiveSession!;
            await promoted.SendAsync("第一条消息", null, CancellationToken.None);
            await promoted.WaitForIdleAsync();

            var draft = await manager.CreateAsync(null, CancellationToken.None);
            await manager.OpenAsync(promoted.Id, CancellationToken.None);
            var replacement = await manager.CreateAsync(null, CancellationToken.None);

            Assert.Contains(draft.Id, plugins.DeletedSessions);
            Assert.NotEqual(draft.Id, replacement.Id);
        }
        finally
        {
            TempDirectory.Delete(root);
        }
    }

    [Fact]
    public async Task TitleGenerationStripsAllSystemReminderBlocks()
    {
        var root = TempDirectory.Create("soufflepet-title-reminder-tests");
        try
        {
            var settings = new SouffleSettings
            {
                ChatMemoryEnabled = false,
                TimeAwarenessEnabled = true,
                TitleGenerationEnabled = true,
            };
            settings.ChatProviders.Add(new ChatProviderConfig
            {
                Name = "deepseek",
                BaseUrl = "https://example.test/v1",
                ApiKey = "k",
                Models = [new ChatProviderModel { ModelId = "deepseek-chat", Name = "DeepSeek Chat", IsActive = true }],
            });
            settings.RebuildChatModels();
            settings.ChatModelKey = settings.ChatModels[0].Key;
            settings.AuxiliaryModelKeys = [settings.ChatModels[0].Key];

            var plugins = new FakePluginService { Reminder = "【计划模式】只读调研" };
            var llm = new FakeLlm();
            var store = new ChatSessionStore(Path.Combine(root, "sessions"), Path.Combine(root, "memory.json"));
            var factory = new ChatSessionFactory(
                settings,
                llm,
                new PluginUiService(),
                new ChatFileService(),
                new FakeStatistics(),
                plugins);
            await using var manager = new ChatSessionManager(settings, factory, store);
            var session = manager.ActiveSession!;

            await session.SendAsync("计划任务", null, CancellationToken.None);
            await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(session.TitleTask);
            await session.TitleTask!.WaitAsync(TimeSpan.FromSeconds(5));

            var summary = Assert.Single(llm.Summaries);
            var user = Assert.Single(summary, message => message.Role == ChatRole.User);
            Assert.Equal("计划任务", user.Text);
            Assert.DoesNotContain("system_reminder", user.Text);
            Assert.DoesNotContain("计划模式", user.Text);
        }
        finally
        {
            TempDirectory.Delete(root);
        }
    }
}
