// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoufflePet.Core.Chat;
using SoufflePet.Core.Services.Plugins;
using SoufflePet.Core.Services.Tools;
using SoufflePet.Plugin.Sdk;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>ChatSession / ChatSessionManager 的行为测试：假模型流、插件 UI、取消、持久化与迁移。</summary>
public sealed class ChatSessionTests : IAsyncLifetime
{
    private readonly string _root = TempDirectory.Create("soufflepet-chat-tests");

    private SouffleSettings _settings = null!;
    private PluginUiService _pluginUi = null!;
    private ChatFileService _files = null!;
    private FakeStatistics _statistics = null!;
    private ChatSessionStore _store = null!;
    private ChatSessionFactory _factory = null!;
    private ChatSessionManager _manager = null!;

    private string SessionsRoot => Path.Combine(_root, "sessions");

    public Task InitializeAsync()
    {
        _settings = new SouffleSettings { ChatMemoryEnabled = true, TimeAwarenessEnabled = false };
        _settings.ChatProviders.Add(new ChatProviderConfig
        {
            Name = "p",
            BaseUrl = "https://example.test/v1",
            ApiKey = "k",
            Models = [new ChatProviderModel { ModelId = "model", Name = "模型", IsActive = true }],
        });
        _settings.RebuildChatModels();
        _settings.ChatModelKey = _settings.ChatModels[0].Key;

        _pluginUi = new PluginUiService();
        _files = new ChatFileService();
        _statistics = new FakeStatistics();
        _store = new ChatSessionStore(SessionsRoot, Path.Combine(_root, "memory.json"));

        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        TempDirectory.Delete(_root);
        return Task.CompletedTask;
    }

    private ChatSessionManager CreateManager(ILlmChatService llm)
    {
        _factory = new ChatSessionFactory(_settings, llm, _pluginUi, _files, _statistics);
        _manager = new ChatSessionManager(_settings, _factory, _store);
        return _manager;
    }

    [Fact]
    public async Task SendStreamsTextAndReloadsFromSessionFile()
    {
        var llm = new FakeLlm((_, _, _) => Streams(
            new LlmTextDelta("你"),
            new LlmTextDelta("好"),
            new LlmUsageEvent(11, 3, 2)));
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync("在吗", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var snapshot = session.Snapshot;
        Assert.False(snapshot.Generating);
        Assert.Collection(snapshot.Messages,
            message =>
            {
                Assert.Equal(ChatMessageKinds.User, message.Kind);
                Assert.Equal("在吗", message.Text);
            },
            message =>
            {
                Assert.Equal(ChatMessageKinds.Assistant, message.Kind);
                Assert.Equal("你好", message.Text);
                Assert.Equal(11, message.Usage!.InputTokens);
            });
        Assert.Equal(1, _statistics.Conversations);

        var id = session.Id;
        await manager.DisposeAsync();
        _manager = null!;

        var reloaded = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var opened = await reloaded.OpenAsync(id, CancellationToken.None);
            var restored = opened.Snapshot;
            Assert.Equal(2, restored.Messages.Count);
            Assert.Equal("你好", restored.Messages[1].Text);
            Assert.Equal(11, restored.Messages[1].Usage!.InputTokens);
            Assert.Equal(11, restored.Usage!.InputTokens);
            Assert.Equal(2, restored.Usage.CachedInputTokens);
        }
        finally
        {
            await reloaded.DisposeAsync();
        }
    }

    [Fact]
    public async Task ClearContextKeepsTranscriptButForgetsOnRestart()
    {
        IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>? next = null;
        var llm = new FakeLlm((_, history, _) =>
        {
            next = history;
            return Streams(new LlmTextDelta("好"));
        });
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync("记得这个问题", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var result = await SlashCommands.ExecuteAsync(session, "/clear");
        Assert.True(result.Success);

        // 屏幕上的聊天记录保留，末尾是清空提示
        Assert.Contains(session.Snapshot.Messages,
            message => message.Kind == ChatMessageKinds.User && message.Text == "记得这个问题");
        Assert.Contains(session.Snapshot.Messages, message => message.Kind == ChatMessageKinds.Assistant);
        Assert.Equal(ChatMessageKinds.Notice, session.Snapshot.Messages.Last().Kind);

        var id = session.Id;
        await manager.DisposeAsync();
        _manager = null!;

        // 重启：屏幕记录照常恢复，但下一轮请求历史不含清空前的对话（windowTurns 已置 0）
        var reopenedManager = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var reopened = await reopenedManager.OpenAsync(id, CancellationToken.None);
            Assert.Contains(reopened.Snapshot.Messages,
                message => message.Kind == ChatMessageKinds.User && message.Text == "记得这个问题");

            await reopened.SendAsync("新的问题", null, CancellationToken.None);
            await reopened.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.NotNull(next);
            Assert.DoesNotContain(next!, message => message.Text.Contains("记得这个问题"));
            Assert.Contains(next!, message => message.Text.Contains("新的问题"));
        }
        finally
        {
            await reopenedManager.DisposeAsync();
        }
    }

    [Fact]
    public async Task LoadsOlderMessagesFromDiskAfterRestart()
    {
        var llm = new FakeLlm((_, _, _) => Streams(new LlmTextDelta("好")));
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        // 60 轮对话（120 条气泡），超过首屏的 50 条
        for (var i = 0; i < 60; i++)
        {
            await session.SendAsync($"问题{i}", null, CancellationToken.None);
            await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        var id = session.Id;
        await manager.DisposeAsync();
        _manager = null!;

        var reloaded = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var opened = await reloaded.OpenAsync(id, CancellationToken.None);
            var first = opened.Snapshot;
            Assert.True(first.HasOlderMessages);
            Assert.Equal(50, first.Messages.Count);
            Assert.Equal("问题35", first.Messages[0].Text);

            var older = await opened.LoadOlderMessagesAsync(
                first.Messages[0].Id, 20, CancellationToken.None);
            Assert.True(older.HasMore);
            Assert.Equal(20, older.Messages.Count);
            Assert.Equal("问题25", older.Messages[0].Text);

            var oldest = await opened.LoadOlderMessagesAsync(
                older.Messages[0].Id, 200, CancellationToken.None);
            Assert.False(oldest.HasMore);
            Assert.Equal(50, oldest.Messages.Count);
            Assert.Equal("问题0", oldest.Messages[0].Text);
            Assert.Equal(120, opened.Snapshot.Messages.Count);
        }
        finally
        {
            await reloaded.DisposeAsync();
        }
    }

    [Fact]
    public async Task AutoCompactsWhenContextExceedsWindow()
    {
        // 窗口 64K → 保留预算约 6.5K token、触发线约 54.9K token；轮数与拆分点无关
        _settings.DefaultContextWindowTokens = 64 * 1024;

        var histories = new List<IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>>();
        async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> history)
        {
            histories.Add(history);
            await Task.Yield();
            yield return new LlmTextDelta("回复");
        }

