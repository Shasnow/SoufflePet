// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>Conversation 模块：TranscriptStore（对话记录）、ConversationStateStore（策略/摘要/水位）、MemoryProfile（长期档案）。</summary>
public sealed class ConversationStoreTests : IDisposable
{
    private readonly string _root = TempDirectory.Create("soufflepet-core-tests");

    private TranscriptStore NewTranscript() => new(_root, "conversations.jsonl");
    private ConversationStateStore NewState() => new(_root);
    private MemoryProfile NewProfile(bool enabled = true) =>
        new(new SouffleSettings { ChatMemoryEnabled = enabled }, Path.Combine(_root, "memory.json"));

    [Fact]
    public void WritesReadsAndReloadsTurns()
    {
        var transcript = NewTranscript();
        transcript.AddTurn(TranscriptRoles.User, "  hello  ", requestText: "hello\n[time]");
        transcript.AddTurn(TranscriptRoles.Assistant, "hi", reasoning: "think",
            inputTokens: 10, outputTokens: 2, cachedInputTokens: 8, model: "p/m");

        var turns = transcript.RecentTurns(10, includeTools: true);
        Assert.Equal(2, turns.Count);
        Assert.Equal("hello", turns[0].Text);
        Assert.Equal("hello\n[time]", turns[0].RequestText);
        Assert.Equal("think", turns[1].Reasoning);
        Assert.Equal(10, turns[1].InputTokens);

        var reloaded = NewTranscript();
        Assert.Equal(2, reloaded.RecentTurns(10).Count);
    }

    [Fact]
    public void PagesTurnsBeforeCursor()
    {
        var transcript = NewTranscript();
        var baseTime = DateTimeOffset.Now.AddMinutes(-10);
        for (var i = 0; i < 5; i++)
        {
            var time = baseTime.AddMinutes(i);
            transcript.AddTurn(TranscriptRoles.User, $"q{i}", time: time);
            transcript.AddTurn(TranscriptRoles.Assistant, $"a{i}", time: time);
        }

        // 游标是 q4 的时间：只取更早的记录，且页首对齐到用户轮
        var first = transcript.ReadTurnsBefore(baseTime.AddMinutes(4), 4, includeTools: true);
        Assert.True(first.HasMore);
        Assert.Equal(["q2", "a2", "q3", "a3"], first.Turns.Select(turn => turn.Text));

        var rest = transcript.ReadTurnsBefore(baseTime.AddMinutes(2), 10, includeTools: true);
        Assert.False(rest.HasMore);
        Assert.Equal(["q0", "a0", "q1", "a1"], rest.Turns.Select(turn => turn.Text));
    }

    [Fact]
    public void ReadsRecentTurnsFromDiskWithoutPreload()
    {
        var transcript = NewTranscript();
        for (var i = 0; i < 3; i++)
        {
            transcript.AddTurn(TranscriptRoles.User, $"q{i}");
            transcript.AddTurn(TranscriptRoles.Assistant, $"a{i}");
        }

        // 新实例不预载历史，但仍要能按页读到磁盘内容
        var reloaded = NewTranscript();
        var page = reloaded.ReadRecentTurns(int.MaxValue, 4);
        Assert.True(page.HasMore);
        Assert.Equal(["q1", "a1", "q2", "a2"], page.Turns.Select(turn => turn.Text));
    }

    [Fact]
    public void ReadsNoTurnsWhenWindowIsZero()
    {
        var transcript = NewTranscript();
        transcript.AddTurn(TranscriptRoles.User, "q0");
        transcript.AddTurn(TranscriptRoles.Assistant, "a0");
        transcript.AddTurn(TranscriptRoles.User, "q1");
        transcript.AddTurn(TranscriptRoles.Assistant, "a1");

        // 0 轮窗口必须返回空页，不能残留孤立助手消息
        var page = transcript.ReadRecentTurns(0, 100, includeTools: true);
        Assert.Empty(page.Turns);
        Assert.False(page.HasMore);
    }

    [Fact]
    public void FindsUserTurnTextsInSingleScan()
    {
        var transcript = NewTranscript();
        var baseTime = DateTimeOffset.Now.AddMinutes(-10);
        for (var i = 0; i < 3; i++)
        {
            var time = baseTime.AddMinutes(i);
            transcript.AddTurn(TranscriptRoles.User, $"q{i}", time: time);
            transcript.AddTurn(TranscriptRoles.Assistant, $"a{i}", time: time);
        }

        var missing = baseTime.AddMinutes(99);
        var texts = transcript.FindUserTurnTexts([baseTime.AddMinutes(2), baseTime, missing, baseTime]);

        Assert.Equal(2, texts.Count);
        Assert.Equal("q2", texts[baseTime.AddMinutes(2)]);
        Assert.Equal("q0", texts[baseTime]);
        Assert.False(texts.ContainsKey(missing));
    }

