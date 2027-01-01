// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoufflePet.Core.Chat;
using SoufflePet.Core.Services.Plugins;
using SoufflePet.Plugin.Sdk;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>命令的解析、目录与模糊匹配、模型解析与执行（界面补全由 React 侧负责）。</summary>
public sealed class SlashCommandTests : IAsyncLifetime
{
    private readonly string _root = TempDirectory.Create("soufflepet-slash-tests");

    private SouffleSettings _settings = null!;
    private ChatSessionManager _manager = null!;
    private FakeLlm _llm = null!;

    public Task InitializeAsync()
    {
        _settings = new SouffleSettings { ChatMemoryEnabled = false, TimeAwarenessEnabled = false };
        _settings.ChatProviders.Add(new ChatProviderConfig
        {
            Name = "deepseek",
            BaseUrl = "https://example.test/v1",
            ApiKey = "k",
            Models =
            [
                new ChatProviderModel { ModelId = "deepseek-chat", Name = "DeepSeek Chat", IsActive = true },
                new ChatProviderModel { ModelId = "deepseek-reasoner", Name = "DeepSeek Reasoner", IsActive = true },
            ],
        });
        _settings.RebuildChatModels();
        _settings.ChatModelKey = _settings.ChatModels[0].Key;

        var store = new ChatSessionStore(Path.Combine(_root, "sessions"), Path.Combine(_root, "memory.json"));
        _llm = new FakeLlm();
        var factory = new ChatSessionFactory(
            _settings,
            _llm,
            new PluginUiService(),
            new ChatFileService(),
            new FakeStatistics());
        _manager = new ChatSessionManager(_settings, factory, store);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _manager.DisposeAsync();
        TempDirectory.Delete(_root);
    }