        // 服务端实际输入还包含系统提示词与工具定义：在文本估算之外加 10K 模拟这部分开销
        var llm = new FakeLlm(
            (_, history, _) => StreamAsync(history),
            actualInput: (_, history) => TokenEstimator.EstimateMessages(history) + 10_000);
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        // 第一轮响应的实际输入约 62.5K（文本约 52.5K + 开销），已超过触发线；第二轮请求前据此压缩
        await session.SendAsync(new string('a', 210_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await session.SendAsync(new string('b', 30_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // 第二次请求前已压缩：摘要挂进历史，只保留预算内的最近一轮原文
        var last = histories[^1];
        Assert.Contains(last, message => message.Text.Contains("<conversation_summary>"));
        Assert.Equal(1, last.Count(message => message.Role == Microsoft.Extensions.AI.ChatRole.User));
        Assert.Contains(session.Snapshot.Messages, message => message.Text.Contains("已压缩上下文"));
        // 摘要本体单独一条气泡（默认展开），自动压缩也要能让用户看到被折叠成什么
        var summaryBubble = Assert.Single(
            session.Snapshot.Messages, message => message.Kind == ChatMessageKinds.Summary);
        Assert.Equal("已压缩的对话摘要", summaryBubble.Text);
        Assert.True(summaryBubble.Expanded);

        // 压缩气泡要排在本次回复之前：自动压缩时助手占位气泡已存在，
        // 若提示直接追加到末尾，回复会写到它们上面，压缩气泡就永远停在列表底部。
        var messages = session.Snapshot.Messages.ToList();
        var startedAt = messages.FindIndex(message => message.Text.Contains("正在压缩上下文"));
        var doneAt = messages.FindIndex(message => message.Text.Contains("已压缩上下文"));
        var summaryAt = messages.FindIndex(message => message.Kind == ChatMessageKinds.Summary);
        Assert.True(startedAt >= 0 && doneAt > startedAt);
        Assert.True(summaryAt > doneAt);
        Assert.True(summaryAt < messages.Count - 1);
        Assert.Equal("回复", messages[^1].Text);
        // 轮内自动压缩的开始与完成提示都属于本轮过程，不能按 notice 独立成轮
        Assert.Equal(ChatMessageKinds.Progress, messages[startedAt].Kind);
        Assert.Equal(ChatMessageKinds.Progress, messages[doneAt].Kind);
    }

    [Fact]
    public async Task KeepsEarlierMessagesVisibleAfterRestartWhenCompacted()
    {
        _settings.DefaultContextWindowTokens = 64 * 1024;

        async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> history)
        {
            await Task.Yield();
            yield return new LlmTextDelta("回复");
        }

        var llm = new FakeLlm(
            (_, history, _) => StreamAsync(history),
            actualInput: (_, history) => TokenEstimator.EstimateMessages(history) + 10_000);
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        // 第一轮把上下文撑到触发线以上，第二轮请求前自动压缩，只保留最近一轮原文
        await session.SendAsync($"第一条问题 {new string('a', 210_000)}", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await session.SendAsync("第二条问题", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var id = session.Id;
        await manager.DisposeAsync();
        _manager = null!;

        var reloaded = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var opened = await reloaded.OpenAsync(id, CancellationToken.None);
            var messages = opened.Snapshot.Messages;
            // 模型上下文仍只保留压缩窗口，但界面要恢复全部轮次：更早的提问不能丢
            Assert.Contains(messages, message =>
                message.Kind == ChatMessageKinds.User &&
                message.Text.StartsWith("第一条问题", StringComparison.Ordinal));
            Assert.Contains(messages, message =>
                message.Kind == ChatMessageKinds.User && message.Text == "第二条问题");
            Assert.Equal(2, messages.Count(message => message.Kind == ChatMessageKinds.User));
        }
        finally
        {
            await reloaded.DisposeAsync();
        }
    }

    [Fact]
    public async Task CompactionSplitsByTokensNotByTurnCount()
    {
        // 保留预算约 6.5K token：历史总量（约 40K）超过预算但远没到自动触发线（54.9K），
        // 只要执行压缩，就必须由 token 预算决定拆分点（仅保留最后一轮），而不是「保留最近 30 轮」。
        _settings.DefaultContextWindowTokens = 64 * 1024;
        _settings.HistoryKeepTurns = 30;

        var summarized = new List<IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>>();
        var llm = new FakeLlm(
            (_, _, _) => Streams(new LlmTextDelta("回复")),
            summary: "要点摘要",
            onSummarize: summarized.Add);
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync(new string('a', 160_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await session.SendAsync("问题2", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var result = await SlashCommands.ExecuteAsync(session, "/compact");

        Assert.True(result.Success);
        // 保留 1 轮原文并报告大致的保留 token 数
        Assert.Contains("保留最近 1 轮原文", result.Message);
        Assert.Single(summarized);

        var last = session.Snapshot.Messages.Last(message => message.Kind == ChatMessageKinds.Notice);
        Assert.Contains("已压缩上下文", last.Text);
        // 手动压缩没有活动轮次：进度提示仍是独立 notice，不会被折进过程
        var progress = session.Snapshot.Messages.Single(message => message.Text.Contains("正在压缩上下文"));
        Assert.Equal(ChatMessageKinds.Notice, progress.Kind);
    }

    [Fact]
    public async Task DropsOldestTurnsWhenCompactionFails()
    {
        _settings.DefaultContextWindowTokens = 64 * 1024;
        _settings.HistoryKeepTurns = 1;

        var histories = new List<IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>>();
        async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> history)
        {
            histories.Add(history);
            await Task.Yield();
            yield return new LlmTextDelta("回复");
        }

        // 摘要恒为空 → 压缩失败，退回按轮数丢弃
        var llm = new FakeLlm(
            (_, history, _) => StreamAsync(history),
            actualInput: (_, history) => TokenEstimator.EstimateMessages(history) + 10_000,
            summary: string.Empty);
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync(new string('a', 210_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await session.SendAsync(new string('b', 30_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // 没有摘要，但旧的轮次已被丢弃：请求里只剩本轮提问
        var last = histories[^1];
        Assert.DoesNotContain(last, message => message.Text.Contains("<conversation_summary>"));
        Assert.Equal(1, last.Count(message => message.Role == Microsoft.Extensions.AI.ChatRole.User));
        var failed = Assert.Single(session.Snapshot.Messages, message => message.Text.Contains("压缩失败"));
        var dropped = Assert.Single(session.Snapshot.Messages, message => message.Text.Contains("按轮数丢弃"));
        // 轮内失败的压缩提示与兜底丢弃提示都属于本轮过程，不能以 notice 切断折叠
        Assert.Equal(ChatMessageKinds.Progress, failed.Kind);
        Assert.Equal(ChatMessageKinds.Progress, dropped.Kind);
        // 压缩没成，就没有摘要气泡（否则「摘要为空」也会让界面以为压缩成功）
        Assert.DoesNotContain(session.Snapshot.Messages, message => message.Kind == ChatMessageKinds.Summary);
    }

    [Fact]
    public async Task TurnContextGuardCompactsMidTurn()
    {
        // 窗口 64K → 触发线约 48.3K（80% 减预留 4K）、保留预算约 6.5K。
        // 第一轮响应的实际输入约 45K，不触发；第二轮请求已经约 85K，响应报告后守卫在下一次请求前压缩。
        _settings.DefaultContextWindowTokens = 64 * 1024;

        var guardResults = new List<IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>?>();

        async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> history)
        {
            await Task.Yield();
            yield return new LlmTextDelta("回复");
            // 服务端报告本次请求的实际输入量（文本估算 + 系统提示词/工具定义的开销）
            var actual = TokenEstimator.EstimateMessages(history) + 10_000;
            yield return new LlmUsageEvent(actual, 0, 0, actual);
        }

        // 模拟工具循环：一轮响应（含用量）结束后、下一轮请求前问守卫
        var llm = new FakeLlm(
            (_, history, _) => StreamAsync(history),
            guard: async contextGuard =>
            {
                var compacted = await contextGuard.CompactIfNeededAsync(CancellationToken.None);
                guardResults.Add(compacted);
                return compacted;
            });
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync(new string('a', 140_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await session.SendAsync(new string('b', 160_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // 第一轮实际输入未过触发线 → 不压缩；第二轮响应的实际输入约 90K → 压缩并返回重建后的历史
        Assert.Equal(2, guardResults.Count);
        Assert.Null(guardResults[0]);
        var compacted = Assert.IsAssignableFrom<IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>>(guardResults[1]);
        Assert.Contains(compacted, message => message.Text.Contains("<conversation_summary>"));
        Assert.Equal(1, compacted.Count(message => message.Role == Microsoft.Extensions.AI.ChatRole.User));

        Assert.Contains(session.Snapshot.Messages, message => message.Text.Contains("已压缩上下文"));
        // 工具循环中途压缩同样要留下摘要气泡
        Assert.Contains(session.Snapshot.Messages, message => message.Kind == ChatMessageKinds.Summary);
    }

    [Fact]
    public async Task TurnGuardRepeatsCompactionWithinTheSameTurn()
    {
        // 修复目标：一轮对话内上下文反复超窗时应当能反复压缩，而不是只压一次、要等下一轮对话。
        // 做法：压缩切分不再只落在用户轮上——只剩当前这一轮且它自身超预算时，
        // 保留本轮提问 + 最近一段工具往返，把中间较早的工具调用/结果折进摘要，于是本轮内还能继续压缩。
        _settings.DefaultContextWindowTokens = 64 * 1024; // 触发线约 48.3K、保留预算约 6.5K

        var llm = new MultiRoundFakeLlm();
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        // 第 1 回合：建立一条更早的历史（响应回报 1K，水位不触发）
        await session.SendAsync(new string('a', 40_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // 第 2 回合：多轮工具循环，每轮都回报 90K（远超触发线），并让工具结果逐步把本轮撑大
        await session.SendAsync("问题二", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // 同一轮里守卫被问了很多次，且发生了不止一次压缩（修复前只会压一次，其余都因「无可压缩」而放弃）
        Assert.True(llm.GuardCompacted.Count >= 3, $"本轮应多次询问守卫，实际 {llm.GuardCompacted.Count} 次");
        var compactedTimes = llm.GuardCompacted.Count(compacted => compacted);
        Assert.True(compactedTimes >= 2, $"同一轮内应发生多次压缩，实际 {compactedTimes} 次");
        Assert.True(llm.GuardCompacted[0], "第一次守卫：水位超线且有更早的历史可折叠，应触发压缩");

        // 每次压缩都会留下一条「已压缩上下文」提示与一条摘要气泡
        Assert.Equal(compactedTimes,
            session.Snapshot.Messages.Count(message => message.Text.Contains("已压缩上下文")));
        Assert.Equal(compactedTimes,
            session.Snapshot.Messages.Count(message => message.Kind == ChatMessageKinds.Summary));

        // 且不是靠水位变小才停：结束时上报的输入量仍在触发线之上
        var usage = session.Snapshot.ContextUsage;
        Assert.NotNull(usage);
        Assert.True((usage!.InputTokens ?? 0) >= usage.TriggerTokens,
            $"结束时上报输入 {usage.InputTokens} 不应低于触发线 {usage.TriggerTokens}（否则就变成“水位不足”而非“无可压缩”）");
    }

    [Fact]
    public async Task CompactCommandCompactsIdleSession()
    {
        // 窗口 64K → 保留预算约 6.5K token
        _settings.DefaultContextWindowTokens = 64 * 1024;
        var histories = new List<IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>>();
        var summarized = new List<IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>>();
        async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> history)
        {
            histories.Add(history);
            await Task.Yield();
            yield return new LlmTextDelta("回复");
        }

        var llm = new FakeLlm(
            (_, history, _) => StreamAsync(history),
            summary: "要点摘要",
            onSummarize: summarized.Add);
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        // 两轮合计约 40K token：不到自动触发线，但已超过保留预算
        await session.SendAsync(new string('a', 160_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await session.SendAsync("问题2", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var result = await SlashCommands.ExecuteAsync(session, "/compact");
        Assert.True(result.Success);
        Assert.Contains("已压缩上下文", result.Message);

        // 摘要正文落进一条 summary 气泡：命令路径由 SlashCommands 自己提示结果，这条只放摘要
        var summaryBubble = Assert.Single(
            session.Snapshot.Messages, message => message.Kind == ChatMessageKinds.Summary);
        Assert.Equal("要点摘要", summaryBubble.Text);
        Assert.True(summaryBubble.Expanded);

        // 摘要请求携带的是完整历史（2 问 2 答），而不是被丢弃的那部分
        var summaryInput = Assert.Single(summarized);
        Assert.Equal(4, summaryInput.Count);
        // 压缩这次请求的开销计入会话用量（之前是隐形的）
        Assert.Equal(100, session.Snapshot.Usage?.InputTokens);
        Assert.Equal(20, session.Snapshot.Usage?.OutputTokens);

        // 压缩后的下一轮请求里应带上摘要，且只保留预算内的那一轮原文（问题2）
        await session.SendAsync("问题3", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var last = histories[^1];
        Assert.Contains(last, message => message.Text.Contains("要点摘要"));
        Assert.Equal(2, last.Count(message => message.Role == Microsoft.Extensions.AI.ChatRole.User));
    }

    [Fact]
    public async Task PublishesContextUsageAfterResponse()
    {
        async IAsyncEnumerable<LlmStreamEvent> StreamAsync()
        {
            await Task.Yield();
            yield return new LlmTextDelta("回复");
            yield return new LlmUsageEvent(1_234, 10, 0, LastInputTokens: 1_234);
        }

        var llm = new FakeLlm((_, _, _) => StreamAsync());
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        var published = new List<ChatContextUsageState?>();
        session.OpsProduced += batch =>
        {
            foreach (var op in batch.Ops)
                if (op is ChatOpContextUsage usage) published.Add(usage.ContextUsage);
        };

        await session.SendAsync("第一问", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // 请求前不估算、不推送；只在响应报告实际输入量后推一次
        var state = Assert.IsType<ChatContextUsageState>(Assert.Single(published));
        Assert.Equal(1_234, state.InputTokens);
        Assert.Equal(_settings.DefaultContextWindowTokens, state.WindowTokens);
        // 触发线由后端统一给出，界面直接比它，不再自己算 90%
        Assert.Equal(ContextCompaction.TriggerTokens(state.WindowTokens), state.TriggerTokens);

        // 快照同样带上上下文占用，页面刷新后底部水位条不会丢
        Assert.Equal(state, session.Snapshot.ContextUsage);
    }

    [Fact]
    public async Task ContextUsageTriggerTokensFollowConfiguredPercent()
    {
        // 触发水位改成 50%：水位线下移，由后端统一按配置算出并下发给界面
        _settings.ContextCompactionTriggerPercent = 50;

        async IAsyncEnumerable<LlmStreamEvent> StreamAsync()
        {
            await Task.Yield();
            yield return new LlmTextDelta("回复");
            yield return new LlmUsageEvent(1_234, 10, 0, LastInputTokens: 1_234);
        }

        var llm = new FakeLlm((_, _, _) => StreamAsync());
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        var published = new List<ChatContextUsageState?>();
        session.OpsProduced += batch =>
        {
            foreach (var op in batch.Ops)
                if (op is ChatOpContextUsage usage) published.Add(usage.ContextUsage);
        };

        await session.SendAsync("第一问", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var state = Assert.IsType<ChatContextUsageState>(Assert.Single(published));
        Assert.Equal(
            ContextCompaction.TriggerTokens(state.WindowTokens, 0.5, counted: true),
            state.TriggerTokens);
    }

    [Fact]
    public async Task ReasoningInsertCarriesBeforeIdForPagedHistory()
    {
        async IAsyncEnumerable<LlmStreamEvent> StreamAsync()
        {
            await Task.Yield();
            yield return new LlmReasoningDelta("先想一想");
            yield return new LlmTextDelta("回复");
        }

        var llm = new FakeLlm((_, _, _) => StreamAsync());
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        var inserts = new List<ChatOpMessageInsert>();
        session.OpsProduced += batch =>
        {
            foreach (var op in batch.Ops)
                if (op is ChatOpMessageInsert insert) inserts.Add(insert);
        };

        await session.SendAsync("问题", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var insert = Assert.Single(inserts);
        Assert.Equal(ChatMessageKinds.Reasoning, insert.Msg.Kind);
        // 思考气泡插在回复占位气泡之前：历史分页后前端用 beforeId 定位，不依赖宿主绝对下标
        var reply = Assert.Single(session.Snapshot.Messages,
            message => message.Kind == ChatMessageKinds.Assistant && message.Id != insert.Msg.Id);
        Assert.Equal(reply.Id, insert.BeforeId);
    }

    [Fact]
    public async Task UsesServerUsageForContextWatermark()
    {
        async IAsyncEnumerable<LlmStreamEvent> StreamAsync()
        {
            await Task.Yield();
            yield return new LlmTextDelta("回复");
            // 服务端报告的实际输入只有 1K：与请求正文的体量无关
            yield return new LlmUsageEvent(1_000, 10, 0, LastInputTokens: 1_000);
        }

        var llm = new FakeLlm((_, _, _) => StreamAsync());
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        var published = new List<ChatContextUsageState?>();
        session.OpsProduced += batch =>
        {
            foreach (var op in batch.Ops)
                if (op is ChatOpContextUsage usage) published.Add(usage.ContextUsage);
        };

        // 第二轮请求正文约 100K token，远超窗口触发线；但还没有任何实际用量可供判断
        await session.SendAsync("第一问", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await session.SendAsync(new string('a', 400_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // 请求前不做估算：不会因为正文超长触发压缩，水位始终是服务端报告的实际值
        Assert.DoesNotContain(session.Snapshot.Messages, message => message.Kind == ChatMessageKinds.Summary);
        Assert.Equal(2, published.Count);
        Assert.Equal(1_000, Assert.IsType<ChatContextUsageState>(published[^1]).InputTokens);
    }

    [Fact]
    public async Task RestoresContextUsageFromDiskAfterRestart()
    {
        async IAsyncEnumerable<LlmStreamEvent> StreamAsync()
        {
            await Task.Yield();
            yield return new LlmTextDelta("回复");
            yield return new LlmUsageEvent(212_000, 10, 0, LastInputTokens: 212_000);
        }

        var llm = new FakeLlm((_, _, _) => StreamAsync());
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync("第一问", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(212_000, session.Snapshot.ContextUsage!.InputTokens);

        var id = session.Id;
        await manager.DisposeAsync();
        _manager = null!;

        // 重启后从 state.json 恢复水位，底部水位条不再退回 —
        var reloaded = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var opened = await reloaded.OpenAsync(id, CancellationToken.None);
            Assert.Equal(212_000, opened.Snapshot.ContextUsage?.InputTokens);
        }
        finally
        {
            await reloaded.DisposeAsync();
        }
    }

    [Fact]
    public async Task RestoresContextPartsFromDiskAfterRestart()
    {
        async IAsyncEnumerable<LlmStreamEvent> StreamAsync()
        {
            await Task.Yield();
            yield return new LlmTextDelta("回复");
            yield return new LlmUsageEvent(1_000, 10, 0, LastInputTokens: 1_000);
        }

        var llm = new FakeLlm((_, _, _) => StreamAsync());
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        // 模拟请求组装：服务层把这一版请求的分项估算交给会话，响应回来后再按实测值校准
        ((IChatSession)session).OnPromptComposed(
        [
            new PromptPart(ContextPartKinds.System, 800, [new PromptPartItem("人设", null, 800)]),
            new PromptPart(ContextPartKinds.Chat, 200, [new PromptPartItem("对话历史", null, 200)]),
        ], 1_000);

        await session.SendAsync("第一问", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var before = session.Snapshot.ContextUsage;
        Assert.NotNull(before);
        Assert.True(before!.Counted);
        Assert.NotNull(before.Parts);

        var id = session.Id;
        await manager.DisposeAsync();
        _manager = null!;

        // 重启后「上下文构成」仍在：分项与实测值同源，一起从 state.json 恢复
        var reloaded = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var opened = await reloaded.OpenAsync(id, CancellationToken.None);
            var usage = opened.Snapshot.ContextUsage;
            Assert.NotNull(usage);
            Assert.True(usage!.Counted);
            Assert.NotNull(usage.Parts);
            Assert.Equal(
                before.Parts!.Select(part => (part.Kind, part.Tokens)),
                usage.Parts!.Select(part => (part.Kind, part.Tokens)));
            Assert.Equal(
                before.Parts.SelectMany(part => part.Items).Select(item => item.Name),
                usage.Parts.SelectMany(part => part.Items).Select(item => item.Name));
        }
        finally
        {
            await reloaded.DisposeAsync();
        }
    }

    [Fact]
    public async Task CompactRejectsWhileGenerating()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<LlmStreamEvent> Slow([EnumeratorCancellation] CancellationToken ct)
        {
            await release.Task.WaitAsync(ct);
            yield return new LlmTextDelta("完成");
        }

        var llm = new FakeLlm((_, _, ct) => Slow(ct));
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync("问", null, CancellationToken.None);
        var outcome = await session.CompactAsync();

        Assert.Equal(CompactionStatus.Failed, outcome.Status);
        Assert.Contains("正在生成回复", outcome.Message);

        release.SetResult();
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task CompactCanBeStoppedBySlashStop()
    {
        // 窗口 64K → 保留预算约 6.5K：第一轮 40K token 已超预算，压缩才有东西可摘要
        _settings.DefaultContextWindowTokens = 64 * 1024;
        // 摘要挂在 await 上：先让压缩真正开始，再用 /stop 打断
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var llm = new FakeLlm(
            (_, _, _) => Streams(new LlmTextDelta("回复")),
            summary: "要点摘要",
            summarizeDelay: async ct => await release.Task.WaitAsync(ct));
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync(new string('a', 160_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await session.SendAsync("问题2", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var compacting = session.CompactAsync();
        await WaitForAsync(() => session.Compacting ? session : null);

        // 压缩期间没有活动 turn，/stop 仍然要能中断（不能回「当前没有正在生成的回复」）
        var stop = await SlashCommands.ExecuteAsync(session, "/stop");
        Assert.Contains("已请求停止压缩上下文", stop.Message);

        var outcome = await compacting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(CompactionStatus.Cancelled, outcome.Status);
        release.TrySetResult();

        // 取消后历史保持原样：下一轮请求里没有摘要
        IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>? next = null;
        var followUp = new FakeLlm((_, history, _) =>
        {
            next = history;
            return Streams(new LlmTextDelta("好"));
        });
        var manager2 = CreateManager(followUp);
        var session2 = await manager2.OpenAsync(session.Id, CancellationToken.None);
        await session2.SendAsync("问", null, CancellationToken.None);
        await session2.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(next!, message => message.Text.Contains("<conversation_summary>"));
    }

    [Fact]
    public async Task RestoresCompactionSummaryAfterRestart()
    {
        _settings.DefaultContextWindowTokens = 64 * 1024;
        var llm = new FakeLlm((_, _, _) => Streams(new LlmTextDelta("回复")), summary: "重启后要挂回的摘要");
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync(new string('a', 160_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await session.SendAsync("问题2", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var result = await SlashCommands.ExecuteAsync(session, "/compact");
        Assert.True(result.Success);
        var id = session.Id;

        // 重启：同一个 store 新建管理器，摘要应从 summary.md 挂回请求历史开头
        var summaryFile = Path.Combine(_store.SessionDirectory(id), "summary.md");
        Assert.Equal("重启后要挂回的摘要", File.ReadAllText(summaryFile));
        IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>? next = null;
        var manager2 = CreateManager(new FakeLlm((_, history, _) =>
        {
            next = history;
            return Streams(new LlmTextDelta("好"));
        }));
        var reopened = await manager2.OpenAsync(id, CancellationToken.None);
        await reopened.SendAsync("重启后的提问", null, CancellationToken.None);
        await reopened.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(next!, message => message.Text.Contains("<conversation_summary>"));
        Assert.Contains(next!, message => message.Text.Contains("重启后要挂回的摘要"));
    }

    [Fact]
    public async Task KeepsAllTurnsWithoutCountTrimming()
    {
        // 不再按轮数自动裁剪：兜底低水位设得很小也照样一轮不丢（旧逻辑超过高水位会一次性裁到它）
        _settings.HistoryKeepTurns = 3;

        var histories = new List<IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>>();
        var llm = new FakeLlm((_, history, _) =>
        {
            histories.Add(history);
            return Streams(new LlmTextDelta("回复"));
        });
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        for (var i = 1; i <= 55; i++)
        {
            await session.SendAsync($"问题{i}", null, CancellationToken.None);
            await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        var last = histories[^1];
        Assert.Equal(55, last.Count(message => message.Role == Microsoft.Extensions.AI.ChatRole.User));
        Assert.Contains(last, message => message.Text.Contains("问题1"));
        // 没有触发压缩，也就没有丢弃提示
        Assert.DoesNotContain(session.Snapshot.Messages, message => message.Text.Contains("按轮数丢弃"));
    }

    [Fact]
    public async Task CompactionFailureDropKeepsTheExistingSummary()
    {
        // 压缩失败时的按轮数丢弃会把承载摘要的首条用户消息一起删掉，
        // 必须按 summary.md 重新挂回，否则摘要只存在于磁盘、当前请求里反而丢了。
        _settings.DefaultContextWindowTokens = 64 * 1024;
        _settings.HistoryKeepTurns = 1;

        var histories = new List<IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>>();
        var summarizeCalls = 0;
        var llm = new FakeLlm(
            (_, history, _) =>
            {
                histories.Add(history);
                return Streams(new LlmTextDelta("回复"));
            },
            actualInput: (_, history) => TokenEstimator.EstimateMessages(history) + 10_000,
            summary: "首次压缩的摘要",
            onSummarize: _ =>
            {
                // 第一次压缩成功，之后每次都失败：走「按轮数丢弃」的兜底
                if (++summarizeCalls > 1) throw new InvalidOperationException("摘要服务不可用");
            });
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        // 每轮 50K token + 开销：第一轮响应后水位过触发线，第二轮请求前压缩成功（只留最后一轮）；
        // 压缩后请求的实际输入仍然过线，所以第三轮请求前会再次压缩并失败
        await session.SendAsync(new string('a', 200_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await session.SendAsync(new string('b', 200_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, summarizeCalls);

        // 第三轮同样超窗：这次压缩失败 → 按轮数丢弃到最近 1 轮，摘要必须重新挂回请求开头
        await session.SendAsync(new string('c', 200_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, summarizeCalls);
        var last = histories[^1];
        Assert.Contains(last, message => message.Text.Contains("<conversation_summary>"));
        Assert.Contains(last, message => message.Text.Contains("首次压缩的摘要"));
        Assert.Equal(1, last.Count(message => message.Role == Microsoft.Extensions.AI.ChatRole.User));
        Assert.Contains(session.Snapshot.Messages, message => message.Text.Contains("按轮数丢弃"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UserRequestTextCarriesOnlyOptionalCurrentTime(bool timeAwareness)
    {
        _settings.TimeAwarenessEnabled = timeAwareness;
        IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>? captured = null;
        var llm = new FakeLlm((_, history, _) =>
        {
            captured = history;
            return Streams(new LlmTextDelta("好"));
        });
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync("在吗", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var user = Assert.Single(captured!, message => message.Role == Microsoft.Extensions.AI.ChatRole.User);
        if (timeAwareness)
        {
            Assert.StartsWith("在吗", user.Text);
            Assert.Contains("<system_reminder>", user.Text);
            Assert.Contains("当前时间", user.Text);
        }
        else
        {
            Assert.Equal("在吗", user.Text);
        }

        // 旧对话不再自动注入：请求里只有可能的时间信息，没有「相关回忆」块
        Assert.DoesNotContain("相关回忆", user.Text);
        Assert.DoesNotContain("以下是与本轮提问相关的旧对话", user.Text);
    }

    [Fact]
    public async Task SystemNoticeKeepsRawTextForExpansion()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("收到"))));
        var session = manager.ActiveSession!;
        const string prompt = "<scheduled_task name=\"日报\">\n整理今天的日报\n</scheduled_task>";
        const string display = "⏰ 定时任务「日报」：整理今天的日报";

        await session.EnqueueSystemTurnAsync(prompt, display, isPlatformNotice: true);
        var notice = await WaitForAsync(() =>
            session.Snapshot.Messages.FirstOrDefault(message => message.Kind == ChatMessageKinds.Notice));
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(display, notice.Text);
        Assert.Equal(prompt, notice.RawText);

        // 重新打开会话后，摘要与原始文本都要恢复
        var id = session.Id;
        await manager.DisposeAsync();
        _manager = null!;

        var reloaded = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var opened = await reloaded.OpenAsync(id, CancellationToken.None);
            var restored = opened.Snapshot.Messages.First(message => message.Kind == ChatMessageKinds.Notice);
            Assert.Equal(display, restored.Text);
            Assert.Equal(prompt, restored.RawText);

            // 只有提醒气泡带原文：普通用户/助手消息不下发重复的原始文本
            Assert.All(opened.Snapshot.Messages.Where(message => message.Kind != ChatMessageKinds.Notice),
                message => Assert.Null(message.RawText));
        }
        finally
        {
            await reloaded.DisposeAsync();
        }
    }

    [Fact]
    public async Task CloseUnloadsIdleSessionAndReopensFromDisk()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("好"))));
        var first = manager.ActiveSession!;
        await first.SendAsync("第一句", null, CancellationToken.None);
        await first.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var second = await manager.CreateAsync(null, CancellationToken.None);
        await manager.OpenAsync(second.Id, CancellationToken.None);

        // 活动会话不能关闭
        await Assert.ThrowsAsync<ChatSessionException>(() =>
            manager.CloseAsync(second.Id, CancellationToken.None));

        await manager.CloseAsync(first.Id, CancellationToken.None);
        Assert.DoesNotContain(manager.OpenSessions, session => session.Id == first.Id);

        // 卸载只释放内存，历史仍从磁盘恢复
        var reopened = await manager.OpenAsync(first.Id, CancellationToken.None);
        Assert.Contains(reopened.Snapshot.Messages, message => message.Text == "第一句");
    }

    [Fact]
    public async Task PluginUiSubmitResolvesToolAndRemovesCard()
    {
        var llm = new FakeLlm((_, _, ct) => UiStreamAsync(ct));
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        async IAsyncEnumerable<LlmStreamEvent> UiStreamAsync([EnumeratorCancellation] CancellationToken ct)
        {
            var view = PluginUi.View("确认", PluginUi.Stack(PluginUi.Button("allow", "允许")));
            var result = await _pluginUi.ShowAsync("demo", view, ct);
            await Task.Yield();
            yield return new LlmTextDelta(result?.ActionId == "allow" ? "已允许" : "已拒绝");
        }

        await session.SendAsync("问一下", null, CancellationToken.None);
        var card = await WaitForAsync(() =>
            session.Snapshot.Messages.FirstOrDefault(message => message.Kind == ChatMessageKinds.PluginUi));
        Assert.Equal("demo", card.PluginUi!.PluginId);

        await session.SubmitPluginUiAsync(card.PluginUi.UiId, "allow", null);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.DoesNotContain(session.Snapshot.Messages, message => message.Id == card.Id);
        Assert.Equal("已允许", session.Snapshot.Messages.Last().Text);
    }

    [Fact]
    public async Task ComposerPanelSlotUiIsRenderedAsPluginUiMessageAndResolved()
    {
        var llm = new FakeLlm((_, _, ct) => PanelStreamAsync(ct));
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        async IAsyncEnumerable<LlmStreamEvent> PanelStreamAsync([EnumeratorCancellation] CancellationToken ct)
        {
            var view = PluginUi.View("需要你的确认", PluginUi.Button("B", "选项 B"))
                with { Slot = PluginUiSlots.ComposerPanel };
            var result = await _pluginUi.ShowAsync("ask-user", view, ct);
            await Task.Yield();
            yield return new LlmTextDelta(result?.ActionId ?? "未回答");
        }

        await session.SendAsync("问个问题", null, CancellationToken.None);
        var panel = await WaitForAsync(() =>
            session.Snapshot.Messages.FirstOrDefault(message => message.Kind == ChatMessageKinds.PluginUi));
        Assert.Equal(PluginUiSlots.ComposerPanel, panel.PluginUi!.View.Slot);
        Assert.True(session.IsWaitingForUser);

        await session.SubmitPluginUiAsync(panel.PluginUi.UiId, "B", null);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(session.IsWaitingForUser);
        Assert.DoesNotContain(session.Snapshot.Messages, message => message.Id == panel.Id);
        Assert.Equal("B", session.Snapshot.Messages.Last().Text);
    }

    [Fact]
    public async Task UnregisteredSessionDoesNotCancelSharedPluginUi()
    {
        var llm = new FakeLlm((_, _, ct) => UiStreamAsync(ct));
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        // 模拟并发打开同一 id 时在管理器锁外构造、但最终未被采用的实例
        var duplicate = _factory.Create(
            new SessionRecord(session.Id, session.Title, null, DateTimeOffset.Now, DateTimeOffset.Now,
                0, null, _settings.ChatModelKey),
            _store);
        var resolvedWhenUiSeesIt = true;
        _pluginUi.UiRequested += request =>
        {
            resolvedWhenUiSeesIt = request.IsResolved;
            request.Submit(new PluginUiResult("ok", new Dictionary<string, string>()));
        };

        async IAsyncEnumerable<LlmStreamEvent> UiStreamAsync([EnumeratorCancellation] CancellationToken ct)
        {
            var view = PluginUi.View("确认", PluginUi.Button("ok", "确定"))
                with { Slot = PluginUiSlots.ComposerPanel };
            var result = await _pluginUi.ShowAsync("demo", view, ct);
            await Task.Yield();
            yield return new LlmTextDelta(result?.ActionId ?? "未回答");
        }

        try
        {
            await session.SendAsync("问个问题", null, CancellationToken.None);
            await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(resolvedWhenUiSeesIt);
            Assert.Equal("ok", session.Snapshot.Messages.Last().Text);
        }
        finally
        {
            await duplicate.DisposeAsync();
        }
    }

    [Fact]
    public async Task StopCancelsTurnAndKeepsPartialText()
    {
        var llm = new FakeLlm((_, _, ct) => SlowStreamAsync(ct));
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        async IAsyncEnumerable<LlmStreamEvent> SlowStreamAsync([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new LlmTextDelta("一半");
            await Task.Delay(Timeout.Infinite, ct);
            yield return new LlmTextDelta("不会到达");
        }

        await session.SendAsync("慢慢说", null, CancellationToken.None);
        await WaitForAsync(() =>
            session.Snapshot.Messages.LastOrDefault(message => message.Text == "一半"));
        await session.StopAsync();
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(session.Snapshot.Generating);
        Assert.Equal("一半", session.Snapshot.Messages.Last().Text);
    }

    [Fact]
    public async Task ToolEventsProduceToolBubble()
    {
        var llm = new FakeLlm((_, _, _) => Streams(
            new LlmToolCallStartedEvent("call-1", "read_file", "{\"path\":\"a.txt\"}"),
            new LlmToolCallEvent("call-1", "read_file", "{\"path\":\"a.txt\"}", "内容"),
            new LlmTextDelta("读完了")));
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync("读文件", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var messages = session.Snapshot.Messages;
        var tool = messages.Single(message => message.Kind == ChatMessageKinds.Tool);
        Assert.Equal("read_file", tool.Tool!.Name);
        Assert.Contains("内容", tool.Tool.Result);
        Assert.Equal("读取 · a.txt", tool.Tool.Label);
        Assert.Equal("读完了", messages.Last().Text);
    }

    [Fact]
    public async Task ToolLabelIsPersistedAndRestored()
    {
        var llm = new FakeLlm((_, _, _) => Streams(
            new LlmToolCallStartedEvent("call-1", "pwsh", "{\"command\":\"npm test\"}"),
            new LlmToolCallEvent("call-1", "pwsh", "{\"command\":\"npm test\"}", "ok"),
            new LlmTextDelta("完成")));
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync("跑测试", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var tool = session.Snapshot.Messages.First(message => message.Kind == ChatMessageKinds.Tool);
        Assert.Equal("运行命令 · npm test", tool.Tool!.Label);

        var id = session.Id;
        await manager.DisposeAsync();
        _manager = null!;

        var reloaded = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var opened = await reloaded.OpenAsync(id, CancellationToken.None);
            var restored = opened.Snapshot.Messages.First(message => message.Kind == ChatMessageKinds.Tool);
            Assert.Equal("运行命令 · npm test", restored.Tool!.Label);
        }
        finally
        {
            await reloaded.DisposeAsync();
        }
    }

    [Fact]
    public async Task FileEditDiffsAreAttachedToToolBubbleAndRestored()
    {
        var diff = new ChatFileDiffState("a.txt", 1, 1, false,
        [
            new ChatDiffHunkState(1, 1, 1, 1,
            [
                new ChatDiffLineState("del", "old"),
                new ChatDiffLineState("add", "new"),
            ]),
        ]);
        var llm = new FakeLlm((_, _, _) => DiffStreamAsync());
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;
        string? sessionDirectory = null;

        async IAsyncEnumerable<LlmStreamEvent> DiffStreamAsync()
        {
            yield return new LlmToolCallStartedEvent("call-1", "edit_file", "{\"path\":\"a.txt\"}");
            sessionDirectory = ToolInvocationContext.SessionDirectory;
            yield return new LlmToolCallEvent("call-1", "edit_file", "{\"path\":\"a.txt\"}", "已编辑",
                Diffs: [diff]);
            yield return new LlmTextDelta("完成");
        }

        await session.SendAsync("改文件", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(_store.SessionDirectory(session.Id), sessionDirectory);
        var tool = session.Snapshot.Messages.First(message => message.Kind == ChatMessageKinds.Tool);
        var attached = Assert.Single(tool.Tool!.Diffs!);
        Assert.Equal("a.txt", attached.Path);
        Assert.Equal(1, attached.Added);
        Assert.Equal(1, attached.Removed);
        var hunk = Assert.Single(attached.Hunks);
        Assert.Equal(("del", "old"), (hunk.Lines[0].Kind, hunk.Lines[0].Text));

        var id = session.Id;
        var conversation = await File.ReadAllTextAsync(_store.ConversationPath(id));
        Assert.DoesNotContain("\"Hunks\"", conversation);
        Assert.Contains("\"DiffFile\"", conversation);
        var diffFile = Assert.Single(Directory.GetFiles(
            Path.Combine(_store.SessionDirectory(id), "diffs"), "*.json"));
        Assert.Contains("\"Lines\"", await File.ReadAllTextAsync(diffFile));
        await manager.DisposeAsync();
        _manager = null!;

        var reloaded = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var opened = await reloaded.OpenAsync(id, CancellationToken.None);
            var restored = opened.Snapshot.Messages.First(message => message.Kind == ChatMessageKinds.Tool);
            var restoredDiff = Assert.Single(restored.Tool!.Diffs!);
            Assert.Equal("a.txt", restoredDiff.Path);
            Assert.Equal(("add", "new"), (restoredDiff.Hunks[0].Lines[1].Kind, restoredDiff.Hunks[0].Lines[1].Text));
        }
        finally
        {
            await reloaded.DisposeAsync();
        }
    }

    [Fact]
    public async Task ShownFileBubbleIsRestoredAfterRestart()
    {
        var file = Path.Combine(_root, "notes.md");
        await File.WriteAllTextAsync(file, "hello");
        var args = $"{{\"path\":{JsonSerializer.Serialize(file)},\"displayName\":\"笔记\"}}";

        var llm = new FakeLlm((_, _, _) => StreamAsync());
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        async IAsyncEnumerable<LlmStreamEvent> StreamAsync()
        {
            yield return new LlmToolCallStartedEvent("call-1", "show_file", args);
            _files.Show(new ChatFileDisplay(file, "笔记", false));
            yield return new LlmToolCallEvent("call-1", "show_file", args, "已在对话窗口展示文件「笔记」。");
            yield return new LlmTextDelta("完成");
        }

        await session.SendAsync("看看笔记", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var shown = session.Snapshot.Messages.First(message => message.Kind == ChatMessageKinds.Attachment);
        Assert.Equal(("笔记", file), (shown.Attachment!.Name, shown.Attachment.Path));

        var id = session.Id;
        await manager.DisposeAsync();
        _manager = null!;

        var reloaded = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var opened = await reloaded.OpenAsync(id, CancellationToken.None);
            var restored = opened.Snapshot.Messages.First(message => message.Kind == ChatMessageKinds.Attachment);
            Assert.Equal(("笔记", file, false), (restored.Attachment!.Name, restored.Attachment.Path,
                restored.Attachment.IsImage));
            Assert.Equal(5L, restored.Attachment.Size);
        }
        finally
        {
            await reloaded.DisposeAsync();
        }
    }

    [Fact]
    public async Task ManagerCreatesRenamesSearchesAndDeletesWithRecycleBin()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));

        // 先发一条消息，得到一个已落盘的会话（全新目录里只有一个内存草稿）
        var firstDraft = manager.ActiveSession!;
        await firstDraft.SendAsync("旧会话第一条", null, CancellationToken.None);
        await firstDraft.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var first = Assert.Single(manager.Sessions);
        Assert.Equal("旧会话第一条", first.Title);

        // 新建只是内存草稿：不进列表、不建目录
        var created = await manager.CreateAsync(null, CancellationToken.None);
        Assert.DoesNotContain(manager.Sessions, record => record.Id == created.Id);
        Assert.False(Directory.Exists(_store.SessionDirectory(created.Id)));

        // 发出第一条消息才落盘并进入列表
        var draft = manager.ActiveSession!;
        await draft.SendAsync("第一条消息", null, CancellationToken.None);
        await draft.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(manager.Sessions, record => record.Id == created.Id);
        Assert.True(Directory.Exists(_store.SessionDirectory(created.Id)));

        await manager.RenameAsync(created.Id, "改过的标题", CancellationToken.None);
        var search = await manager.SearchAsync("改过", CancellationToken.None);
        Assert.Contains(search, record => record.Id == created.Id);

        var payload = await manager.DeleteAsync(created.Id, CancellationToken.None);
        Assert.DoesNotContain(payload.Sessions, record => record.Id == created.Id);
        Assert.Equal(first.Id, payload.ActiveId);
        Assert.True(Directory.Exists(_store.TrashDirectory));

        var opened = await manager.OpenAsync(first.Id, CancellationToken.None);
        Assert.Equal(2, opened.Snapshot.Messages.Count);
    }

    [Fact]
    public async Task AuxiliaryModelGeneratesSessionTitleAfterFirstTurn()
    {
        // 配置辅助模型并开启标题生成：首轮结束后由辅助模型（FakeLlm.SummarizeAsync）补一个标题
        _settings.AuxiliaryModelKeys = [_settings.ChatModels[0].Key];
        _settings.TitleGenerationEnabled = true;
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("好的"))));
        var session = manager.ActiveSession!;

        await session.SendAsync("帮我写个抓网页的脚本", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(session.TitleTask);
        await session.TitleTask!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("已压缩的对话摘要", session.Title);
    }

    [Fact]
    public async Task AuxiliaryModelsFallBackToNextWhenFirstTitleModelUnavailable()
    {
        _settings.ChatProviders[0].Models.Add(new ChatProviderModel { ModelId = "aux1", IsActive = true });
        _settings.ChatProviders[0].Models.Add(new ChatProviderModel { ModelId = "aux2", IsActive = true });
        _settings.RebuildChatModels();
        _settings.AuxiliaryModelKeys =
            [ChatModelConfig.KeyOf("p", "aux1"), ChatModelConfig.KeyOf("p", "aux2")];
        _settings.TitleGenerationEnabled = true;
        var attempted = new List<string>();
        var llm = new FakeLlm(
            (_, _, _) => Streams(new LlmTextDelta("好的")),
            summarize: (model, _) =>
            {
                attempted.Add(model.ModelId);
                return model.ModelId == "aux1" ? FailingTitle() : TitleText("第二个标题");
            });

        async IAsyncEnumerable<LlmStreamEvent> FailingTitle()
        {
            await Task.Yield();
            if (DateTime.UtcNow.Year > 2000) throw new InvalidOperationException("aux1 down");
            yield return new LlmTextDelta("unreachable");
        }

        async IAsyncEnumerable<LlmStreamEvent> TitleText(string text)
        {
            await Task.Yield();
            yield return new LlmTextDelta(text);
        }

        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;
        await session.SendAsync("帮我写个抓网页的脚本", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(session.TitleTask);
        await session.TitleTask!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { "aux1", "aux2" }, attempted);
        Assert.Equal("第二个标题", session.Title);
    }

    [Fact]
    public async Task MainModelFailureDoesNotFallBackToAuxiliaryModel()
    {
        // 辅助模型只服务标题生成等辅助用途：主模型请求失败时不能改用辅助模型
        _settings.ChatProviders[0].Models.Add(new ChatProviderModel { ModelId = "aux", IsActive = true });
        _settings.RebuildChatModels();
        _settings.AuxiliaryModelKeys = [ChatModelConfig.KeyOf("p", "aux")];
        _settings.TitleGenerationEnabled = true;
        var attempted = new List<string>();
        var llm = new FakeLlm((model, _, _) =>
        {
            attempted.Add(model.ModelId);
            return FailingMain();
        });

        async IAsyncEnumerable<LlmStreamEvent> FailingMain()
        {
            await Task.Yield();
            if (DateTime.UtcNow.Year > 2000) throw new InvalidOperationException("main down");
            yield return new LlmTextDelta("unreachable");
        }

        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;
        await session.SendAsync("主模型失败测试", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { "model" }, attempted);
        var last = session.Snapshot.Messages.Last(message => message.Kind == ChatMessageKinds.Assistant);
        Assert.Contains("请求失败", last.Text);
        Assert.Null(session.TitleTask);
    }

    [Fact]
    public async Task TitleGenerationRecordsUsageToSessionAndStatistics()
    {
        _settings.AuxiliaryModelKeys = [_settings.ChatModels[0].Key];
        _settings.TitleGenerationEnabled = true;
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("好的"))));
        var session = manager.ActiveSession!;

        await session.SendAsync("帮我写个抓网页的脚本", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(session.TitleTask);
        await session.TitleTask!.WaitAsync(TimeSpan.FromSeconds(5));

        // FakeLlm.SummarizeAsync 汇报 100 输入 / 20 输出：标题生成不能把它丢掉
        var usage = session.Snapshot.Usage;
        Assert.NotNull(usage);
        Assert.Equal(100, usage!.InputTokens);
        Assert.Equal(20, usage.OutputTokens);
        Assert.Equal(100, _statistics.InputTokens);
        Assert.Equal(20, _statistics.OutputTokens);
    }

    [Fact]
    public async Task DisposeCancelsPendingTitleGeneration()
    {
        _settings.AuxiliaryModelKeys = [_settings.ChatModels[0].Key];
        _settings.TitleGenerationEnabled = true;
        var summarizeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var llm = new FakeLlm(
            (_, _, _) => Streams(new LlmTextDelta("好的")),
            onSummarize: _ => summarizeStarted.TrySetResult(),
            summarizeDelay: ct => Task.Delay(Timeout.Infinite, ct));

        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;
        await session.SendAsync("帮我写个抓网页的脚本", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await summarizeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 标题请求还在等待模型响应时销毁会话：应立刻取消并结束，不能等到超时
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(session.TitleTask!.IsCompleted);
        Assert.Equal("帮我写个抓网页的脚本", session.Title);
    }

    [Fact]
    public async Task TitleGenerationKeepsDefaultWhenNoAuxiliaryModel()
    {
        // 未配置辅助模型：标题仍是首条消息的截断值，不触发额外的模型调用
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("好的"))));
        var session = manager.ActiveSession!;

        await session.SendAsync("旧会话第一条", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(session.TitleTask);
        Assert.Equal("旧会话第一条", session.Title);
    }

    [Fact]
    public async Task GeneratedTitleCannotOccupyReservedInboxTitle()
    {
        // 后台收件箱的标题即身份：辅助模型生成「平台消息」时不能占用，保留原截断标题
        _settings.AuxiliaryModelKeys = [_settings.ChatModels[0].Key];
        _settings.TitleGenerationEnabled = true;
        var manager = CreateManager(new FakeLlm(
            (_, _, _) => Streams(new LlmTextDelta("好的")), summary: "平台消息"));
        var session = manager.ActiveSession!;

        await session.SendAsync("平台相关的问题", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(session.TitleTask);
        await session.TitleTask!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("平台相关的问题", session.Title);
    }

    [Fact]
    public async Task ManualRenameDuringTurnIsNotOverwrittenByGeneratedTitle()
    {
        _settings.AuxiliaryModelKeys = [_settings.ChatModels[0].Key];
        _settings.TitleGenerationEnabled = true;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var summarizeCalls = 0;
        var llm = new FakeLlm(
            (_, _, _) => GatedStreamAsync(gate.Task),
            onSummarize: _ => Interlocked.Increment(ref summarizeCalls));

        async IAsyncEnumerable<LlmStreamEvent> GatedStreamAsync(Task wait)
        {
            await wait.ConfigureAwait(false);
            yield return new LlmTextDelta("好的");
        }

        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;
        await session.SendAsync("帮我写个抓网页的脚本", null, CancellationToken.None);

        // 首轮尚未结束时手动改名：本轮结束后不应再生成标题
        await manager.RenameAsync(session.Id, "手动标题", CancellationToken.None);
        gate.SetResult();
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(session.TitleTask);
        Assert.Equal("手动标题", session.Title);
        Assert.Equal(0, summarizeCalls);
    }

    [Fact]
    public async Task ManualRenameWhileTitleGeneratingIsNotOverwritten()
    {
        _settings.AuxiliaryModelKeys = [_settings.ChatModels[0].Key];
        _settings.TitleGenerationEnabled = true;
        var summarizeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var summarizeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var llm = new FakeLlm(
            (_, _, _) => Streams(new LlmTextDelta("好的")),
            onSummarize: _ => summarizeStarted.TrySetResult(),
            summarizeDelay: _ => summarizeGate.Task);

        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;
        await session.SendAsync("帮我写个抓网页的脚本", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await summarizeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 标题仍在生成时用户手动改名：生成完成后不得覆盖
        await manager.RenameAsync(session.Id, "手动标题", CancellationToken.None);
        summarizeGate.SetResult();
        Assert.NotNull(session.TitleTask);
        await session.TitleTask!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("手动标题", session.Title);
    }

    [Fact]
    public async Task ParentLinkLivesInChildMetaOnly()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));
        var parent = manager.ActiveSession!;
        await parent.SendAsync("父会话", null, CancellationToken.None);
        await parent.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var child = await manager.CreateChildAsync(parent.Id, "子代理", null, CancellationToken.None);

        // 父子关系是子会话自己 meta.json 的字段；state.json 只存上下文策略与水位，不再承载父 id
        var directory = _store.SessionDirectory(child.Id);
        var metaPath = Path.Combine(directory, ChatSessionStore.MetaFileName);
        Assert.True(File.Exists(metaPath));
        Assert.Contains(parent.Id, File.ReadAllText(metaPath));
        Assert.False(File.Exists(Path.Combine(directory, "state.json")));
        Assert.False(File.Exists(Path.Combine(_store.Root, "index.json")));

        // 直接扫描会话目录即可还原父子关系，不再依赖全局索引
        var record = Assert.Single(_store.LoadSessions(), item => item.Id == child.Id);
        Assert.Equal(parent.Id, record.ParentSessionId);
    }

    [Fact]
    public async Task RemovingWorkspaceHistoryKeepsSessionDirectoryAndReloadsSingleRecord()
    {
        var workspace = Path.GetFullPath(Path.Combine(_root, "ws-remove-history"));
        Directory.CreateDirectory(workspace);
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));
        var record = await manager.CreateAsync(workspace, CancellationToken.None);
        var session = manager.ActiveSession!;
        await session.SendAsync("留在原分组", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var directory = _store.SessionDirectory(record.Id, workspace);
        Assert.True(File.Exists(Path.Combine(directory, "meta.json")));

        // 输入区菜单只移除工作区历史：会话工作区归空，但目录、对话与 meta.json 仍留在原分组，
        // 不能在默认分组再建一个同名目录
        await session.DeleteWorkspaceAsync(workspace);
        Assert.True(File.Exists(Path.Combine(directory, "meta.json")));
        Assert.False(Directory.Exists(_store.SessionDirectory(record.Id)));

        await manager.DisposeAsync();
        _manager = null!;

        var reloaded = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var only = Assert.Single(reloaded.Sessions);
            Assert.Equal(record.Id, only.Id);
            Assert.Null(only.WorkspacePath);
            var opened = await reloaded.OpenAsync(record.Id, CancellationToken.None);
            Assert.Equal(2, opened.Snapshot.Messages.Count);
        }
        finally
        {
            await reloaded.DisposeAsync();
        }
    }

    [Fact]
    public async Task LegacyIndexAndStateParentAreUsedWhenMetaMissing()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));
        var parent = manager.ActiveSession!;
        await parent.SendAsync("父会话", null, CancellationToken.None);
        await parent.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var child = await manager.CreateChildAsync(parent.Id, "子代理", null, CancellationToken.None);

        await manager.DisposeAsync();
        _manager = null!;

        // 模拟旧版数据：删掉 meta.json，只留下 index.json（自定义标题、任务归属）与 state.json（旧版父 id）
        foreach (var meta in Directory.EnumerateFiles(SessionsRoot, ChatSessionStore.MetaFileName, SearchOption.AllDirectories))
            File.Delete(meta);
        var now = DateTimeOffset.Now;
        File.WriteAllText(Path.Combine(SessionsRoot, "index.json"), JsonSerializer.Serialize(new
        {
            activeSessionId = parent.Id,
            sessions = new[]
            {
                new
                {
                    id = parent.Id,
                    title = "手工改过的标题",
                    workspacePath = (string?)null,
                    createdAt = now,
                    updatedAt = now,
                    messageCount = 2,
                    lastUserText = "父会话",
                    modelKey = (string?)null,
                    parentSessionId = (string?)null,
                    scheduledTaskId = "task-legacy",
                },
            },
        }));
        File.WriteAllText(Path.Combine(_store.SessionDirectory(child.Id), "state.json"),
            "{\"parentSessionId\":\"" + parent.Id + "\"}");

        var records = _store.LoadSessions();
        var restoredParent = Assert.Single(records, item => item.Id == parent.Id);
        Assert.Equal("手工改过的标题", restoredParent.Title);
        Assert.Equal("task-legacy", restoredParent.ScheduledTaskId);
        var restoredChild = Assert.Single(records, item => item.Id == child.Id);
        Assert.Equal(parent.Id, restoredChild.ParentSessionId);
    }

    [Fact]
    public async Task OpeningParentSessionDoesNotTouchChildFiles()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));
        var parent = manager.ActiveSession!;
        await parent.SendAsync("父会话", null, CancellationToken.None);
        await parent.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var child = await manager.CreateChildAsync(parent.Id, "子代理", null, CancellationToken.None);

        var directory = _store.SessionDirectory(child.Id);
        var metaPath = Path.Combine(directory, ChatSessionStore.MetaFileName);
        var statePath = Path.Combine(directory, "state.json");
        SessionStateFile.Update(directory, state => state.ContextStartTurn = 1);
        var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(metaPath, stamp);
        File.SetLastWriteTimeUtc(statePath, stamp);

        // 打开父会话、给父会话发一轮：只改父会话自己的 meta.json，子会话文件一个字节都不动
        await manager.OpenAsync(parent.Id, CancellationToken.None);
        await parent.SendAsync("父会话第二轮", null, CancellationToken.None);
        await parent.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(stamp, File.GetLastWriteTimeUtc(metaPath));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(statePath));
    }

    [Fact]
    public async Task ScheduledTaskSessionAppliesModelWithoutChangingDefault()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));
        var workspace = Path.Combine(_root, "ws-scheduled");
        Directory.CreateDirectory(workspace);

        _settings.ChatProviders[0].Models.Add(
            new ChatProviderModel { ModelId = "other", Name = "另一个模型", IsActive = true });
        _settings.RebuildChatModels();
        var defaultKey = _settings.ChatModelKey;
        var modelKey = _settings.ChatModels.First(model => model.Key != defaultKey).Key;

        var session = await manager.GetOrCreateScheduledTaskSessionAsync(
            "task-model", "日报", workspace, modelKey, CancellationToken.None);
        Assert.Equal(Path.GetFullPath(workspace), session.Snapshot.Workspace?.Path);
        Assert.Equal(modelKey, session.Snapshot.SelectedModelKey);
        // 后台投递切换会话模型，但不能改掉用户的全局默认模型
        Assert.Equal(defaultKey, _settings.ChatModelKey);

        // 同一个任务再次触发复用同一个会话，未指定模型时保持原模型
        var again = await manager.GetOrCreateScheduledTaskSessionAsync(
            "task-model", "日报", workspace, null, CancellationToken.None);
        Assert.Equal(session.Id, again.Id);
        Assert.Equal(modelKey, again.Snapshot.SelectedModelKey);

        // 未指定工作区的任务落在默认分组，且与前面的任务不共用会话
        var global = await manager.GetOrCreateScheduledTaskSessionAsync(
            "task-global", "全局任务", null, null, CancellationToken.None);
        Assert.NotEqual(session.Id, global.Id);
        Assert.Null(global.Snapshot.Workspace);
    }

    [Fact]
    public async Task InboxTitlesAreReservedAndIgnoreChildSessions()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));
        var parent = manager.ActiveSession!;
        await parent.SendAsync("父会话", null, CancellationToken.None);
        await parent.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // 子代理标题可以和收件箱同名：平台消息不能投进这个隐藏的子会话
        var child = await manager.CreateChildAsync(parent.Id, "平台消息", null, CancellationToken.None);
        var inbox = await manager.GetOrCreatePlatformInboxAsync(CancellationToken.None);
        Assert.NotEqual(child.Id, inbox.Id);
        Assert.Equal("平台消息", Assert.Single(manager.Sessions, item => item.Id == inbox.Id).Title);

        // 平台图标只认专用会话：标题同名但带父会话/任务归属的都不算
        Assert.True(ChatSessionManager.IsPlatformInbox(
            Assert.Single(manager.Sessions, item => item.Id == inbox.Id)));
        Assert.False(ChatSessionManager.IsPlatformInbox(
            Assert.Single(manager.Sessions, item => item.Id == parent.Id)));

        // 专用会话的标题是识别依据：既不能给它改名，也不能把普通会话改成这个标题
        await Assert.ThrowsAsync<ChatSessionException>(
            () => manager.RenameAsync(inbox.Id, "通知", CancellationToken.None));
        await Assert.ThrowsAsync<ChatSessionException>(
            () => manager.RenameAsync(parent.Id, "平台消息", CancellationToken.None));
    }

    [Fact]
    public async Task ScheduledTaskGetsOwnSessionNamedAfterTask()
    {
        var workspace = Path.GetFullPath(Path.Combine(_root, "ws-task"));
        Directory.CreateDirectory(workspace);
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));

        var first = await manager.GetOrCreateScheduledTaskSessionAsync(
            "task-1", "日报", workspace, null, CancellationToken.None);
        var again = await manager.GetOrCreateScheduledTaskSessionAsync(
            "task-1", "日报", workspace, null, CancellationToken.None);
        Assert.Equal(first.Id, again.Id);

        var record = Assert.Single(manager.Sessions, item => item.Id == first.Id);
        Assert.Equal("日报", record.Title);
        Assert.Equal("task-1", record.ScheduledTaskId);
        Assert.Equal(workspace, record.WorkspacePath);

        // 另一个任务得到自己的会话，不与前一个任务共用
        var second = await manager.GetOrCreateScheduledTaskSessionAsync(
            "task-2", "周报", workspace, null, CancellationToken.None);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("周报", Assert.Single(manager.Sessions, item => item.Id == second.Id).Title);

        // 任务改名后再次触发：会话标题跟随任务名
        await manager.GetOrCreateScheduledTaskSessionAsync(
            "task-1", "日报（改）", workspace, null, CancellationToken.None);
        Assert.Equal("日报（改）", Assert.Single(manager.Sessions, item => item.Id == first.Id).Title);
    }

    [Fact]
    public async Task ScheduledTaskWorkspaceChangeStartsFreshSessionWithoutMovingFiles()
    {
        var workspaceA = Path.GetFullPath(Path.Combine(_root, "ws-task-a"));
        var workspaceB = Path.GetFullPath(Path.Combine(_root, "ws-task-b"));
        Directory.CreateDirectory(workspaceA);
        Directory.CreateDirectory(workspaceB);

        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));
        var first = await manager.GetOrCreateScheduledTaskSessionAsync(
            "task-ws", "巡检", workspaceA, null, CancellationToken.None);
        await first.SendAsync("第一轮", null, CancellationToken.None);
        await first.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var firstDirectory = _store.SessionDirectory(first.Id, workspaceA);
        Assert.True(File.Exists(Path.Combine(firstDirectory, "conversation.jsonl")));

        // 任务改绑新工作区：不搬旧会话目录，任务在新工作区另起会话
        var second = await manager.GetOrCreateScheduledTaskSessionAsync(
            "task-ws", "巡检", workspaceB, null, CancellationToken.None);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(workspaceB, second.Snapshot.Workspace?.Path);

        // 旧目录原样留在原分组，旧会话转为普通会话（不再占用任务归属）
        Assert.True(File.Exists(Path.Combine(firstDirectory, "conversation.jsonl")));
        Assert.False(Directory.Exists(_store.SessionDirectory(first.Id, workspaceB)));
        var oldRecord = Assert.Single(manager.Sessions, item => item.Id == first.Id);
        Assert.Null(oldRecord.ScheduledTaskId);
        Assert.Equal(workspaceA, oldRecord.WorkspacePath);
        Assert.Equal("task-ws", Assert.Single(manager.Sessions, item => item.Id == second.Id).ScheduledTaskId);
    }

    [Fact]
    public async Task ScheduledTriggerGoesToSpecifiedSession()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("收到"))));

        // 先让初始草稿落成一个可投递的普通会话
        var target = manager.ActiveSession!;
        await target.SendAsync("在吗", null, CancellationToken.None);
        await target.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var persistedBefore = manager.Sessions.Count;

        // 另开一个草稿作为「用户当前正在看的会话」
        var current = await manager.CreateAsync(null, CancellationToken.None);
        var currentSession = manager.ActiveSession!;
        Assert.Equal(current.Id, currentSession.Id);

        var scheduler = new FakeScheduledTriggerSource();
        using var platforms = new PlatformService();
        using var router = new ChatTriggerRouter(manager, platforms, scheduler);

        scheduler.Fire(new ScheduledTaskTrigger("task-1", "日报", "总结今天的进展", SessionId: target.Id));

        var notice = await WaitForAsync(() => target.Snapshot.Messages.FirstOrDefault(message =>
            message.Kind == ChatMessageKinds.Notice && message.Text.Contains("定时任务")));
        Assert.Contains("日报", notice.Text);
        await target.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // 提醒进入指定会话：不另建任务的独立会话，也不打扰当前活动会话
        Assert.Equal(persistedBefore, manager.Sessions.Count);
        Assert.DoesNotContain(currentSession.Snapshot.Messages, message => message.Text.Contains("定时任务"));
        Assert.Equal(current.Id, manager.ActiveSessionId);
    }

