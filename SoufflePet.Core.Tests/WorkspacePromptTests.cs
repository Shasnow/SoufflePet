// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>系统提示词的「工作区」块：按会话工作区读取 AGENTS.md 与 SOUFFLE.md。</summary>
public sealed class WorkspacePromptTests : IDisposable
{
    private readonly string _root = TempDirectory.Create("soufflepet-workspace-prompt-tests");

    public void Dispose() => TempDirectory.Delete(_root);

    private void Write(string name, string content) =>
        File.WriteAllText(Path.Combine(_root, name), content);

    private string Build()
    {
        using var scope = WorkspaceContext.Enter(_root);
        var builder = new StringBuilder();
        SystemPromptBuilder.BuildWorkspaceBlock(builder);
        return builder.ToString();
    }

    [Fact]
    public void LoadsAgentsThenSouffle()
    {
        Write("AGENTS.md", "项目约定：先跑构建再提交");
        Write("SOUFFLE.md", "项目记忆：发布用 pnpm 打包");

        var text = Build();

        Assert.Contains("## 工作区", text);
        Assert.Contains($"当前工作区：'{_root}'", text);
        Assert.Contains("以下是工作区内 AGENTS.md 的内容", text);
        Assert.Contains("以下是工作区内 SOUFFLE.md 的内容", text);
        Assert.Contains("项目约定：先跑构建再提交", text);
        Assert.Contains("项目记忆：发布用 pnpm 打包", text);
        // 约定在前、记忆在后
        Assert.True(text.IndexOf("AGENTS.md", StringComparison.Ordinal)
            < text.IndexOf("SOUFFLE.md", StringComparison.Ordinal));
    }

    [Fact]
    public void BlocksConcatenateToTheLegacyPrompt()
    {
        Write("AGENTS.md", "项目约定：先跑构建再提交");
        Write("SOUFFLE.md", "项目记忆：发布用 pnpm 打包");

        using var scope = WorkspaceContext.Enter(_root);
        var blocks = SystemPromptBuilder.BuildWorkspaceBlocks();

        // 分块只是取来源边界：拼起来必须与单串输出逐字节一致（前缀缓存依赖它）
        Assert.Equal(Build(), string.Concat(blocks.Select(block => block.Text)));
        Assert.Equal(["工作区", "AGENTS.md", "SOUFFLE.md"], blocks.Select(block => block.Name));
    }

    [Fact]
    public void LoadsSouffleWhenAgentsMissing()
    {
        Write("SOUFFLE.md", "项目记忆：只有这一份");

        var text = Build();

        Assert.Contains("项目记忆：只有这一份", text);
        Assert.DoesNotContain("以下是工作区内 AGENTS.md 的内容", text);
    }

    [Fact]
    public void MissingFilesOnlyEmitWorkspacePath()
    {
        var text = Build();

        Assert.Contains("## 工作区", text);
        Assert.Contains($"当前工作区：'{_root}'", text);
        Assert.DoesNotContain("AGENTS.md", text);
        Assert.DoesNotContain("SOUFFLE.md", text);
    }

    [Fact]
    public void BlankFileIsSkipped()
    {
        Write("AGENTS.md", "  \n\t\n");
        Write("SOUFFLE.md", "项目记忆：空白文件之外的内容");

        var text = Build();

        Assert.DoesNotContain("以下是工作区内 AGENTS.md 的内容", text);
        Assert.Contains("以下是工作区内 SOUFFLE.md 的内容", text);
        Assert.Contains("项目记忆：空白文件之外的内容", text);
    }
}
