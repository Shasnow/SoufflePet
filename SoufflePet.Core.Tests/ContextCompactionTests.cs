// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.AI;
using SoufflePet.Core.Models;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>上下文压缩的纯逻辑：水位判断、按 token 预算拆分、摘要挂载位置、压缩指令内容。</summary>
public sealed class ContextCompactionTests
{
    private static ChatMessage User(string text) => new(ChatRole.User, text);

    private static ChatMessage Assistant(string text) => new(ChatRole.Assistant, text);

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    [InlineData(100_000)]
    public void ShouldCompress_NeverTriggersWithoutWindow(int estimated)
    {
        // 窗口为 0（未设置）时永不触发
        Assert.False(ContextCompaction.ShouldCompress(estimated, 0));
    }

    [Fact]
    public void KeepTokens_IsTenPercentOfTheWindowWithAFloor()
    {
        Assert.Equal(13_107, ContextCompaction.KeepTokens(128 * 1024));
        Assert.Equal(6_553, ContextCompaction.KeepTokens(64 * 1024));
        // 窗口很小时留出下限，避免历史只剩一段摘要
        Assert.Equal(ContextCompaction.MinKeepTokens, ContextCompaction.KeepTokens(1024));
        Assert.Equal(0, ContextCompaction.KeepTokens(0));
    }

    [Fact]
    public void SplitIndex_IsZeroWhenEverythingFitsTheBudget()
    {
        List<ChatMessage> history = [User("q1"), Assistant("a1"), User("q2"), Assistant("a2")];

        // 没有可摘要的部分 → 0（调用方据此判定「无需压缩」）
        Assert.Equal(0, ContextCompaction.SplitIndex(history, 10_000));
    }

    [Fact]
    public void SplitIndex_KeepsOnlyTheTurnsWithinBudget()
    {
        // 第一轮巨大（约 25K token），预算 1K → 分界落在最后一轮提问上
        List<ChatMessage> history =
            [User(new string('a', 100_000)), Assistant("a1"), User("q2"), Assistant("a2")];

        var split = ContextCompaction.SplitIndex(history, 1_000);

        Assert.Equal(2, split);
        Assert.Equal(ChatRole.User, history[split].Role);
        Assert.StartsWith("q2", history[split].Text);
    }

    [Fact]
    public void SplitIndex_NeverCutsInsideATurn()
    {
        // 预算很小：分界仍落在用户消息上，工具调用与结果不会被拆散
        List<ChatMessage> history =
        [
            User("q1"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "read_file")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", new string('x', 40_000))]),
            Assistant("a1"),
            User("q2"),
            Assistant("a2"),
        ];

        var split = ContextCompaction.SplitIndex(history, 1_000);

        Assert.Equal(4, split);
        var tail = history.Skip(split).ToList();
        Assert.All(tail, message => Assert.NotEqual(ChatRole.Tool, message.Role));
    }

    [Fact]
    public void SplitIndex_KeepsTheLastTurnEvenWhenItAloneExceedsBudget()
    {
        // 单轮自身超预算时仍保留这一轮：拆掉本轮提问只会让请求本身不可用
        List<ChatMessage> history = [User("q1"), Assistant("a1"), User(new string('a', 100_000))];

        var split = ContextCompaction.SplitIndex(history, 1_000);

        Assert.Equal(2, split);
        Assert.Equal(ChatRole.User, history[split].Role);
    }

    [Fact]
    public void SplitIndex_ReturnsZeroWithoutUserMessages()
    {
        List<ChatMessage> history = [Assistant("只有助手消息")];

        Assert.Equal(0, ContextCompaction.SplitIndex(history, 1_000));
        Assert.Equal(0, ContextCompaction.SplitIndex([], 1_000));
    }

    [Fact]
    public void ShouldCompress_TriggersAtEightyPercent()
    {
        // 窗口 10000：80% = 8000，减去预留 4096 → 估算到 3904 时触发
        Assert.False(ContextCompaction.ShouldCompress(3903, 10000));
        Assert.True(ContextCompaction.ShouldCompress(3904, 10000));
        Assert.True(ContextCompaction.ShouldCompress(20000, 10000));
    }

    [Fact]
    public void EstimatedWaterline_TightensTheTriggerLine()
    {
        // 估算态按九成收紧：3904 → 3513，宁可晚一点压，也不要因估算虚高而误压
        Assert.Equal(3904, ContextCompaction.TriggerTokens(10000, counted: true));
        Assert.Equal(3513, ContextCompaction.TriggerTokens(10000, counted: false));

        Assert.False(ContextCompaction.ShouldCompress(3512, 10000, counted: false));
        Assert.True(ContextCompaction.ShouldCompress(3513, 10000, counted: false));
        // 实测态的触发线不受影响
        Assert.False(ContextCompaction.ShouldCompress(3513, 10000, counted: true));
    }

