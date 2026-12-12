// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.IO;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>文本文件结果的引用化：重读要与工具当时一致，文件改动后不能再冒充原文。</summary>
public sealed class ToolFileReferenceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "soufflepet-tool-ref-tests", Guid.NewGuid().ToString("N"));

    public ToolFileReferenceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // 测试目录偶尔被索引器占用：让系统自己清理
        }
    }

    [Fact]
    public void ReadRestoresSameTextAsToolRead()
    {
        var path = Path.Combine(_root, "notes.txt");
        File.WriteAllText(path, "第一行\n第二行\n第三行");
        var info = new FileInfo(path);

        var text = ToolFileReference.ReadText(info, 2, 1);
        Assert.NotNull(text);
        Assert.Contains("第二行", text!.Value.Text);
        Assert.DoesNotContain("第一行", text.Value.Text);
        Assert.Contains("第 2–2 行", text.Value.Text);

        var reference = new ChatToolRefState(
            path, 2, 1, info.Length, ToolFileReference.Hash(text.Value.Text));
        Assert.Equal(text.Value.Text, ToolFileReference.Read(reference));
    }

    [Fact]
    public void ChangedContentDropsReference()
    {
        // 长度变化：直接判为已改动
        var path = Path.Combine(_root, "changed.txt");
        File.WriteAllText(path, "原文");
        var info = new FileInfo(path);
        var text = ToolFileReference.ReadText(info, 1, 100);
        var reference = new ChatToolRefState(
            path, 1, 100, info.Length, ToolFileReference.Hash(text!.Value.Text));
        Assert.NotNull(ToolFileReference.Read(reference));

        File.AppendAllText(path, "追加");
        Assert.Null(ToolFileReference.Read(reference));

        // 长度与修改时间都不变、只改内容：必须靠内容哈希识别为已改动
        var sameSizePath = Path.Combine(_root, "same-size.txt");
        File.WriteAllText(sameSizePath, "abcd");
        var sameSize = new FileInfo(sameSizePath);
        var stamp = sameSize.LastWriteTimeUtc;
        var sameSizeText = ToolFileReference.ReadText(sameSize, 1, 100);
        var sameSizeRef = new ChatToolRefState(
            sameSizePath, 1, 100, sameSize.Length,
            ToolFileReference.Hash(sameSizeText!.Value.Text));

        File.WriteAllText(sameSizePath, "wxyz");
        File.SetLastWriteTimeUtc(sameSizePath, stamp);
        Assert.Null(ToolFileReference.Read(sameSizeRef));
    }

    [Fact]
    public void UnreadableReferenceUsesExplicitNotice()
    {
        // 文件在记录之后被删除：重读失败，调用方用统一提示代替过时正文
        var path = Path.Combine(_root, "gone.txt");
        File.WriteAllText(path, "会被删除的内容");
        var reference = new ChatToolRefState(
            path, 1, 100, new FileInfo(path).Length, ToolFileReference.Hash("会被删除的内容"));

        File.Delete(path);

        Assert.Null(ToolFileReference.Read(reference));
        Assert.Contains("未能还原", ToolFileReference.UnresolvedNotice, StringComparison.Ordinal);
    }
}
