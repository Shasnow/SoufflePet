// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.AI;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>上下文分项计量：系统块归类、工具聚合、文件与工具结果的归属、明细 Top-N 合并。</summary>
public sealed class PromptCompositionTests
{
    private static PromptCompositionResult Build(
        IReadOnlyList<PromptBlock> blocks,
        IReadOnlyList<ChatMessage> history,
        IReadOnlyList<AITool>? tools = null) =>
        PromptComposition.Build(new PromptCompositionInput(blocks, tools ?? [], history));

    private static PromptPart Part(PromptCompositionResult result, string kind) =>
        result.Parts.First(part => part.Kind == kind);

    [Fact]
    public void SystemBlocksKeepTheirOwnKinds()
    {
        var result = Build(
            [
                new PromptBlock(ContextPartKinds.System, "人设", new string('a', 400)),
                new PromptBlock(ContextPartKinds.Skills, "技能清单", new string('c', 400)),
                new PromptBlock(ContextPartKinds.Memory, "AGENTS.md", new string('b', 400)),
            ],
            []);

        // 输出顺序固定：系统 → 工具 → 技能 → 记忆 → 对话 → 文件 → 结果
        Assert.Equal(
            [ContextPartKinds.System, ContextPartKinds.Skills, ContextPartKinds.Memory],
            result.Parts.Select(part => part.Kind));
        Assert.Equal("人设", Part(result, ContextPartKinds.System).Items[0].Name);
        Assert.Equal("AGENTS.md", Part(result, ContextPartKinds.Memory).Items[0].Name);
        Assert.Equal(result.Parts.Sum(part => part.Tokens), result.Estimate);
    }

    [Fact]
    public void ToolsWithTheSameSourceAreGroupedIntoOneItem()
    {
        var tools = new AITool[]
        {
            AIFunctionFactory.Create(() => "ok", "read_file", "读取文件"),
            AIFunctionFactory.Create(() => "ok", "pwsh", "执行命令"),
            AIFunctionFactory.Create(() => "ok", "github__search", "搜索仓库"),
            AIFunctionFactory.Create(() => "ok", "github__issue", "查看 issue"),
        };

        var result = Build([], [], tools);

        var tools0 = Part(result, ContextPartKinds.Tools);
        Assert.True(tools0.Tokens > 0);
        var github = tools0.Items.Single(item => item.Name == "github");
        Assert.Equal(2, github.Count);
        Assert.Equal("github", github.Tag);
        Assert.Contains(tools0.Items, item => item.Name == "read_file");
        Assert.Contains(tools0.Items, item => item.Name == "pwsh");
    }

    [Fact]
    public void FileResultsGoToFilesAndOtherResultsToResults()
    {
        var readCall = "call-read";
        var shellCall = "call-shell";
        List<ChatMessage> history =
        [
            new(ChatRole.User, "看一下这个文件"),
            new(ChatRole.Assistant,
            [
                new FunctionCallContent(readCall, "read_file",
                    new Dictionary<string, object?> { ["path"] = "src/Chat.cs" }),
            ]),
            new(ChatRole.Tool, [new FunctionResultContent(readCall, new string('x', 400))]),
            new(ChatRole.Assistant,
            [
                new FunctionCallContent(shellCall, "pwsh",
                    new Dictionary<string, object?> { ["command"] = "dotnet test" }),
            ]),
            new(ChatRole.Tool, [new FunctionResultContent(shellCall, new string('y', 400))]),
        ];

        var result = Build([], history);

        Assert.Equal("src/Chat.cs", Part(result, ContextPartKinds.Files).Items[0].Name);
        Assert.Contains(Part(result, ContextPartKinds.Results).Items, item => item.Name == "pwsh");
        // 文件结果不再重复算进工具结果
        Assert.DoesNotContain(Part(result, ContextPartKinds.Results).Items, item => item.Name == "read_file");
    }

    [Fact]
    public void ChatItemsAreGroupedByUserTurn()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, new string('u', 400)),
            new(ChatRole.Assistant, new string('a', 400)),
            new(ChatRole.User, new string('v', 400)),
        ];

        var result = Build([], history);
        var chat = Part(result, ContextPartKinds.Chat);

        Assert.Equal(["turn 1", "turn 2"], chat.Items.Select(item => item.Name));
    }

    [Fact]
    public void LongItemListsAreMergedIntoOther()
    {
        // 30 个块各成一条明细：保留最大的 24 条，其余并成一条 other
        var blocks = Enumerable.Range(0, 30)
            .Select(index => new PromptBlock(ContextPartKinds.Memory, $"file-{index}.md", new string('m', 4 * (index + 1))))
            .ToList();

        var result = Build(blocks, []);
        var memory = Part(result, ContextPartKinds.Memory);
        var other = memory.Items[^1];

        Assert.Equal(25, memory.Items.Count);
        Assert.Equal("other", other.Name);
        Assert.Equal(6, other.Count);
        Assert.Equal(memory.Tokens, memory.Items.Sum(item => item.Tokens));
    }

    [Fact]
    public void EmptyHistoryStillReportsSystemAndTools()
    {
        var result = Build([new PromptBlock(ContextPartKinds.System, "人设", "hello")], []);

        Assert.Single(result.Parts);
        Assert.Equal(ContextPartKinds.System, result.Parts[0].Kind);
        Assert.True(result.Estimate > 0);
    }
}