    [Fact]
    public void TriggerTokens_HonorsConfiguredRatio()
    {
        // 窗口 10000、触发水位 50% = 5000，减去预留 4096 → 904 时触发
        Assert.Equal(904, ContextCompaction.TriggerTokens(10000, 0.5, counted: true));
        // 估算态再按九成收紧：904 * 0.9 = 813.6 → 813
        Assert.Equal(813, ContextCompaction.TriggerTokens(10000, 0.5, counted: false));
        // 默认水位取自设置里的默认百分比，未配置时行为不变（单一来源）
        Assert.Equal(
            ContextCompaction.TriggerTokens(10000, counted: true),
            ContextCompaction.TriggerTokens(
                10000, SouffleSettings.DefaultCompactionTriggerPercent / 100.0, counted: true));
    }

    [Fact]
    public void ShouldCompress_HonorsConfiguredRatio()
    {
        // 窗口 10000、触发水位 50% = 5000，减预留 4096 → 904 时触发
        Assert.False(ContextCompaction.ShouldCompress(903, 10000, 0.5, counted: true));
        Assert.True(ContextCompaction.ShouldCompress(904, 10000, 0.5, counted: true));
        // 窗口未知（0）时永不触发
        Assert.False(ContextCompaction.ShouldCompress(100_000, 0, 0.5, counted: true));
    }

    [Fact]
    public void WrapSummary_UsesConversationSummaryTag()
    {
        var block = ContextCompaction.WrapSummary("  要点一\n要点二  ");

        Assert.StartsWith("<conversation_summary>", block);
        Assert.EndsWith("</conversation_summary>", block);
        Assert.Contains("要点一", block);
        Assert.DoesNotContain("  要点一", block);
    }