    [Fact]
    public async Task SkipsScheduledTriggerWhileTargetSessionIsBusy()
    {
        var gate = new TaskCompletionSource();
        async IAsyncEnumerable<LlmStreamEvent> Blocking([EnumeratorCancellation] CancellationToken token)
        {
            await gate.Task.WaitAsync(token);
            yield return new LlmTextDelta("收到");
        }

        var manager = CreateManager(new FakeLlm((_, _, token) => Blocking(token)));
        var target = manager.ActiveSession!;

        // 让目标会话进入忙碌：这轮回复卡在 gate 上，会话一直在生成
        var sending = target.SendAsync("慢慢回答", null, CancellationToken.None);
        Assert.NotNull(await WaitForAsync(() => target.IsBusy ? target : null));

        var scheduler = new FakeScheduledTriggerSource();
        using var platforms = new PlatformService();
        using var router = new ChatTriggerRouter(manager, platforms, scheduler);

        scheduler.Fire(new ScheduledTaskTrigger("task-1", "日报", "总结今天的进展", SessionId: target.Id));

        // 忙碌时不投递任务内容，只在会话里留一条「已跳过」提示
        var notice = await WaitForAsync(() => target.Snapshot.Messages.FirstOrDefault(message =>
            message.Kind == ChatMessageKinds.Notice && message.Text.Contains("跳过")));
        Assert.Contains("日报", notice.Text);

        gate.SetResult();
        await sending;
        await target.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // 本次触发没有被排队：会话里只有一开始那一轮回复
        Assert.DoesNotContain(target.Snapshot.Messages, message => message.Text.Contains("总结今天的进展"));
        Assert.Single(target.Snapshot.Messages, message => message.Kind == ChatMessageKinds.Assistant);
    }