    [Theory]
    [InlineData("/model", "model", "", false)]
    [InlineData("/model deepseek-chat", "model", "deepseek-chat", true)]
    [InlineData("  /help", "help", "", false)]
    [InlineData("/model   ", "model", "", true)]
    [InlineData("/m DeepSeek Chat", "m", "DeepSeek Chat", true)]
    // 空白按 char.IsWhiteSpace 判定：全角空格 / NBSP / NEL 都算命令名与参数的分界，
    // 与 React 侧 slashCommands.ts 的字符集一致（否则界面认命令、宿主查无此命令）
    [InlineData("/model\u3000reason", "model", "reason", true)]
    [InlineData("/model\u00a0reason", "model", "reason", true)]
    [InlineData("/model\u0085reason", "model", "reason", true)]
    [InlineData("/model\u2003reason", "model", "reason", true)]
    // BOM 不是空白（.NET 与前端都不认），会留在命令名里 → 属于未知命令
    [InlineData("/model\ufeffreason", "model\ufeffreason", "", false)]
    public void TryParseSplitsNameAndArgument(string text, string name, string argument, bool hasSeparator)
    {
        Assert.True(SlashCommandParser.TryParse(text, out var input));
        Assert.Equal(name, input.Name);
        Assert.Equal(argument, input.Argument);
        Assert.Equal(hasSeparator, input.HasArgumentSeparator);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/")]
    [InlineData("普通文本")]
    [InlineData("普通 /model")]
    [InlineData("/model\n第二行")]
    public void TryParseRejectsNonCommands(string text)
    {
        Assert.False(SlashCommandParser.TryParse(text, out _));
    }

    [Fact]
    public void CatalogResolvesAliasesAndKeepsOrder()
    {
        Assert.Equal("model", SlashCommandCatalog.Find("/model")!.Name);
        Assert.Equal("model", SlashCommandCatalog.Find("m")!.Name);
        Assert.Equal("model", SlashCommandCatalog.Find("MODELS")!.Name);
        Assert.Equal("help", SlashCommandCatalog.Find("?")!.Name);
        Assert.Equal("compact", SlashCommandCatalog.Find("compress")!.Name);
        Assert.Equal("clear", SlashCommandCatalog.Find("clear")!.Name);
        Assert.Null(SlashCommandCatalog.Find("nope"));
        Assert.Equal("model", SlashCommandCatalog.All[0].Name);
        Assert.Equal("rewind", SlashCommandCatalog.Find("rewind")!.Name);
        Assert.Equal("rewind", SlashCommandCatalog.Find("rollback")!.Name);
        Assert.Equal("rewind", SlashCommandCatalog.Find("checkpoint")!.Name);
        Assert.Contains("/model [模型名称/模型ID]", SlashCommandCatalog.HelpText());
        Assert.Contains("/compact", SlashCommandCatalog.HelpText());
        Assert.Contains("/clear", SlashCommandCatalog.HelpText());
        Assert.Contains("/rewind [序号/检查点ID]", SlashCommandCatalog.HelpText());
    }

    [Fact]
    public void FuzzyPrefersPrefixThenContainsThenSubsequence()
    {
        Assert.True(SlashCommandFuzzy.Score("model", "mod") > SlashCommandFuzzy.Score("compact", "omp"));
        Assert.True(
            SlashCommandFuzzy.Score("deepseek-chat", "chat")
            > SlashCommandFuzzy.Score("deepseek-chat", "dsh"));
        Assert.Equal(SlashCommandFuzzy.NoMatch, SlashCommandFuzzy.Score("model", "zzz"));
        Assert.True(SlashCommandFuzzy.Score("deepseek-reasoner", "dsr") > SlashCommandFuzzy.NoMatch);
    }

    [Theory]
    [InlineData("DeepSeek Reasoner", "deepseek-reasoner")]
    [InlineData("deepseek-reasoner", "deepseek-reasoner")]
    [InlineData("deepseek/deepseek-reasoner", "deepseek-reasoner")]
    [InlineData("2", "deepseek-reasoner")]
    [InlineData("reasoner", "deepseek-reasoner")]
    [InlineData("DEEPSEEK CHAT", "deepseek-chat")]
    public void ResolveModelAcceptsNameIdSlotAndFuzzy(string argument, string expectedModelId)
    {
        var models = new[]
        {
            new ChatModelState("k1", "deepseek", "DeepSeek Chat", "deepseek-chat"),
            new ChatModelState("k2", "deepseek", "DeepSeek Reasoner", "deepseek-reasoner"),
        };

        var resolution = SlashCommands.ResolveModel(models, argument);
        Assert.Null(resolution.Error);
        Assert.Equal(expectedModelId, resolution.Model!.ModelId);
    }

    [Fact]
    public void ResolveModelReportsUnknownAndAmbiguous()
    {
        var models = new[]
        {
            new ChatModelState("k1", "p", "Chat A", "same"),
            new ChatModelState("k2", "p", "Chat B", "same"),
        };

        var unknown = SlashCommands.ResolveModel(models, "zzz");
        Assert.Null(unknown.Model);
        Assert.Contains("没有匹配", unknown.Error);

        var ambiguous = SlashCommands.ResolveModel(models, "chat");
        Assert.Null(ambiguous.Model);
        Assert.Contains("多个模型", ambiguous.Error);
    }

    [Fact]
    public async Task ExecuteModelSwitchesSessionAndAppendsNotice()
    {
        var session = _manager.ActiveSession!;

        var result = await SlashCommands.ExecuteAsync(session, "/model DeepSeek Reasoner");

        Assert.True(result.Success);
        Assert.Equal("model", result.CommandName);
        Assert.Equal(_settings.ChatModels[1].Key, result.ModelKey);
        Assert.Equal("DeepSeek Reasoner", session.Snapshot.Models[1].Name);
        Assert.Equal(_settings.ChatModels[1].Key, session.Snapshot.SelectedModelKey);

        var notice = session.Snapshot.Messages.Last();
        Assert.Equal(ChatMessageKinds.Notice, notice.Kind);
        Assert.Contains("已切换模型", notice.Text);
    }

    [Fact]
    public async Task ExecuteModelWithoutArgumentListsModelsAsSkipped()
    {
        var session = _manager.ActiveSession!;

        var result = await SlashCommands.ExecuteAsync(session, "/model");

        // 列出模型没有做任何改动：不是失败，界面按提示呈现（不显示「未执行」也不弹错误 toast）
        Assert.False(result.Success);
        Assert.True(result.Skipped);
        Assert.Contains("可用模型", result.Message);
        Assert.Contains("DeepSeek Chat", result.Message);
        var notice = session.Snapshot.Messages.Last();
        Assert.Equal(ChatMessageKinds.Notice, notice.Kind);
        Assert.DoesNotContain("未执行", notice.Text);
    }

    [Fact]
    public async Task ExecuteUnknownCommandAndHelpBehavePredictably()
    {
        var session = _manager.ActiveSession!;

        var unknown = await SlashCommands.ExecuteAsync(session, "/nope");
        Assert.False(unknown.Success);
        Assert.Contains("/help", unknown.Message);

        var help = await SlashCommands.ExecuteAsync(session, "/help");
        Assert.True(help.Success);
        Assert.Contains("/model", help.Message);
        Assert.DoesNotContain("/approval", help.Message);
    }

    [Fact]
    public async Task PluginCommandsAreListedExecutedAndDesktopOnly()
    {
        var session = _manager.ActiveSession!;
        var received = new List<PluginCommandContext>();
        var command = new PluginSlashCommand(
            "plan",
            "进入或退出计划模式",
            "切换计划模式",
            (context, _) =>
            {
                received.Add(context);
                return Task.FromResult(new PluginCommandResult(true, $"已执行：{context.Argument}"));
            },
            ArgumentLabel: "说明",
            Aliases: ["p"],
            AllowFromPlatform: false);
        var commands = new[] { new PluginCommandRegistration("plan-todo", command) };

        var catalog = SlashCommands.ListCommands(commands);
        Assert.Contains(catalog, item => item.Name == "plan" && item.Usage == "/plan [说明]");
        Assert.Equal("plan", SlashCommands.FindCommand("p", commands)!.Name);

        var executed = await SlashCommands.ExecuteAsync(session, "/p 测试", pluginCommands: commands);
        Assert.True(executed.Success);
        Assert.Equal("plan", executed.CommandName);
        Assert.Equal("已执行：测试", executed.Message);
        var context = Assert.Single(received);
        Assert.Equal(session.Id, context.SessionId);
        Assert.Equal("测试", context.Argument);
        Assert.False(context.FromPlatform);
        Assert.Contains("已执行：测试", session.Snapshot.Messages.Last().Text);

        var denied = await SlashCommands.ExecuteAsync(session, "/plan", fromPlatform: true, commands);
        Assert.False(denied.Success);
        Assert.Contains("只能在桌面端", denied.Message);
        Assert.Single(received);

        var help = await SlashCommands.ExecuteAsync(session, "/help", pluginCommands: commands);
        Assert.True(help.Success);
        Assert.Contains("/plan [说明]", help.Message);
        var platformHelp = await SlashCommands.ExecuteAsync(session, "/help", fromPlatform: true, commands);
        Assert.DoesNotContain("/plan", platformHelp.Message);
    }

    [Fact]
    public async Task PluginCommandsWithConflictingNameOrAliasAreSkipped()
    {
        var handler = new Func<PluginCommandContext, CancellationToken, Task<PluginCommandResult>>(
            (_, _) => Task.FromResult(new PluginCommandResult(true, "ok")));
        var commands = new[]
        {
            new PluginCommandRegistration("demo", new PluginSlashCommand("plan", "计划", "说明", handler)),
            new PluginCommandRegistration("demo2", new PluginSlashCommand("model", "冲突", "说明", handler)),
            new PluginCommandRegistration("demo3", new PluginSlashCommand("other", "冲突别名", "说明", handler, Aliases: ["plan"])),
            new PluginCommandRegistration("demo4", new PluginSlashCommand("help", "冲突", "说明", handler)),
        };

        var catalog = SlashCommands.ListCommands(commands);
        Assert.Contains(catalog, item => item.Name == "plan");
        Assert.DoesNotContain(catalog, item => item.Name == "other");
        Assert.Equal(SlashCommandCatalog.All.Count + 1, catalog.Count);
        Assert.Single(catalog, item => item.Name == "help");

        var session = _manager.ActiveSession!;
        var conflict = await SlashCommands.ExecuteAsync(session, "/other", pluginCommands: commands);
        Assert.False(conflict.Success);
        Assert.Contains("没有 /other", conflict.Message);
    }

    [Fact]
    public async Task ExecuteStopFailsWhenIdleAndApprovalCommandIsUnknown()
    {
        var session = _manager.ActiveSession!;

        var stop = await SlashCommands.ExecuteAsync(session, "/stop");
        Assert.False(stop.Success);

        var approval = await SlashCommands.ExecuteAsync(session, "/approval full");
        Assert.False(approval.Success);
        Assert.Contains("/help", approval.Message);
    }

    [Fact]
    public async Task ExecuteClearKeepsTranscriptButDropsContext()
    {
        var session = _manager.ActiveSession!;
        await SendTurn(session, "清空前的问题");
        Assert.NotEmpty(session.ListRewindCheckpoints());

        var result = await SlashCommands.ExecuteAsync(session, "/clear");

        Assert.True(result.Success);
        Assert.Equal("clear", result.CommandName);
        // 聊天记录保留（旧提问与回复都还在），末尾是清空提示
        Assert.Contains(session.Snapshot.Messages,
            message => message.Kind == ChatMessageKinds.User && message.Text == "清空前的问题");
        Assert.Contains(session.Snapshot.Messages, message => message.Kind == ChatMessageKinds.Assistant);
        var notice = session.Snapshot.Messages.Last();
        Assert.Equal(ChatMessageKinds.Notice, notice.Kind);
        Assert.Contains("已清空", notice.Text);
        // 回滚检查点一并清空：/rewind 不再列出已无意义的轮次
        Assert.Empty(session.ListRewindCheckpoints());

        // 再发一轮：请求历史里不再包含清空前的对话
        await SendTurn(session, "清空后的问题");
        var history = _llm.LastHistory!;
        Assert.DoesNotContain(history, message => message.Text.Contains("清空前的问题"));
        Assert.Contains(history, message => message.Text.Contains("清空后的问题"));
    }

    [Fact]
    public async Task ClearThenRewindKeepsContextEmpty()
    {
        var session = _manager.ActiveSession!;
        await SendTurn(session, "清空前的旧对话");
        await SlashCommands.ExecuteAsync(session, "/clear");
        await SendTurn(session, "清空后的一轮");

        // 回滚掉清空后的一轮：检查点里的 policy 快照本身就带清空边界，上下文应回到空白，
        // 而不是把 conversation.jsonl 里清空前的旧对话重新装回
        var rewind = await SlashCommands.ExecuteAsync(session, "/rewind 1");
        Assert.True(rewind.Success);

        await SendTurn(session, "回滚后的新问题");
        var history = _llm.LastHistory!;
        Assert.DoesNotContain(history, message => message.Text.Contains("清空前的旧对话"));
        Assert.DoesNotContain(history, message => message.Text.Contains("清空后的一轮"));
        Assert.Contains(history, message => message.Text.Contains("回滚后的新问题"));
    }

    [Fact]
    public async Task PlatformHelpHidesDesktopOnlyCommands()
    {
        var session = _manager.ActiveSession!;

        var result = await SlashCommands.ExecuteAsync(session, "/help", fromPlatform: true);

        Assert.True(result.Success);
        Assert.Contains("/model", result.Message);
        Assert.DoesNotContain("/rewind", result.Message);
        Assert.Contains("桌面端", result.Message);
    }

    [Fact]
    public async Task ExecuteNeverTouchesDraft()
    {
        var session = _manager.ActiveSession!;

        // 草稿由界面提交命令时自行清空，宿主一概不碰：
        // 长命令（/compact）期间用户输入的新内容不能被命令成功后的回调冲掉。
        await session.SetDraftAsync("/nope");
        var failed = await SlashCommands.ExecuteAsync(session, "/nope");
        Assert.False(failed.Success);
        Assert.Equal("/nope", session.Snapshot.Draft);

        await session.SetDraftAsync("/hel");
        var succeeded = await SlashCommands.ExecuteAsync(session, "/help");
        Assert.True(succeeded.Success);
        Assert.Equal("/hel", session.Snapshot.Draft);
    }

    [Fact]
    public async Task ExecuteKeepsPlainDraftUntouched()
    {
        var session = _manager.ActiveSession!;
        await session.SetDraftAsync("写了一半的草稿");

        var result = await SlashCommands.ExecuteAsync(session, "/help");

        Assert.True(result.Success);
        Assert.Equal("写了一半的草稿", session.Snapshot.Draft);
    }

    [Fact]
    public void ArgumentKindWireNamesMatchReactContract()
    {
        // 与 contracts.ts 的 SlashCommandArgumentKind 字面量一一对应
        Assert.Equal("none", SlashCommandArgumentKind.None.WireName());
        Assert.Equal("model", SlashCommandArgumentKind.Model.WireName());
        Assert.Equal("text", SlashCommandArgumentKind.Text.WireName());

        // 目录里每条命令都映射得出线名：新增命令 / 新增参数类型时不会漏到界面
        foreach (var command in SlashCommandCatalog.All)
            Assert.Contains(command.Argument.WireName(), new[] { "none", "model", "text" });

        // 未定义的取值不会被静默映射成 none
        Assert.Throws<ArgumentOutOfRangeException>(() => ((SlashCommandArgumentKind)99).WireName());
    }

    [Fact]
    public async Task RewindWithoutCheckpointsIsSkipped()
    {
        var session = _manager.ActiveSession!;

        var result = await SlashCommands.ExecuteAsync(session, "/rewind");

        Assert.False(result.Success);
        Assert.True(result.Skipped);
        Assert.Contains("还没有检查点", result.Message);
    }

    [Fact]
    public async Task RewindWithoutArgumentListsNumberedCheckpoints()
    {
        var session = _manager.ActiveSession!;
        await SendTurn(session, "第一轮");

        var result = await SlashCommands.ExecuteAsync(session, "/rewind");

        Assert.False(result.Success);
        Assert.True(result.Skipped);
        Assert.Contains(" 1. ", result.Message);
        Assert.Contains("用法：/rewind", result.Message);
    }

    [Fact]
    public async Task ListRewindCheckpointsReturnsNumberedTargets()
    {
        var session = _manager.ActiveSession!;
        var turnTime = await SendTurn(session, "第一轮");
        var (_, checkpoint) = RecordFile(session, turnTime, "a.txt", "v1");

        var list = session.ListRewindCheckpoints();

        Assert.NotEmpty(list);
        Assert.Equal(1, list[0].Ordinal);
        Assert.Equal(checkpoint.Id, list[0].Id);
        // 候选标签显示该轮用户提问，时间与文件数退到说明里
        Assert.Contains("第一轮", list[0].Label);
        Assert.Contains("个文件", list[0].Detail);
    }

    [Fact]
    public async Task ListRewindCheckpointsShowsCollapsedUserText()
    {
        var session = _manager.ActiveSession!;
        await SendTurn(session, "  第一行\n\n第二行：一段很长很长的用户提问，用来验证候选标签会被折叠并截断  ");

        var item = Assert.Single(session.ListRewindCheckpoints());

        Assert.StartsWith("1. 第一行 第二行", item.Label);
        Assert.DoesNotContain("\n", item.Label);
        Assert.EndsWith("…", item.Label);
    }

    [Fact]
    public async Task RewindByOrdinalCutsConversationAndRestoresFiles()
    {
        var session = _manager.ActiveSession!;
        var turnTime = await SendTurn(session, "第一轮");
        var (file, _) = RecordFile(session, turnTime, "a.txt", "v1");
        WriteFile(file, "v2");

        var result = await SlashCommands.ExecuteAsync(session, "/rewind 1");

        Assert.True(result.Success);
        Assert.Equal("rewind", result.CommandName);
        Assert.Equal("v1", File.ReadAllText(file));
        Assert.DoesNotContain(session.Snapshot.Messages, message => message.Kind == ChatMessageKinds.User);
        // 被回滚的提问文本回填草稿
        Assert.Equal("第一轮", session.Snapshot.Draft);
    }

    [Fact]
    public async Task RewindByCheckpointIdMatchesOrdinal()
    {
        var session = _manager.ActiveSession!;
        var turnTime = await SendTurn(session, "第一轮");
        var (file, checkpoint) = RecordFile(session, turnTime, "a.txt", "v1");
        WriteFile(file, "v2");

        var result = await SlashCommands.ExecuteAsync(session, $"/rewind {checkpoint.Id}");

        Assert.True(result.Success);
        Assert.Equal("v1", File.ReadAllText(file));
    }

    [Fact]
    public async Task RewindWithUnknownArgumentFails()
    {
        var session = _manager.ActiveSession!;
        await SendTurn(session, "第一轮");

        var result = await SlashCommands.ExecuteAsync(session, "/rewind 99");

        Assert.False(result.Success);
        Assert.False(result.Skipped);
        Assert.Contains("输入 /rewind 查看可用编号", result.Message);
    }

    [Fact]
    public async Task RewindWithoutFileChangesStillCutsConversation()
    {
        var session = _manager.ActiveSession!;
        await SendTurn(session, "第一轮");

        var result = await SlashCommands.ExecuteAsync(session, "/rewind 1");

        Assert.True(result.Success);
        Assert.Contains("该轮没有改动文件", result.Message);
        Assert.DoesNotContain(session.Snapshot.Messages, message => message.Kind == ChatMessageKinds.User);
        Assert.Equal("第一轮", session.Snapshot.Draft);
    }

    [Fact]
    public async Task RewindLeavesFilesUntouchedWhenTurnIsMissing()
    {
        var session = _manager.ActiveSession!;
        var path = Path.Combine(_root, "a.txt");
        WriteFile(path, "v1");
        // 检查点指向对话里不存在的时间：应先校验截断目标，再决定是否改文件
        var checkpoint = new TurnCheckpoint(session.SessionDirectory,
            DateTimeOffset.Now.AddDays(-1));
        checkpoint.Record(path);
        WriteFile(path, "v2");

        var result = await session.RewindToCheckpointAsync(checkpoint.Id, null, CancellationToken.None);

        Assert.Equal(SessionRewindStatus.NotFound, result.Status);
        Assert.Equal("v2", File.ReadAllText(path));
    }

    [Fact]
    public async Task RewindIsRejectedWhenCommandComesFromPlatform()
    {
        var session = _manager.ActiveSession!;
        await SendTurn(session, "第一轮");

        var result = await SlashCommands.ExecuteAsync(session, "/rewind 1", fromPlatform: true);

        Assert.False(result.Success);
        Assert.Contains("桌面端", result.Message);
    }

    /// <summary>跑一轮真实对话，返回该轮用户消息的精确时间。</summary>
    private async Task<DateTimeOffset> SendTurn(ChatSession session, string text)
    {
        await session.SendAsync(text, null, CancellationToken.None);
        await session.WaitForIdleAsync();
        var user = session.Snapshot.Messages.Last(message => message.Kind == ChatMessageKinds.User);
        Assert.NotEqual(default, user.Time);
        return user.Time;
    }

    /// <summary>把文件写成 <paramref name="content" />，再以该轮时间记录一份带文件快照的检查点。</summary>
    private (string Path, TurnCheckpoint Checkpoint) RecordFile(
        ChatSession session, DateTimeOffset turnTime, string name, string content)
    {
        var path = Path.Combine(_root, name);
        WriteFile(path, content);

        // 同一轮只应有一个检查点：删掉本轮自动生成的那个（没有文件记录），
        // 让带文件快照的检查点成为该轮唯一的回滚目标，和生产环境的写入方式一致
        foreach (var stale in SessionCheckpoints.Load(session.SessionDirectory)
                     .Where(checkpoint => checkpoint.Manifest.TurnTime == turnTime))
            Directory.Delete(stale.Directory, recursive: true);

        var checkpoint = new TurnCheckpoint(session.SessionDirectory, turnTime);
        checkpoint.Record(path);
        return (path, checkpoint);
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private sealed class FakeLlm : ILlmChatService
    {
        /// <summary>最近一次发给模型的请求历史（用于断言上下文是否已清空）。</summary>
        public IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>? LastHistory { get; private set; }

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            ChatModelConfig model,
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> history,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
            IChatSession? session = null)
        {
            LastHistory = history;
            await Task.Yield();
            yield return new LlmTextDelta("ok");
        }

        public async IAsyncEnumerable<LlmStreamEvent> SummarizeAsync(
            ChatModelConfig model,
            IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> history,
            string instruction,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            yield return new LlmTextDelta("摘要");
        }
    }

    private sealed class FakeStatistics : IStatisticsService
    {
        public string UsageText => string.Empty;

        public UsageSnapshot Usage => default;

        public GlobalUsageSnapshot GlobalUsage => default;

        public void AddUsage(long inputTokens, long outputTokens, long cachedInputTokens)
        {
        }

        public void AddPoke()
        {
        }

        public void AddHeadPat()
        {
        }

        public void AddConversation()
        {
        }

        public IReadOnlyList<StatisticItem> Snapshot() => [];
    }
}