    [Fact]
    public void ReturnsEmptyHistoryWhenConversationFileLocked()
    {
        var transcript = NewTranscript();
        transcript.AddTurn(TranscriptRoles.User, "q");
        var path = Path.Combine(_root, "conversations.jsonl");

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Empty(transcript.RecentTurns(10, includeTools: true));
        }

        // 文件恢复可读后，下一次读取应正常返回磁盘内容
        Assert.Single(transcript.RecentTurns(10));
    }

    [Fact]
    public void SavesAndReloadsContextSummary()
    {
        var state = NewState();
        Assert.Null(state.Summary);

        state.SaveSummary("<conversation_summary>\n要点\n</conversation_summary>");
        Assert.Contains("要点", state.Summary);

        var reloaded = NewState();
        Assert.Contains("要点", reloaded.Summary);

        reloaded.ClearSummary();
        Assert.Null(reloaded.Summary);
        Assert.Null(NewState().Summary);
    }

    [Fact]
    public void RestoresContextPolicyAndUsage()
    {
        var state = NewState();
        state.SaveContextPolicy(new ContextPolicy(StartTurn: 3, SummaryCoversThroughTurn: 5));
        state.SaveContextUsage(2048, 1800);

        Assert.Equal(new ContextPolicy(3, 5), state.ContextPolicy);
        Assert.Equal(2048, state.ContextInputTokens);

        var reloaded = NewState();
        Assert.Equal(new ContextPolicy(3, 5), reloaded.ContextPolicy);
        Assert.Equal(2048, reloaded.ContextInputTokens);

        reloaded.ClearContext(7);
        var cleared = NewState();
        // 清空后从第 7 轮之后开始、摘要不再覆盖任何轮次；水位一并清掉
        Assert.Equal(new ContextPolicy(7, 0), cleared.ContextPolicy);
        Assert.Null(cleared.ContextInputTokens);
    }

    [Fact]
    public void SaveContextUsageWritesMeasuredAndEstimateTogether()
    {
        var state = NewState();
        state.SaveContextUsage(4096, 3000);

        var reloaded = NewState();
        Assert.Equal(4096, reloaded.ContextInputTokens);
        Assert.Equal(3000, reloaded.ContextEstimateAtCount);

        reloaded.SaveContextUsage(null, 3000);
        var cleared = NewState();
        Assert.Null(cleared.ContextInputTokens);
        Assert.Null(cleared.ContextEstimateAtCount);
    }

    [Fact]
    public void SaveContextUsagePersistsPartsForRestart()
    {
        var state = NewState();
        var parts = new List<PromptPart>
        {
            new(ContextPartKinds.System, 900, [new PromptPartItem("AGENTS.md", "工作区", 900)]),
            new(ContextPartKinds.Chat, 300, [new PromptPartItem("对话历史", null, 300, Count: 3)]),
        };
        state.SaveContextUsage(1024, 1000, parts);

        var reloaded = NewState();
        Assert.NotNull(reloaded.ContextParts);
        var restored = reloaded.ContextParts!;
        Assert.Equal(2, restored.Count);
        Assert.Equal(ContextPartKinds.System, restored[0].Kind);
        Assert.Equal(900, restored[0].Tokens);
        Assert.Equal("AGENTS.md", Assert.Single(restored[0].Items).Name);
        Assert.Equal("工作区", restored[0].Items[0].Tag);
        Assert.Equal(3, restored[1].Items[0].Count);

        reloaded.SaveContextUsage(null, 1000);
        Assert.Null(NewState().ContextParts);
    }

    [Fact]
    public void SummaryCoversAreClampedWhenRollingBack()
    {
        var state = NewState();
        state.SaveSummary("要点");
        state.SaveContextPolicy(new ContextPolicy(StartTurn: 0, SummaryCoversThroughTurn: 2));

        // 摘要覆盖前 2 轮：剩余轮次不少于覆盖范围时保留，否则失效
        Assert.Equal(2, state.ContextPolicy.Clamp(2).SummaryCoversThroughTurn);
        Assert.Equal(2, state.ContextPolicy.Clamp(3).SummaryCoversThroughTurn);
        Assert.Equal(0, state.ContextPolicy.Clamp(1).SummaryCoversThroughTurn);

        var reloaded = NewState();
        Assert.Equal(2, reloaded.ContextPolicy.SummaryCoversThroughTurn);

        reloaded.ClearSummary();
        var cleared = NewState();
        Assert.Equal(0, cleared.ContextPolicy.SummaryCoversThroughTurn);
        Assert.Null(cleared.Summary);
    }

    [Fact]
    public void RemembersAndForgetsProfileEntries()
    {
        var profile = NewProfile();
        Assert.Contains("已记住", profile.Remember("称呼", "舒芙蕾"));

        var block = new StringBuilder();
        profile.BuildMemoryBlock(block);
        Assert.Contains("舒芙蕾", block.ToString());
        Assert.Contains("remember/forget", block.ToString());

        Assert.Contains("已删除", profile.Forget("称呼"));
        var after = new StringBuilder();
        profile.BuildMemoryBlock(after);
        Assert.DoesNotContain("舒芙蕾", after.ToString());
    }

    [Fact]
    public void InjectsMemoryInstructionsEvenWhenProfileIsEmpty()
    {
        var profile = NewProfile();
        var block = new StringBuilder();
        profile.BuildMemoryBlock(block);

        var text = block.ToString();
        Assert.Contains("## 记忆系统", text);
        Assert.Contains("remember/forget", text);
        Assert.Contains("隐私与记忆使用规则", text);
        Assert.DoesNotContain("### 长期记忆", text);

        var disabled = NewProfile(enabled: false);
        var off = new StringBuilder();
        disabled.BuildMemoryBlock(off);
        Assert.Equal(string.Empty, off.ToString());
    }

    [Fact]
    public void ReadContextTurnsAlignsTruncatedHeadToUserTurn()
    {
        var transcript = NewTranscript();
        for (var i = 0; i < 3; i++)
        {
            transcript.AddTurn(TranscriptRoles.User, $"q{i}");
            transcript.AddTurn(TranscriptRoles.Assistant, $"a{i}");
        }

        // 只保留尾部 5 条时会截到助手消息开头：应继续裁到下一个用户轮起点
        var turns = transcript.ReadContextTurns(0, 5, includeTools: true);
        Assert.Equal(["q1", "a1", "q2", "a2"], turns.Select(turn => turn.Text));
    }

    [Fact]
    public void EditsProfileEntriesFromSettingsApi()
    {
        var profile = NewProfile();

        profile.UpsertProfileEntry("称呼", "老板");
        var entries = profile.ProfileEntries();
        Assert.Single(entries);
        Assert.Equal("老板", entries[0].Value);

        // 同键覆盖，而不是新增一条
        profile.UpsertProfileEntry("称呼", "老板娘");
        entries = profile.ProfileEntries();
        Assert.Single(entries);
        Assert.Equal("老板娘", entries[0].Value);

        // 给 previousKey 时改名：旧条目被删掉，不会留下两份
        profile.UpsertProfileEntry("昵称", "老板娘", previousKey: "称呼");
        entries = profile.ProfileEntries();
        Assert.Single(entries);
        Assert.Equal("昵称", entries[0].Key);

        Assert.True(profile.DeleteProfileEntry("昵称"));
        Assert.Empty(profile.ProfileEntries());
        Assert.False(profile.DeleteProfileEntry("昵称"));

        profile.UpsertProfileEntry("常用语言", "中文");
        profile.ClearProfile();
        Assert.Empty(profile.ProfileEntries());
    }

    [Fact]
    public void EditsProfileEvenWhenMemoryDisabled()
    {
        var profileMemory = NewProfile(enabled: false);

        // 关闭记忆只停止注入，设置页仍可查看与编辑
        profileMemory.UpsertProfileEntry("称呼", "老板");
        Assert.Single(profileMemory.ProfileEntries());

        var block = new StringBuilder();
        profileMemory.BuildMemoryBlock(block);
        Assert.DoesNotContain("老板", block.ToString());
    }

    [Fact]
    public void SkipsCorruptJsonLines()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "conversations.jsonl"),
            "not-json" + Environment.NewLine +
            "{\"Role\":\"user\",\"Text\":\"ok\",\"Time\":\"2026-11-05T10:00:00+08:00\"}" + Environment.NewLine);

        var transcript = NewTranscript();
        var turns = transcript.RecentTurns(10);
        Assert.Single(turns);
        Assert.Equal("ok", turns[0].Text);
    }

    public void Dispose() => TempDirectory.Delete(_root);
}
