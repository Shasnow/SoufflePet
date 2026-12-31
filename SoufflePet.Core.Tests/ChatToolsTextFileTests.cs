// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.IO;
using System.Text;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>编辑工具的文本读取：编码/BOM 必须保留，非 UTF 文本与二进制要拒绝。</summary>
public sealed class ChatToolsTextFileTests : IDisposable
{
    private readonly string _root = TempDirectory.Create("soufflepet-text-tests");

    public void Dispose() => TempDirectory.Delete(_root);

    [Fact]
    public void Utf8BomIsPreservedWhenWritingBack()
    {
        var path = Path.Combine(_root, "utf8-bom.txt");
        var payload = Encoding.UTF8.GetBytes("你好\r\n第二行");
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. payload]);

        Assert.True(ChatTools.TryReadTextFile(path, out var text, out var encoding, out var error));
        Assert.Equal(string.Empty, error);
        Assert.Equal("你好\r\n第二行", text);
        Assert.True(HasUtf8Bom(encoding.GetPreamble()));

        ChatTools.WriteTextFile(path, "改过的内容", encoding);
        var bytes = File.ReadAllBytes(path);
        Assert.True(HasUtf8Bom(bytes));
        Assert.Equal("改过的内容", Encoding.UTF8.GetString(bytes.AsSpan(3)));
    }

    [Fact]
    public void Utf16BomIsPreservedWhenWritingBack()
    {
        var path = Path.Combine(_root, "utf16.txt");
        File.WriteAllText(path, "a\r\nb", Encoding.Unicode);

        Assert.True(ChatTools.TryReadTextFile(path, out var text, out var encoding, out var error));
        Assert.Equal(string.Empty, error);
        Assert.Equal("a\r\nb", text);
        Assert.Equal(new byte[] { 0xFF, 0xFE }, encoding.GetPreamble());

        ChatTools.WriteTextFile(path, "改", encoding);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal((byte)0xFF, bytes[0]);
        Assert.Equal((byte)0xFE, bytes[1]);
        Assert.Equal("改", Encoding.Unicode.GetString(bytes.AsSpan(2)));
    }

    [Fact]
    public void Utf8WithoutBomStaysWithoutBom()
    {
        var path = Path.Combine(_root, "utf8-no-bom.txt");
        File.WriteAllText(path, "abc", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        Assert.True(ChatTools.TryReadTextFile(path, out var text, out var encoding, out var error));
        Assert.Equal(string.Empty, error);
        Assert.Equal("abc", text);
        Assert.Empty(encoding.GetPreamble());

        ChatTools.WriteTextFile(path, "改", encoding);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal("改", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void InvalidUtf8IsRejected()
    {
        var path = Path.Combine(_root, "gbk.txt");
        File.WriteAllBytes(path, [0x41, 0x80, 0x42]);

        Assert.False(ChatTools.TryReadTextFile(path, out _, out _, out var error));
        Assert.Contains("UTF-8", error);
    }

    [Fact]
    public void AtomicWriteReplacesTarget()
    {
        var path = Path.Combine(_root, "atomic.txt");
        File.WriteAllText(path, "old", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        ChatTools.WriteTextFile(path, "new", new UTF8Encoding(false));

        Assert.Equal("new", File.ReadAllText(path));

        // 再次替换沿用同一条原子写路径
        ChatTools.WriteTextFile(path, "newer", new UTF8Encoding(false));
        Assert.Equal("newer", File.ReadAllText(path));
    }

    [Fact]
    public void AtomicWriteCreatesNewFile()
    {
        var path = Path.Combine(_root, "brand-new.txt");

        ChatTools.WriteTextFile(path, "new", new UTF8Encoding(false));

        Assert.True(File.Exists(path));
        Assert.Equal("new", File.ReadAllText(path));
    }

    [Fact]
    public void BinaryFileIsRejected()
    {
        var path = Path.Combine(_root, "binary.dat");
        File.WriteAllBytes(path, [0x41, 0x00, 0x42]);

        Assert.False(ChatTools.TryReadTextFile(path, out _, out _, out var error));
        Assert.Contains("NUL", error);
    }

    [Fact]
    public void CrlfFileMatchesLfOldStringAndKeepsCrlf()
    {
        var text = "第一行\r\n第二行\r\n第三行";

        var count = ChatTools.ReplaceIgnoringLineEndings(
            text, "第二行\n第三行", "第二行\n新第三行", false, out var updated);

        Assert.Equal(1, count);
        Assert.Equal("第一行\r\n第二行\r\n新第三行", updated);
    }

    [Fact]
    public void LfFileMatchesCrlfOldStringAndKeepsLf()
    {
        var text = "a\nb\nc";

        var count = ChatTools.ReplaceIgnoringLineEndings(
            text, "a\r\nb", "a\r\nx", false, out var updated);

        Assert.Equal(1, count);
        Assert.Equal("a\nx\nc", updated);
    }

    [Fact]
    public void ReplaceAllIgnoresLineEndingsAndKeepsOriginalStyle()
    {
        var text = "x\r\ny\r\nx\r\ny";

        var count = ChatTools.ReplaceIgnoringLineEndings(
            text, "x\ny", "z", true, out var updated);

        Assert.Equal(2, count);
        Assert.Equal("z\r\nz", updated);
    }

    [Fact]
    public void GrepFindsMatchesGroupedByFileWithLineNumbers()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "first\r\nneedle here\r\n", new UTF8Encoding(false));
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllText(
            Path.Combine(_root, "sub", "b.cs"),
            "class B { }\r\n// needle again\r\n",
            new UTF8Encoding(false));

        var report = ChatTools.GrepIn(_root, null, "needle", null, 250);

        Assert.Contains("找到 2 条匹配", report);
        Assert.Contains("a.txt:", report);
        Assert.Contains("2: needle here", report);
        Assert.Contains(Path.Combine("sub", "b.cs") + ":", report);
        Assert.Contains("2: // needle again", report);
    }

    [Fact]
    public void GrepScansFilesLargerThanOneMegabyte()
    {
        // 旧实现会跳过 1 MiB 以上的文件；现在应能搜到尾部标记
        var filler = new string('a', 1_200_000);
        File.WriteAllText(Path.Combine(_root, "big.txt"), filler + "\nneedle-big\n", new UTF8Encoding(false));

        var report = ChatTools.GrepIn(_root, null, "needle-big", null, 250);

        Assert.Contains("找到 1 条匹配", report);
        Assert.Contains("big.txt", report);
    }

    [Fact]
    public void GrepReadsUtf16TextFile()
    {
        File.WriteAllText(Path.Combine(_root, "u16.txt"), "第一行\r\nneedle-utf16", Encoding.Unicode);

        var report = ChatTools.GrepIn(_root, null, "needle-utf16", null, 250);

        Assert.Contains("找到 1 条匹配", report);
        Assert.Contains("u16.txt", report);
    }

    [Fact]
    public void GrepSkipsLargeBinaryFileWithNulBytes()
    {
        // 流式读取时遇到 NUL 即判定为二进制，整个文件不会读进内存
        var bytes = new byte[2_000_000];
        bytes[0] = (byte)'M';
        File.WriteAllBytes(Path.Combine(_root, "big.bin"), bytes);

        var report = ChatTools.GrepIn(_root, null, "M", null, 250);

        Assert.DoesNotContain("big.bin", report);
    }

    [Fact]
    public void GrepSupportsRegexIncludeGlobAndBraceExpansion()
    {
        File.WriteAllText(Path.Combine(_root, "one.cs"), "alpha\nbeta\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_root, "two.txt"), "alpha\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_root, "three.tsx"), "alpha\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_root, "four.js"), "alpha\n", new UTF8Encoding(false));

        var cs = ChatTools.GrepIn(_root, null, "^alpha$", "*.cs", 250);
        Assert.Contains("one.cs", cs);
        Assert.DoesNotContain("two.txt", cs);

        var joined = ChatTools.GrepIn(_root, null, "^alp\\w+$", "*.{js,tsx}", 250);
        Assert.Contains("three.tsx", joined);
        Assert.Contains("four.js", joined);
        Assert.DoesNotContain("two.txt", joined);
        Assert.DoesNotContain("one.cs", joined);
    }

    [Fact]
    public void GrepLimitsResultsAndSavesCompleteList()
    {
        var content = string.Join('\n', Enumerable.Range(1, 300).Select(index => $"hit {index}"));
        File.WriteAllText(Path.Combine(_root, "many.txt"), content, new UTF8Encoding(false));

        var outputDirectory = TempDirectory.Create("soufflepet-grep-tests");
        try
        {
            var report = ChatTools.GrepIn(_root, null, "hit", null, 250, outputDirectory);

            Assert.Contains("找到 300 条匹配", report);
            Assert.Contains("返回前 250 条", report);
            Assert.Contains("250: hit 250", report);
            Assert.DoesNotContain("251: hit 251", report);

            var saved = Assert.Single(Directory.GetFiles(outputDirectory));
            Assert.Contains($"已保存到 {saved}", report);

            var lines = File.ReadAllLines(saved);
            Assert.Equal(301, lines.Length); // 文件头 + 300 条匹配
            Assert.Equal("many.txt:", lines[0]);
            Assert.Equal("1: hit 1", lines[1]);
            Assert.Equal("300: hit 300", lines[^1]);
        }
        finally
        {
            TempDirectory.Delete(outputDirectory);
        }
    }

    [Fact]
    public void GlobMatchesByNameAndPathIncludingHiddenFiles()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src", "deep"));
        File.WriteAllText(Path.Combine(_root, "a.cs"), "x", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_root, "b.txt"), "x", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_root, "src", "c.cs"), "x", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_root, "src", "deep", "d.cs"), "x", new UTF8Encoding(false));

        var hidden = Path.Combine(_root, ".env");
        File.WriteAllText(hidden, "x", new UTF8Encoding(false));
        File.SetAttributes(hidden, FileAttributes.Hidden);

        // 不含 / 的模式按文件名匹配任意深度
        var byName = ChatTools.GlobIn(_root, "*.cs", 100);
        Assert.Contains("a.cs", byName);
        Assert.Contains(Path.Combine("src", "c.cs"), byName);
        Assert.Contains(Path.Combine("src", "deep", "d.cs"), byName);
        Assert.DoesNotContain("b.txt", byName);

        // 含 / 的模式锚定相对路径，** 可跨目录（含零层目录）
        var byPath = ChatTools.GlobIn(_root, "src/**/*.cs", 100);
        Assert.Contains(Path.Combine("src", "c.cs"), byPath);
        Assert.Contains(Path.Combine("src", "deep", "d.cs"), byPath);
        Assert.DoesNotContain("a.cs", byPath);

        // * 搜索整棵树，隐藏文件也要包含
        var all = ChatTools.GlobIn(_root, "*", 100);
        Assert.Contains(".env", all);
        Assert.Contains("b.txt", all);
        Assert.Contains(Path.Combine("src", "deep", "d.cs"), all);
    }

    [Fact]
    public void GlobOrdersByModificationTimeAndSavesCompleteList()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var index = 0; index < 120; index++)
        {
            var file = Path.Combine(_root, $"f{index:D3}.txt");
            File.WriteAllText(file, "x", new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(file, start.AddMinutes(index));
        }

        var outputDirectory = TempDirectory.Create("soufflepet-glob-tests");
        try
        {
            var report = ChatTools.GlobIn(_root, "*.txt", 100, outputDirectory);

            Assert.Contains("找到 120 个文件", report);
            Assert.Contains("f119.txt", report);
            Assert.DoesNotContain("f000.txt", report);

            var saved = Assert.Single(Directory.GetFiles(outputDirectory));
            Assert.Contains($"已保存到 {saved}", report);

            var lines = File.ReadAllLines(saved);
            Assert.Equal(120, lines.Length);
            Assert.Equal("f119.txt", lines[0]);
            Assert.Equal("f000.txt", lines[^1]);
        }
        finally
        {
            TempDirectory.Delete(outputDirectory);
        }
    }

    [Fact]
    public void GrepIsCaseSensitiveUnlessInlineOption()
    {
        File.WriteAllText(Path.Combine(_root, "case.txt"), "Needle\nneedle\n", new UTF8Encoding(false));

        var exact = ChatTools.GrepIn(_root, null, "needle", null, 250);
        Assert.Contains("找到 1 条匹配", exact);
        Assert.Contains("2: needle", exact);

        var ignoreCase = ChatTools.GrepIn(_root, null, "(?i)needle", null, 250);
        Assert.Contains("找到 2 条匹配", ignoreCase);
    }

    [Fact]
    public void GrepKeepsPatternWhitespaceAndRejectsInvalidRegex()
    {
        File.WriteAllText(Path.Combine(_root, "indent.txt"), "    indented\nother\n", new UTF8Encoding(false));

        // 模式不再 Trim：首尾空格是有意义的匹配条件
        Assert.Contains("1:     indented", ChatTools.GrepIn(_root, null, "^    indented$", null, 250));

        Assert.Contains("正则表达式无效", ChatTools.GrepIn(_root, null, "Console.WriteLine(", null, 250));
    }

    [Fact]
    public void GrepSearchesSingleFileAndReportsScannedCount()
    {
        var file = Path.Combine(_root, "only.txt");
        File.WriteAllText(file, "alpha\nbeta\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_root, "skipped.txt"), "alpha\n", new UTF8Encoding(false));

        var single = ChatTools.GrepIn(_root, file, "beta", null, 250);
        Assert.Contains("找到 1 条匹配", single);
        Assert.Contains("only.txt:", single);
        Assert.DoesNotContain("skipped.txt", single);

        // 没有命中时回报扫描规模，避免模型把「没扫到」当成「不存在」
        var none = ChatTools.GrepIn(_root, null, "nowhere", null, 250);
        Assert.Contains("没有找到", none);
        Assert.Contains("已扫描 2 个文件", none);
    }

    [Fact]
    public void GrepHonorsMaxResultsButSavesEverything()
    {
        File.WriteAllText(
            Path.Combine(_root, "small.txt"),
            string.Join('\n', Enumerable.Range(1, 5).Select(index => $"hit {index}")),
            new UTF8Encoding(false));

        var outputDirectory = TempDirectory.Create("soufflepet-grep-limit");
        try
        {
            var report = ChatTools.GrepIn(_root, null, "hit", null, 1, outputDirectory);

            Assert.Contains("返回前 1 条", report);
            Assert.Contains("1: hit 1", report);
            Assert.DoesNotContain("2: hit 2", report);

            var saved = Assert.Single(Directory.GetFiles(outputDirectory));
            Assert.Equal(6, File.ReadAllLines(saved).Length); // 文件头 + 5 条匹配
        }
        finally
        {
            TempDirectory.Delete(outputDirectory);
        }
    }

    [Fact]
    public void GrepAndGlobStopWhenCancelled()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "x", new UTF8Encoding(false));
        using var source = new CancellationTokenSource();
        source.Cancel();

        Assert.Equal("搜索已取消。", ChatTools.GrepIn(_root, null, "x", null, 250, cancellationToken: source.Token));
        Assert.Equal("搜索已取消。", ChatTools.GlobIn(_root, "*.txt", 100, cancellationToken: source.Token));
    }

    [Fact]
    public void GlobSkipsIgnoredDirectoriesUnlessAsked()
    {
        Directory.CreateDirectory(Path.Combine(_root, "node_modules", "dep"));
        File.WriteAllText(Path.Combine(_root, "app.js"), "x", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_root, "node_modules", "dep", "index.js"), "x", new UTF8Encoding(false));

        var skipped = ChatTools.GlobIn(_root, "*.js", 100);
        Assert.Contains("app.js", skipped);
        Assert.DoesNotContain("index.js", skipped);

        var included = ChatTools.GlobIn(_root, "*.js", 100, includeIgnored: true);
        Assert.Contains(Path.Combine("node_modules", "dep", "index.js"), included);
    }

    [Fact]
    public void GlobSupportsBraceExpansionInPattern()
    {
        File.WriteAllText(Path.Combine(_root, "a.tsx"), "x", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_root, "b.js"), "x", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_root, "c.css"), "x", new UTF8Encoding(false));

        var report = ChatTools.GlobIn(_root, "*.{tsx,js}", 100);
        Assert.Contains("a.tsx", report);
        Assert.Contains("b.js", report);
        Assert.DoesNotContain("c.css", report);

        // 嵌套花括号：按最内层优先展开
        var nested = ChatTools.GlobIn(_root, "*.{css,{tsx,js}}", 100);
        Assert.Contains("a.tsx", nested);
        Assert.Contains("b.js", nested);
        Assert.Contains("c.css", nested);

        var none = ChatTools.GlobIn(_root, "*.nope", 100);
        Assert.Contains("没有找到", none);
        Assert.Contains("已扫描 3 个文件", none);
    }

    [Fact]
    public void ApplyEditsRunsInOrderAndKeepsLineStyle()
    {
        var text = "a\r\nb\r\nc";

        var ok = ChatTools.TryApplyEdits(
            text,
            [
                new ChatTools.FileEdit { OldString = "a\nb", NewString = "a\nB" },
                new ChatTools.FileEdit { OldString = "B\nc", NewString = "B\nC" },
            ],
            out var updated,
            out var applied,
            out var error);

        Assert.True(ok);
        Assert.Equal(string.Empty, error);
        Assert.Equal(2, applied);
        Assert.Equal("a\r\nB\r\nC", updated);
    }

    [Fact]
    public void LaterEditSeesResultOfEarlierEdit()
    {
        var ok = ChatTools.TryApplyEdits(
            "foo",
            [
                new ChatTools.FileEdit { OldString = "foo", NewString = "bar" },
                new ChatTools.FileEdit { OldString = "bar", NewString = "baz" },
            ],
            out var updated,
            out var applied,
            out _);

        Assert.True(ok);
        Assert.Equal(2, applied);
        Assert.Equal("baz", updated);
    }

    [Fact]
    public void FailedEditRejectsWholeBatchAndLeavesTextUntouched()
    {
        var ok = ChatTools.TryApplyEdits(
            "one two",
            [
                new ChatTools.FileEdit { OldString = "one", NewString = "ONE" },
                new ChatTools.FileEdit { OldString = "missing", NewString = "x" },
            ],
            out var updated,
            out var applied,
            out var error);

        Assert.False(ok);
        Assert.Equal(0, applied);
        Assert.Equal("one two", updated);
        Assert.Contains("第 2 个编辑", error);
    }

    [Fact]
    public void MultipleMatchesRequireReplaceAllPerEdit()
    {
        var edits = new[] { new ChatTools.FileEdit { OldString = "x", NewString = "y" } };

        Assert.False(ChatTools.TryApplyEdits("x x", edits, out _, out _, out var error));
        Assert.Contains("第 1 个编辑", error);
        Assert.Contains("2 次", error);

        edits[0].ReplaceAll = true;
        Assert.True(ChatTools.TryApplyEdits("x x", edits, out var updated, out var applied, out _));
        Assert.Equal(1, applied);
        Assert.Equal("y y", updated);
    }

    [Fact]
    public void EmptyOldStringInAnyEditRejectsBatch()
    {
        var ok = ChatTools.TryApplyEdits(
            "abc",
            [new ChatTools.FileEdit { OldString = string.Empty, NewString = "x" }],
            out _,
            out _,
            out var error);

        Assert.False(ok);
        Assert.Contains("第 1 个编辑的 old_string 不能为空", error);
    }

    [Fact]
    public void NullEditRejectsBatchWithIndexedError()
    {
        var ok = ChatTools.TryApplyEdits(
            "abc",
            new ChatTools.FileEdit[] { new() { OldString = "a", NewString = "A" }, null! },
            out var updated,
            out var applied,
            out var error);

        Assert.False(ok);
        Assert.Equal(0, applied);
        Assert.Equal("abc", updated);
        Assert.Contains("第 2 个编辑为空", error);
    }

    private static bool HasUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
}