    [Fact]
    public async Task ResolveAsyncDoesNotChangeActiveSession()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));

        // 先让草稿发出一轮消息，得到一个已落盘的会话
        var firstDraft = manager.ActiveSession!;
        await firstDraft.SendAsync("旧会话", null, CancellationToken.None);
        await firstDraft.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var first = Assert.Single(manager.Sessions);

        // 新建草稿会把活动会话切到草稿上
        var draft = await manager.CreateAsync(null, CancellationToken.None);
        var activeBefore = manager.ActiveSessionId;
        Assert.Equal(draft.Id, activeBefore);

        // 按 id 解析只返回目标实例，不改变活动会话（chat.* 带 sessionId 时走这条路）
        var resolved = await manager.ResolveAsync(first.Id, CancellationToken.None);
        Assert.Same(firstDraft, resolved);
        Assert.Equal(activeBefore, manager.ActiveSessionId);

        await manager.DisposeAsync();
        _manager = null!;
    }

    [Fact]
    public async Task DraftSessionIsNotPersistedUntilFirstMessage()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));

        // 全新的数据目录：只有一个内存草稿，会话目录与 meta.json 都不存在
        Assert.Empty(manager.Sessions);
        var draft = manager.ActiveSession;
        Assert.NotNull(draft);
        Assert.False(Directory.Exists(_store.SessionDirectory(draft!.Id)));
        Assert.False(File.Exists(_store.MetaPath(draft.Id)));
        Assert.Empty(_store.LoadSessions());

        await draft.SendAsync("草稿转正", null, CancellationToken.None);
        await draft.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var record = Assert.Single(manager.Sessions);
        Assert.Equal(draft.Id, record.Id);
        Assert.Equal("草稿转正", record.Title);
        Assert.True(File.Exists(_store.ConversationPath(draft.Id)));
        Assert.True(File.Exists(_store.MetaPath(draft.Id)));
        Assert.Contains(draft.Id, await File.ReadAllTextAsync(_store.MetaPath(draft.Id)));
    }

    [Fact]
    public async Task RepeatedCreateKeepsOnlyOneInvisibleDraft()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));
        Assert.Empty(manager.Sessions);

        var first = await manager.CreateAsync(null, CancellationToken.None);
        var second = await manager.CreateAsync(null, CancellationToken.None);
        // 已经停在空白草稿上：复用同一个，不会堆出第二个隐形会话
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(second.Id, manager.ActiveSessionId);
        Assert.Empty(manager.Sessions);
        Assert.False(Directory.Exists(_store.SessionDirectory(first.Id)));
        Assert.False(Directory.Exists(_store.SessionDirectory(second.Id)));
    }

    [Fact]
    public async Task SessionsAreGroupedByWorkspaceAndNeverMove()
    {
        var workspaceA = Path.Combine(_root, "workspace-a");
        var workspaceB = Path.Combine(_root, "workspace-b");
        Directory.CreateDirectory(workspaceA);
        Directory.CreateDirectory(workspaceB);

        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));
        var record = await manager.CreateAsync(workspaceA, CancellationToken.None);
        var session = manager.ActiveSession!;
        await session.SendAsync("工作区分组", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var directoryA = _store.SessionDirectory(record.Id, workspaceA);
        Assert.True(File.Exists(Path.Combine(directoryA, "conversation.jsonl")));
        Assert.True(directoryA.Contains(ChatSessionStore.WorkspaceGroupName(workspaceA), StringComparison.Ordinal));

        // 已经有消息的会话不能再换工作区，会话目录也不会被搬走
        await Assert.ThrowsAsync<ChatSessionException>(() => session.SwitchWorkspaceAsync(workspaceB));
        Assert.True(File.Exists(Path.Combine(directoryA, "conversation.jsonl")));
        Assert.False(Directory.Exists(_store.SessionDirectory(record.Id, workspaceB)));
        Assert.Equal(workspaceA, Assert.Single(manager.Sessions).WorkspacePath);

        await manager.DisposeAsync();
        _manager = null!;

        var reloaded = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var opened = await reloaded.OpenAsync(record.Id, CancellationToken.None);
            Assert.Equal(2, opened.Snapshot.Messages.Count);
            Assert.Equal(workspaceA, opened.Snapshot.Workspace?.Path);
        }
        finally
        {
            await reloaded.DisposeAsync();
        }

        // 元数据丢失时也能从分组目录 + workspace.txt + conversation.jsonl 重建，工作区分组不丢
        foreach (var meta in Directory.EnumerateFiles(SessionsRoot, ChatSessionStore.MetaFileName, SearchOption.AllDirectories))
            File.Delete(meta);
        var rebuilt = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var restored = Assert.Single(rebuilt.Sessions);
            Assert.Equal(record.Id, restored.Id);
            Assert.Equal(workspaceA, restored.WorkspacePath);
            Assert.Equal(2, (await rebuilt.OpenAsync(record.Id, CancellationToken.None)).Snapshot.Messages.Count);
        }
        finally
        {
            await rebuilt.DisposeAsync();
        }
    }

    [Fact]
    public async Task SwitchingWorkspaceDoesNotChangeProcessCurrentDirectory()
    {
        var workspace = Path.Combine(_root, "workspace-cwd");
        var other = Path.Combine(_root, "workspace-cwd-other");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(other);

        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));
        var before = Directory.GetCurrentDirectory();

        var record = await manager.CreateAsync(workspace, CancellationToken.None);
        var session = manager.ActiveSession!;
        Assert.Equal(before, Directory.GetCurrentDirectory());

        await session.SwitchWorkspaceAsync(other);
        Assert.Equal(before, Directory.GetCurrentDirectory());

        await manager.OpenAsync(record.Id, CancellationToken.None);
        Assert.Equal(before, Directory.GetCurrentDirectory());
    }

    [Fact]
    public async Task TurnUsesSessionWorkspaceAsLogicalCurrentDirectory()
    {
        var workspace = Path.Combine(_root, "workspace-logical");
        Directory.CreateDirectory(workspace);

        string? seen = null;
        var manager = CreateManager(new FakeLlm((_, _, _) =>
        {
            seen = WorkspaceContext.Current;
            return Streams(new LlmTextDelta("ok"));
        }));
        await manager.CreateAsync(workspace, CancellationToken.None);

        var session = manager.ActiveSession!;
        await session.SendAsync("逻辑工作区", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(workspace, seen);
        // 轮次结束后回到无会话上下文状态，不留全局痕迹
        Assert.Equal(SoufflePaths.DefaultWorkspace, WorkspaceContext.Current);
    }

    [Fact]
    public async Task ProfileIsSharedAcrossSessionMemories()
    {
        var profilePath = Path.Combine(_root, "memory.json");
        var a = new MemoryProfile(_settings, profilePath);
        var b = new MemoryProfile(_settings, profilePath);

        a.Remember("城市", "杭州");
        b.Remember("宠物", "猫");

        var c = new MemoryProfile(_settings, profilePath);
        var builder = new StringBuilder();
        c.BuildMemoryBlock(builder);
        Assert.Contains("城市", builder.ToString());
        Assert.Contains("宠物", builder.ToString());
        await Task.CompletedTask;
    }

    [Fact]
    public void SummaryIsStoredAsPlainMarkdown()
    {
        var root = Path.Combine(_root, "summary-md");
        var state = new ConversationStateStore(root);
        const string body = "## 要点\n\n- 用户在做上下文压缩\n- 已确认 128K 窗口";

        state.SaveSummary(body);

        // 落盘的就是模型写出的 Markdown 原文：没有 JSON 包装，换行原样保留
        var file = Path.Combine(root, "summary.md");
        Assert.True(File.Exists(file));
        Assert.Equal(body, File.ReadAllText(file));
        Assert.False(File.Exists(Path.Combine(root, "summary.json")));
        // 内存里仍然是可直接挂进请求历史的摘要块
        Assert.Equal($"<conversation_summary>\n{body}\n</conversation_summary>", state.Summary);

        // 重启后按同一份 Markdown 重建摘要块
        var reopened = new ConversationStateStore(root);
        Assert.Equal(state.Summary, reopened.Summary);

        // 清除时文件一起删掉
        reopened.ClearSummary();
        Assert.False(File.Exists(file));
        Assert.Null(reopened.Summary);
    }

    [Fact]
    public async Task PluginUiIsRoutedToCurrentSessionWithMultipleLoaded()
    {
        var llm = new FakeLlm((_, _, ct) => UiStreamAsync(ct));
        var manager = CreateManager(llm);
        var first = manager.ActiveSession!;

        async IAsyncEnumerable<LlmStreamEvent> UiStreamAsync([EnumeratorCancellation] CancellationToken ct)
        {
            var view = PluginUi.View("确认", PluginUi.Button("allow", "允许"));
            var result = await _pluginUi.ShowAsync("demo", view, ct);
            await Task.Yield();
            yield return new LlmTextDelta(result?.ActionId == "allow" ? "允许执行" : "拒绝执行");
        }

        // 先让第一个会话发一条消息落盘，它仍然保持打开并订阅着插件 UI 事件
        await first.SendAsync("第一个会话跑命令", null, CancellationToken.None);
        var firstCard = await WaitForAsync(() =>
            first.Snapshot.Messages.FirstOrDefault(message => message.Kind == ChatMessageKinds.PluginUi));
        await first.SubmitPluginUiAsync(firstCard.PluginUi!.UiId, "allow", null);
        await first.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(manager.Sessions);

        // 再开一个新会话（草稿）；插件 UI 必须仍落到真正在生成的新会话
        var second = await manager.CreateAsync(null, CancellationToken.None);
        var active = manager.ActiveSession!;
        Assert.NotEqual(first.Id, active.Id);

        await active.SendAsync("在第二个会话跑命令", null, CancellationToken.None);
        var card = await WaitForAsync(() =>
            active.Snapshot.Messages.FirstOrDefault(message => message.Kind == ChatMessageKinds.PluginUi));
        await active.SubmitPluginUiAsync(card.PluginUi!.UiId, "allow", null);
        await active.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("允许执行", active.Snapshot.Messages.Last().Text);
        Assert.DoesNotContain(first.Snapshot.Messages, message => message.Id == card.Id);
        Assert.Equal(second.Id, active.Id);
    }

    [Fact]
    public async Task LocalAttachmentsAreConsumedAndPassedToModelAsPaths()
    {
        var attachmentPath = Path.Combine(_root, "note.txt");
        await File.WriteAllTextAsync(attachmentPath, "附件内容");

        IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>? captured = null;
        var llm = new FakeLlm((_, history, _) =>
        {
            captured = history;
            return Streams(new LlmTextDelta("收到附件"));
        });
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        var attachments = await session.AddAttachmentsAsync([attachmentPath]);
        Assert.Single(attachments);
        Assert.True(session.Snapshot.Attachments.Count == 1);

        await session.SendAsync("看看这个", [attachments[0].Id], CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var messages = session.Snapshot.Messages;
        Assert.Contains("[附件] note.txt", messages[0].Text);
        Assert.Empty(session.Snapshot.Attachments);
        Assert.NotNull(captured);
        var request = captured!.Last(message => message.Role == Microsoft.Extensions.AI.ChatRole.User);
        Assert.Contains($"@{attachmentPath}", request.Text);
    }

    [Fact]
    public async Task CleanupRemovesAttachmentsOlderThanSevenDays()
    {
        var directory = Path.Combine(SoufflePaths.Root, "attachments", "old-session");
        Directory.CreateDirectory(directory);
        var expired = Path.Combine(directory, "expired.txt");
        var fresh = Path.Combine(directory, "fresh.txt");
        await File.WriteAllTextAsync(expired, "旧附件");
        await File.WriteAllTextAsync(fresh, "新附件");
        File.SetLastWriteTimeUtc(expired, DateTime.UtcNow.AddDays(-8));
        File.SetLastWriteTimeUtc(fresh, DateTime.UtcNow.AddDays(-1));

        ChatSession.CleanupExpiredAttachments();

        Assert.False(File.Exists(expired));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public async Task DeletingActiveSessionSwitchesToRemainingThenCreatesReplacement()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));

        // 先把第一个会话发条消息落盘（全新的数据目录只有一个草稿）
        var draft = manager.ActiveSession!;
        await draft.SendAsync("第一个会话", null, CancellationToken.None);
        await draft.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var first = Assert.Single(manager.Sessions);

        var second = await manager.CreateAsync(null, CancellationToken.None);
        Assert.Equal(second.Id, manager.ActiveSessionId);
        Assert.Single(manager.Sessions); // 草稿还没进列表

        var afterSecond = await manager.DeleteAsync(second.Id, CancellationToken.None);
        Assert.Equal(first.Id, afterSecond.ActiveId);
        Assert.Single(afterSecond.Sessions);

        var afterFirst = await manager.DeleteAsync(first.Id, CancellationToken.None);
        Assert.NotNull(afterFirst.ActiveId);
        Assert.NotEqual(first.Id, afterFirst.ActiveId);
        Assert.Empty(afterFirst.Sessions); // 替代品是内存草稿
        Assert.NotNull(manager.ActiveSession);
        Assert.True(Directory.Exists(_store.TrashDirectory));
    }

    [Fact]
    public async Task RefreshModelsDropsSelectionWhenProviderRemoved()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));
        var session = manager.ActiveSession!;
        await session.SelectModelAsync(_settings.ChatModels[0].Key);
        Assert.Single(session.Snapshot.Models);

        _settings.ChatProviders.Clear();
        _settings.RebuildChatModels();
        session.RefreshModels();

        Assert.Empty(session.Snapshot.Models);
        Assert.Null(session.Snapshot.SelectedModelKey);
    }

    [Fact]
    public async Task DisabledProviderRemovesModelsAndRestoresAfterReenable()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));
        var session = manager.ActiveSession!;
        await session.SelectModelAsync(_settings.ChatModels[0].Key);
        Assert.Single(session.Snapshot.Models);

        _settings.ChatProviders[0].IsEnabled = false;
        _settings.RebuildChatModels();
        session.RefreshModels();

        Assert.Empty(session.Snapshot.Models);
        Assert.Null(session.Snapshot.SelectedModelKey);

        _settings.ChatProviders[0].IsEnabled = true;
        _settings.RebuildChatModels();
        session.RefreshModels();

        Assert.Single(session.Snapshot.Models);
        Assert.Equal(_settings.ChatModels[0].Key, session.Snapshot.SelectedModelKey);
    }

    [Fact]
    public async Task DisablingDefaultProviderFallsBackToOtherEnabledModel()
    {
        _settings.ChatProviders.Add(new ChatProviderConfig
        {
            Name = "p2",
            BaseUrl = "https://example.test/v2",
            ApiKey = "k2",
            Models = [new ChatProviderModel { ModelId = "model2", Name = "模型2", IsActive = true }],
        });
        _settings.RebuildChatModels();
        var first = _settings.ChatModels[0].Key;
        var second = _settings.ChatModels[1].Key;

        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));
        var session = manager.ActiveSession!;
        await session.SelectModelAsync(first);

        _settings.ChatProviders[0].IsEnabled = false;
        _settings.RebuildChatModels();
        session.RefreshModels();

        Assert.Equal(second, _settings.ChatModelKey);
        Assert.Equal(second, _settings.ResolveChatModelKey(first));
        Assert.Equal(second, session.Snapshot.SelectedModelKey);
    }

    [Fact]
    public async Task ReasoningEffortUpdatesSnapshotAndPublishesOp()
    {
        var manager = CreateManager(new FakeLlm((_, _, _) => Streams(new LlmTextDelta("ok"))));
        var session = manager.ActiveSession!;
        Assert.Equal(ReasoningEffortLevels.High, session.Snapshot.ReasoningEffort);

        var published = new List<ChatOp>();
        session.OpsProduced += batch => published.AddRange(batch.Ops);

        _settings.ChatReasoningEffort = ReasoningEffortLevels.Max;
        session.RefreshReasoning();

        Assert.Equal(ReasoningEffortLevels.Max, session.Snapshot.ReasoningEffort);
        var op = Assert.IsType<ChatOpReasoningEffort>(Assert.Single(published));
        Assert.Equal(ReasoningEffortLevels.Max, op.Effort);
    }

    [Fact]
    public void OpsSerializeWithContractDiscriminator()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var json = JsonSerializer.Serialize<ChatOp>(
            new ChatOpMessagePatchOp("m1", new ChatMessagePatch(Expanded: true)), options);
        Assert.Contains("\"op\":\"msg:patch\"", json);
        Assert.Contains("\"expanded\":true", json);

        var resetJson = JsonSerializer.Serialize<ChatOp>(
            new ChatOpSessionReset("draft", [], null, null), options);
        Assert.Contains("\"op\":\"session:reset\"", resetJson);
        Assert.Contains("\"draft\":\"draft\"", resetJson);

        var reasoningJson = JsonSerializer.Serialize<ChatOp>(
            new ChatOpReasoningEffort(ReasoningEffortLevels.Low), options);
        Assert.Contains("\"op\":\"reasoning\"", reasoningJson);
        Assert.Contains("\"effort\":\"low\"", reasoningJson);
    }

    [Fact]
    public async Task RewindClearingSummaryLoadsAllRemainingTurns()
    {
        _settings.DefaultContextWindowTokens = 64 * 1024;
        var llm = new FakeLlm((_, _, _) => Streams(new LlmTextDelta("回复")));
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        var turnTimes = new List<DateTimeOffset>();
        for (var i = 1; i <= 10; i++)
        {
            await session.SendAsync($"问题{i}", null, CancellationToken.None);
            await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            turnTimes.Add(session.Snapshot.Messages
                .Last(message => message.Kind == ChatMessageKinds.User).Time);
        }

        var id = session.Id;
        var directory = _store.SessionDirectory(id);
        // 模拟“旧摘要覆盖 8 轮、检查点却只捕获了窄窗口”的历史状态
        var checkpoint = new TurnCheckpoint(directory, turnTimes[6],
            contextPolicy: new ContextPolicy(StartTurn: 0, SummaryCoversThroughTurn: 8), contextInputTokens: 42);

        await manager.DisposeAsync();
        _manager = null!;
        File.WriteAllText(Path.Combine(directory, "summary.md"), "旧摘要");
        SessionStateFile.Update(directory, state =>
        {
            state.SummaryCoversThroughTurn = 8;
            state.ContextStartTurn = 0;
            state.ContextInputTokens = 999;
        });

        var reopenedManager = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var reopened = await reopenedManager.OpenAsync(id, CancellationToken.None);
            var result = await reopened.RewindToCheckpointAsync(checkpoint.Id, null, CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal("问题7", result.Draft);
            // 摘要覆盖 8 轮 > 剩余 6 轮，摘要被清除；此时必须加载全部剩余 6 轮，而不是检查点的窄窗口 2 轮
            Assert.Equal(6, reopened.Snapshot.Messages.Count(message => message.Kind == ChatMessageKinds.User));
            Assert.Contains(reopened.Snapshot.Messages, message => message.Text == "问题1");
            // 水位改为按重建后的历史重新估算：回滚到多轮之前时检查点记的 42 与现有历史对不上，
            // 界面与压缩判断都改用估算值，否则下一轮会带着超窗历史直接请求。
            // 估算值不能冒充服务端实测：InputTokens 为空、Counted 为 false，界面会给数字加 ≈
            var usage = reopened.Snapshot.ContextUsage;
            Assert.NotNull(usage);
            Assert.Null(usage!.InputTokens);
            Assert.False(usage.Counted);
            Assert.True(usage.Tokens > 42, $"水位应按 6 轮历史估算，实际 {usage.Tokens}");
            Assert.False(File.Exists(Path.Combine(directory, "summary.md")));
        }
        finally
        {
            await reopenedManager.DisposeAsync();
        }
    }

    [Fact]
    public async Task RewindUsesCurrentSummaryCoverageAfterLaterCompaction()
    {
        _settings.DefaultContextWindowTokens = 64 * 1024;
        IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>? nextHistory = null;
        var llm = new FakeLlm((_, history, _) =>
        {
            nextHistory = history;
            return Streams(new LlmTextDelta("回复"));
        });
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        var turnTimes = new List<DateTimeOffset>();
        for (var i = 1; i <= 6; i++)
        {
            await session.SendAsync($"问题{i}", null, CancellationToken.None);
            await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            turnTimes.Add(session.Snapshot.Messages
                .Last(message => message.Kind == ChatMessageKinds.User).Time);
        }

        var id = session.Id;
        var directory = _store.SessionDirectory(id);
        // 检查点记录的是压缩前的旧摘要（覆盖到第 3 轮）
        var checkpoint = new TurnCheckpoint(directory, turnTimes[4],
            contextPolicy: new ContextPolicy(StartTurn: 0, SummaryCoversThroughTurn: 3));

        await manager.DisposeAsync();
        _manager = null!;
        // 检查点之后又压缩过：当前摘要已经覆盖到第 5 轮（包含即将被回滚删除的第 5 轮）
        File.WriteAllText(Path.Combine(directory, "summary.md"), "检查点之后的新摘要");
        SessionStateFile.Update(directory, state =>
        {
            state.ContextStartTurn = 0;
            state.SummaryCoversThroughTurn = 5;
            state.ContextInputTokens = null;
        });

        var reopenedManager = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var reopened = await reopenedManager.OpenAsync(id, CancellationToken.None);
            var result = await reopened.RewindToCheckpointAsync(checkpoint.Id, null, CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal("问题5", result.Draft);
            // 当前摘要覆盖到已删除的第 5 轮：必须失效并清除，不能沿用检查点里的 covers=3
            Assert.False(File.Exists(Path.Combine(directory, "summary.md")));
            Assert.Equal(new ContextPolicy(0, 0), new ConversationStateStore(directory).ContextPolicy);

            await reopened.SendAsync("回滚后的新问题", null, CancellationToken.None);
            await reopened.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(nextHistory);
            Assert.DoesNotContain(nextHistory!, message => message.Text.Contains("检查点之后的新摘要"));
            Assert.DoesNotContain(nextHistory!, message => message.Text.Contains("问题5"));
            Assert.Contains(nextHistory!, message => message.Text.Contains("问题1"));
            Assert.Contains(nextHistory!, message => message.Text.Contains("回滚后的新问题"));
        }
        finally
        {
            await reopenedManager.DisposeAsync();
        }
    }

    [Fact]
    public async Task RewindKeepsCurrentSummaryWhenSnapshotPredatesIt()
    {
        IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>? nextHistory = null;
        var llm = new FakeLlm((_, history, _) =>
        {
            nextHistory = history;
            return Streams(new LlmTextDelta("回复"));
        });
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        var turnTimes = new List<DateTimeOffset>();
        for (var i = 1; i <= 6; i++)
        {
            await session.SendAsync($"问题{i}", null, CancellationToken.None);
            await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            turnTimes.Add(session.Snapshot.Messages
                .Last(message => message.Kind == ChatMessageKinds.User).Time);
        }

        var id = session.Id;
        var directory = _store.SessionDirectory(id);
        // 检查点创建时还没有摘要
        var checkpoint = new TurnCheckpoint(directory, turnTimes[4],
            contextPolicy: new ContextPolicy(StartTurn: 0, SummaryCoversThroughTurn: 0));

        await manager.DisposeAsync();
        _manager = null!;
        // 检查点之后才压缩出摘要，覆盖前 2 轮，仍落在回滚后剩余的 4 轮范围内
        File.WriteAllText(Path.Combine(directory, "summary.md"), "覆盖前两轮的摘要");
        SessionStateFile.Update(directory, state =>
        {
            state.ContextStartTurn = 0;
            state.SummaryCoversThroughTurn = 2;
            state.ContextInputTokens = null;
        });

        var reopenedManager = new ChatSessionManager(_settings, _factory, _store);
        try
        {
            var reopened = await reopenedManager.OpenAsync(id, CancellationToken.None);
            var result = await reopened.RewindToCheckpointAsync(checkpoint.Id, null, CancellationToken.None);

            Assert.True(result.Success);
            // 快照里 covers=0，但当前持久化的摘要仍然有效：保留摘要，并把覆盖数写回策略
            Assert.True(File.Exists(Path.Combine(directory, "summary.md")));
            Assert.Equal(new ContextPolicy(0, 2), new ConversationStateStore(directory).ContextPolicy);

            await reopened.SendAsync("回滚后的新问题", null, CancellationToken.None);
            await reopened.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(nextHistory);
            Assert.Contains(nextHistory!, message => message.Text.Contains("覆盖前两轮的摘要"));
            Assert.DoesNotContain(nextHistory!, message => message.Text.Contains("问题1"));
            Assert.DoesNotContain(nextHistory!, message => message.Text.Contains("问题2"));
            Assert.Contains(nextHistory!, message => message.Text.Contains("问题3"));
            Assert.Contains(nextHistory!, message => message.Text.Contains("问题4"));
        }
        finally
        {
            await reopenedManager.DisposeAsync();
        }
    }

    [Fact]
    public async Task RewindReestimatesContextUsageSoNextTurnCompacts()
    {
        // 修复目标：回滚多个轮次后，水位不能沿用检查点里的旧值，否则下一轮直接带着超窗历史请求，
        // 要等这一轮响应回来后才压缩。做法：重建历史后按历史体量估算水位，下一轮开始前就会压缩。
        _settings.DefaultContextWindowTokens = 64 * 1024; // 触发线约 48.3K、保留预算约 6.5K

        var requested = new List<int>();
        var llm = new FakeLlm((_, history, _) =>
        {
            requested.Add(history.Count);
            // 每轮都只回报 100：水位始终低于触发线，前四轮都不会自动压缩
            return Streams(new LlmTextDelta("回复"), new LlmUsageEvent(100, 10, 0, LastInputTokens: 100));
        });
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        var turnTimes = new List<DateTimeOffset>();
        for (var i = 1; i <= 4; i++)
        {
            await session.SendAsync(new string('a', 100_000), null, CancellationToken.None);
            await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            turnTimes.Add(session.Snapshot.Messages
                .Last(message => message.Kind == ChatMessageKinds.User).Time);
        }

        // 回滚到第 4 轮之前：剩下 3 轮原文（约 75K token），远超触发线
        var checkpoint = new TurnCheckpoint(session.SessionDirectory, turnTimes[3]);
        var result = await session.RewindToCheckpointAsync(checkpoint.Id, null, CancellationToken.None);
        Assert.True(result.Success);

        // 水位按重建后的历史重新估算，而不是停在最后一轮响应回报的 100；
        // 这是本地估算，不能标成服务端实测（InputTokens 为空、Counted 为 false）
        var usage = session.Snapshot.ContextUsage;
        Assert.NotNull(usage);
        Assert.Null(usage!.InputTokens);
        Assert.False(usage.Counted);
        Assert.True((usage.Tokens ?? 0) >= usage.TriggerTokens,
            $"回滚后水位 {usage.Tokens} 应不低于触发线 {usage.TriggerTokens}");

        // 下一轮开始前就压缩：请求历史变成「摘要 + 保留原文」，不再是 3 轮全量原文
        requested.Clear();
        await session.SendAsync("新一轮", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(requested[0] < 6, $"下一轮请求的历史应已被压缩，实际 {requested[0]} 条");
        Assert.Contains(session.Snapshot.Messages, message => message.Text.Contains("已压缩上下文"));
    }

    [Fact]
    public async Task RewindKeepsMeasuredUsageAsLowerBound()
    {
        // 估算只覆盖请求历史，不含系统提示词与工具定义；检查点记录的服务端实测值包含它们。
        // 实测不低于本地估算时用实测（单轮回滚就是这种情况），水位仍是实测口径。
        _settings.DefaultContextWindowTokens = 64 * 1024;

        var llm = new FakeLlm((_, _, _) => Streams(new LlmTextDelta("回复")));
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync("第一轮", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var turnTime = session.Snapshot.Messages
            .Last(message => message.Kind == ChatMessageKinds.User).Time;

        // 检查点记录一个远超历史体量的实测占用（系统提示词与工具定义占了大头）
        var checkpoint = new TurnCheckpoint(session.SessionDirectory, turnTime,
            contextInputTokens: 60_000);
        var result = await session.RewindToCheckpointAsync(checkpoint.Id, null, CancellationToken.None);
        Assert.True(result.Success);

        // 只剩一条用户提问，估算值很小；水位必须落在实测值上，而不是被估算值拉低
        Assert.Equal(60_000, session.Snapshot.ContextUsage?.InputTokens);
    }

    [Fact]
    public async Task CompactionPushesUnknownUsageInsteadOfStaleValue()
    {
        // 手动压缩后水位变成未知：必须推送一次空值，否则界面会一直停在压缩前的高水位
        _settings.DefaultContextWindowTokens = 64 * 1024;
        var llm = new FakeLlm((_, _, _) => Streams(new LlmTextDelta("回复")), summary: "要点摘要");
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync(new string('a', 160_000), null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await session.SendAsync("问题2", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // 先让水位有一个值，压缩后它必须被清空并推送出去
        ((IChatSession)session).OnPromptComposed(
            [new PromptPart(ContextPartKinds.Chat, 40_000, [new PromptPartItem("对话历史", null, 40_000)])], 40_000);
        Assert.NotNull(session.Snapshot.ContextUsage);

        var published = new List<ChatContextUsageState?>();
        session.OpsProduced += batch =>
        {
            foreach (var op in batch.Ops)
                if (op is ChatOpContextUsage usage) published.Add(usage.ContextUsage);
        };

        await session.CompactAsync();

        Assert.Contains(published, state => state is null);
        Assert.Null(session.Snapshot.ContextUsage);
    }

    [Fact]
    public async Task OperationGuardsFollowSingleSessionPhase()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var llm = new FakeLlm((_, _, _) => SlowTurn());
        async IAsyncEnumerable<LlmStreamEvent> SlowTurn()
        {
            started.TrySetResult();
            await gate.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Yield();
            yield return new LlmTextDelta("回复");
        }

        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync("进行中的一轮", null, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 生成中：发送、压缩、清空、回滚都由同一个 phase 拦截
        var sendConflict = await Assert.ThrowsAsync<ChatSessionException>(
            () => session.SendAsync("并发发送", null, CancellationToken.None));
        Assert.Equal("conflict", sendConflict.Code);

        var compact = await session.CompactAsync();
        Assert.Equal(CompactionStatus.Failed, compact.Status);
        Assert.Contains("正在生成回复", compact.Message);

        var clear = await SlashCommands.ExecuteAsync(session, "/clear");
        Assert.False(clear.Success);
        Assert.Contains("正在生成回复", clear.Message);

        var rewind = await session.RewindToCheckpointAsync("missing", null, CancellationToken.None);
        Assert.Equal(SessionRewindStatus.Conflict, rewind.Status);

        gate.SetResult();
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // 回合结束后 phase 回到 Idle，操作恢复可用
        var cleared = await SlashCommands.ExecuteAsync(session, "/clear");
        Assert.True(cleared.Success);
    }

    [Fact]
    public async Task RewindBlocksSendAndQueuesSystemTurns()
    {
        var llm = new FakeLlm((_, _, _) => Streams(new LlmTextDelta("回复")));
        var manager = CreateManager(llm);
        var session = manager.ActiveSession!;

        await session.SendAsync("第一轮", null, CancellationToken.None);
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var turnTime = session.Snapshot.Messages
            .Last(message => message.Kind == ChatMessageKinds.User).Time;
        var checkpoint = new TurnCheckpoint(session.SessionDirectory, turnTime);

        ChatSessionException? conflict = null;
        var resetSeen = false;
        var systemStartedDuringRewind = false;
        void OnOps(ChatOpBatch batch)
        {
            if (!batch.Ops.OfType<ChatOpSessionReset>().Any()) return;

            resetSeen = true;
            try
            {
                session.SendAsync("并发发送", null, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (ChatSessionException ex)
            {
                conflict = ex;
            }

            session.EnqueueSystemTurnAsync("系统消息", "系统消息", isPlatformNotice: true);
            systemStartedDuringRewind = session.Snapshot.Generating;
        }

        session.OpsProduced += OnOps;
        var result = await session.RewindToCheckpointAsync(checkpoint.Id, null, CancellationToken.None);
        session.OpsProduced -= OnOps;

        Assert.True(result.Success);
        Assert.True(resetSeen);
        Assert.NotNull(conflict);
        Assert.Equal("conflict", conflict!.Code);
        Assert.False(systemStartedDuringRewind);

        // 回滚结束后，回滚期间排队的系统轮次才启动
        await session.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(session.Snapshot.Messages, message => message.Kind == ChatMessageKinds.Notice);
    }

    private static async Task<T> WaitForAsync<T>(Func<T?> probe, int timeoutMs = 5000) where T : class    {
        var started = DateTime.UtcNow;
        while (DateTime.UtcNow - started < TimeSpan.FromMilliseconds(timeoutMs))
        {
            if (probe() is { } value) return value;
            await Task.Delay(20);
        }

        throw new TimeoutException("等待会话状态超时");
    }

    private static async IAsyncEnumerable<LlmStreamEvent> Streams(params LlmStreamEvent[] events)
    {
        foreach (var evt in events)
        {
            await Task.Yield();
            yield return evt;
        }
    }

    private sealed class FakeLlm(
        Func<ChatModelConfig, IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>, CancellationToken,
            IAsyncEnumerable<LlmStreamEvent>> stream,
        Func<ChatModelConfig, IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>, int>? actualInput = null,
        string summary = "已压缩的对话摘要",
        Action<IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>>? onSummarize = null,
        Func<IChatSession, Task<IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>?>>? guard = null,
        Func<CancellationToken, Task>? summarizeDelay = null,
        Func<ChatModelConfig, CancellationToken, IAsyncEnumerable<LlmStreamEvent>>? summarize = null)
        : ILlmChatService
    {
        /// <summary>
        /// 模拟真实服务：可选的 <c>actualInput</c> 在响应结束后补一条服务端实际输入量；
        /// 可选的 <c>guard</c> 在收到用量事件后、下一次请求前问一次守卫（模拟工具循环）。
        /// </summary>
        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            ChatModelConfig model,
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> history,
            [EnumeratorCancellation] CancellationToken cancellationToken,
            IChatSession? session = null)
        {
            var asked = false;
            await foreach (var evt in stream(model, history, cancellationToken))
            {
                yield return evt;
                if (asked || evt is not LlmUsageEvent || guard is null || session is null) continue;
                asked = true;
                await guard(session);
            }

            if (actualInput is not null)
            {
                var tokens = actualInput(model, history);
                yield return new LlmUsageEvent(tokens, 0, 0, tokens);
            }
        }

        public async IAsyncEnumerable<LlmStreamEvent> SummarizeAsync(
            ChatModelConfig model,
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> history,
            string instruction,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (summarize is not null)
            {
                await foreach (var evt in summarize(model, cancellationToken))
                    yield return evt;
                yield break;
            }

            onSummarize?.Invoke(history);
            if (summarizeDelay is not null) await summarizeDelay(cancellationToken);
            await Task.Yield();
            yield return new LlmTextDelta(summary);
            // 真服务的摘要请求同样带用量：压缩开销必须能被计入会话用量与统计
            yield return new LlmUsageEvent(100, 20, 0);
        }
    }

    /// <summary>
    /// 模拟 <see cref="LlmChatService"/> 的工具循环：第 2 个回合起跑多轮，每轮请求前问一次上下文守卫
    /// （round &gt; 0，与真实实现一致），并按脚本产出用量与工具结果。
    /// 工具结果逐步把本轮撑大，用于验证「同一轮对话内可以反复压缩」——
    /// 现有 <see cref="FakeLlm"/> 每次 <see cref="StreamAsync"/> 只问一次守卫，无法覆盖多轮。
    /// </summary>
    private sealed class MultiRoundFakeLlm : ILlmChatService
    {
        /// <summary>第 2 回合跑的工具轮数：工具结果累加到超过保留预算后，守卫才有多余内容可折叠。</summary>
        private const int Rounds = 8;

        private int _call;

        /// <summary>本轮内每次守卫是否真的发生了压缩（true = 返回了重建后的历史）。</summary>
        public List<bool> GuardCompacted { get; } = [];

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            ChatModelConfig model,
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> history,
            [EnumeratorCancellation] CancellationToken cancellationToken,
            IChatSession? session = null)
        {
            await Task.Yield();
            if (_call++ == 0)
            {
                // 第 1 回合：只建立一条更早的历史，响应回报很小的用量（不触发压缩）
                yield return new LlmTextDelta("回复一");
                yield return new LlmUsageEvent(1000, 0, 0, 1000);
                yield break;
            }

            // 第 2 回合：多轮工具循环。每轮产出一条中等大小的工具结果并回报远超触发线的用量；
            // 下一轮请求前问一次守卫（round > 0，与真实实现一致）。
            for (var round = 0; round < Rounds; round++)
            {
                if (round > 0)
                {
                    GuardCompacted.Add(session is not null
                        && await session.CompactIfNeededAsync(cancellationToken) is not null);
                }

                yield return new LlmTextDelta($"轮{round}");
                yield return new LlmUsageEvent(90_000, 0, 0, 90_000);
                yield return new LlmToolCallStartedEvent($"c{round}", "read_file", "{}");
                yield return new LlmToolCallEvent($"c{round}", "read_file", "{}", new string('x', 8_000));
            }
        }

        public async IAsyncEnumerable<LlmStreamEvent> SummarizeAsync(
            ChatModelConfig model,
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> history,
            string instruction,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            yield return new LlmTextDelta("已压缩的对话摘要");
            yield return new LlmUsageEvent(100, 20, 0);
        }
    }

    private sealed class FakeStatistics : IStatisticsService
    {
        public int Conversations { get; private set; }

        public long InputTokens { get; private set; }

        public long OutputTokens { get; private set; }

        public long CachedInputTokens { get; private set; }

        public string UsageText => string.Empty;

        public UsageSnapshot Usage => default;

        public GlobalUsageSnapshot GlobalUsage => default;

        public void AddUsage(long inputTokens, long outputTokens, long cachedInputTokens)
        {
            InputTokens += inputTokens;
            OutputTokens += outputTokens;
            CachedInputTokens += cachedInputTokens;
        }

        public void AddPoke()
        {
        }

        public void AddHeadPat()
        {
        }

        public void AddConversation() => Conversations++;

        public IReadOnlyList<StatisticItem> Snapshot() => [];
    }

    /// <summary>只会触发事件的定时任务服务：用于验证触发路由，不参与真实调度。</summary>
    private sealed class FakeScheduledTriggerSource : IScheduledTaskService
    {
        public event EventHandler<ScheduledTaskTrigger>? Triggered;

        public event EventHandler? LogsChanged
        {
            add { }
            remove { }
        }

        public IReadOnlyList<ScheduledTaskLogEntry> Logs => [];

        public void Start()
        {
        }

        public void Refresh()
        {
        }

        public void RunNow(ScheduledTask task)
        {
        }

        public void ClearLogs()
        {
        }

        public IReadOnlyList<ScheduledTask> ListScheduledTasks() => [];

        public ScheduledTask? FindTask(string id) => null;

        public ScheduledTask CreateScheduledTask(
            string name,
            string content,
            ScheduledTaskSchedule schedule,
            string? workspacePath = null,
            string? modelKey = null,
            string? sessionId = null,
            bool? enabled = null) => throw new NotSupportedException();

        public ScheduledTask? UpdateScheduledTask(
            string id,
            string? name,
            string? content,
            ScheduledTaskSchedule? schedule,
            bool? enabled,
            string? workspacePath = null,
            string? modelKey = null,
            string? sessionId = null) => null;

        public ScheduledTask? DeleteScheduledTask(string id) => null;

        public void Dispose()
        {
        }

        public void Fire(ScheduledTaskTrigger trigger) => Triggered?.Invoke(this, trigger);
    }
}