    [Fact]
    public void AttachSummary_PrependsToFirstUserMessage()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.Assistant, "开场白"),
            new(ChatRole.User, "原问题"),
            new(ChatRole.Assistant, "原回答"),
        ];

        var result = ContextCompaction.AttachSummary(history, "<conversation_summary>摘要</conversation_summary>");

        Assert.Equal(3, result.Count);
        Assert.Equal(ChatRole.Assistant, result[0].Role);
        Assert.Equal(ChatRole.User, result[1].Role);
        Assert.StartsWith("<system_reminder>", result[1].Text);
        Assert.True(
            result[1].Text.IndexOf("<system_reminder>") < result[1].Text.IndexOf("<conversation_summary>"));
        Assert.Contains("<conversation_summary>摘要</conversation_summary>", result[1].Text);
        Assert.Contains("原问题", result[1].Text);
        Assert.Equal("原回答", result[2].Text);
    }

    [Fact]
    public void AttachSummary_InsertsUserMessageWhenNoneExists()
    {
        List<ChatMessage> history = [new(ChatRole.Assistant, "只有助手消息")];

        var result = ContextCompaction.AttachSummary(history, "<conversation_summary>摘要</conversation_summary>");

        Assert.Equal(2, result.Count);
        Assert.Equal(ChatRole.User, result[0].Role);
        Assert.StartsWith("<system_reminder>", result[0].Text);
        Assert.True(
            result[0].Text.IndexOf("<system_reminder>") < result[0].Text.IndexOf("<conversation_summary>"));
        Assert.Contains("摘要", result[0].Text);
        Assert.Equal("只有助手消息", result[1].Text);
    }

    [Fact]
    public void AttachSummary_ReplacesExistingSummaryInsteadOfStacking()
    {
        // 同一轮内再次压缩时，首条用户消息上已经挂着旧摘要：新摘要应替换它，而不是层层叠加
        var withOld = ContextCompaction.AttachSummary(
            [User("原问题"), Assistant("原回答")],
            "<conversation_summary>旧摘要</conversation_summary>");

        var result = ContextCompaction.AttachSummary(withOld, "<conversation_summary>新摘要</conversation_summary>");

        var text = result[0].Text;
        Assert.Equal(1, text.Split("<conversation_summary>").Length - 1);
        Assert.DoesNotContain("旧摘要", text);
        Assert.Contains("新摘要", text);
        Assert.Contains("原问题", text);
    }

    [Fact]
    public void SplitForCompaction_FoldsEarlierToolRoundsOfTheOnlyTurnAndKeepsTheQuestion()
    {
        // 只剩当前这一轮、且它自身超预算：保留本轮提问 + 最近一段工具往返，早期工具结果折进摘要
        List<ChatMessage> history =
        [
            User("问题"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "read_file")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", new string('x', 40_000))]),
            new(ChatRole.Assistant, [new FunctionCallContent("c2", "read_file")]),
            new(ChatRole.Tool, [new FunctionResultContent("c2", new string('y', 40_000))]),
        ];

        var tail = ContextCompaction.SplitForCompaction(history, 15_000);

        Assert.NotNull(tail);
        Assert.Equal(ChatRole.User, tail![0].Role);
        Assert.Equal("问题", tail[0].Text);
        // 最近一段工具往返被保留，较早那段工具结果不再出现（已折进摘要）
        Assert.Contains(tail, message => message.Role == ChatRole.Assistant);
        Assert.Contains(tail, message => message.Role == ChatRole.Tool
            && message.Contents.OfType<FunctionResultContent>().Any(result => result.Result?.ToString() == new string('y', 40_000)));
        Assert.DoesNotContain(tail, message => message.Contents.OfType<FunctionResultContent>()
            .Any(result => result.Result?.ToString() == new string('x', 40_000)));
    }

    [Fact]
    public void SplitForCompaction_NeverStartsWithAToolResult()
    {
        List<ChatMessage> history =
        [
            User("问题"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "read_file")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", new string('x', 40_000))]),
            new(ChatRole.Assistant, [new FunctionCallContent("c2", "read_file")]),
            new(ChatRole.Tool, [new FunctionResultContent("c2", new string('y', 40_000))]),
        ];

        foreach (var budget in new[] { 100, 1_000, 5_000, 15_000, 30_000, 100_000 })
        {
            var tail = ContextCompaction.SplitForCompaction(history, budget);
            if (tail is null) continue;
            Assert.NotEqual(ChatRole.Tool, tail[0].Role);
        }
    }

    [Fact]
    public void SplitForCompaction_ReturnsNullWhenEverythingFits()
    {
        List<ChatMessage> history = [User("问题"), Assistant("回答")];

        Assert.Null(ContextCompaction.SplitForCompaction(history, 10_000));
    }

    [Fact]
    public void SplitForCompaction_KeepsNearestToolRoundWhenItAloneExceedsBudget()
    {
        // 最新的一段工具往返本身就比保留预算大：仍然保留它（否则最新结果丢失、无法继续），
        // 把更早的部分折进摘要，从而在轮内继续压缩。
        List<ChatMessage> history =
        [
            User("问题"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "read_file")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", new string('x', 40_000))]),
            new(ChatRole.Assistant, [new FunctionCallContent("c2", "read_file")]),
            new(ChatRole.Tool, [new FunctionResultContent("c2", new string('y', 40_000))]),
        ];

        var tail = ContextCompaction.SplitForCompaction(history, 1_000);

        Assert.NotNull(tail);
        Assert.Equal("问题", tail![0].Text);
        Assert.Contains(tail, message => message.Contents.OfType<FunctionResultContent>()
            .Any(result => result.Result?.ToString() == new string('y', 40_000)));
        Assert.DoesNotContain(tail, message => message.Contents.OfType<FunctionResultContent>()
            .Any(result => result.Result?.ToString() == new string('x', 40_000)));
    }

    [Fact]
    public void SplitForCompaction_KeepsTheQuestionWhenItAloneExceedsBudget()
    {
        // 提问自身就超出保留预算（用户粘贴超长内容，或提问上还挂着上次压缩的摘要块）：
        // 提问仍必须留在保留段开头，否则压缩后的请求里看不到用户原话。
        var question = new string('q', 40_000);
        List<ChatMessage> history =
        [
            User(question),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "read_file")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", new string('x', 40_000))]),
            new(ChatRole.Assistant, [new FunctionCallContent("c2", "read_file")]),
            new(ChatRole.Tool, [new FunctionResultContent("c2", new string('y', 40_000))]),
        ];

        var tail = ContextCompaction.SplitForCompaction(history, 1_000);

        Assert.NotNull(tail);
        Assert.Equal(ChatRole.User, tail![0].Role);
        Assert.Equal(question, tail[0].Text);
        // 更早的那段工具往返仍被折进摘要
        Assert.DoesNotContain(tail, message => message.Contents.OfType<FunctionResultContent>()
            .Any(result => result.Result?.ToString() == new string('x', 40_000)));
    }

    [Fact]
    public void AttachSummary_KeepsUserTextContainingTheSummaryTags()
    {
        // 用户自己粘贴了带同名标记的文本：这不是压缩产物，不能被当成旧摘要剥掉
        const string pasted = "请分析这段日志：\n<conversation_summary>旧</conversation_summary>\n日志结束";
        List<ChatMessage> history = [User(pasted), Assistant("原回答")];

        var result = ContextCompaction.AttachSummary(history, "<conversation_summary>新摘要</conversation_summary>");

        var text = result[0].Text;
        Assert.Contains("请分析这段日志：", text);
        Assert.Contains("日志结束", text);
        Assert.Contains("<conversation_summary>旧</conversation_summary>", text);
        Assert.Contains("新摘要", text);
    }
}
