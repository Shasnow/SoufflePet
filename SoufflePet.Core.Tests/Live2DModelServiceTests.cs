// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>模型压缩包导入：旧版 Windows 工具用 GBK 写文件名时不能解出乱码。</summary>
public sealed class Live2DModelServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "soufflepet-model-tests", Guid.NewGuid().ToString("N"));

    static Live2DModelServiceTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public Live2DModelServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // 清理失败不影响断言
        }
    }

    [Fact]
    public void GbkEncodedEntryNamesAreDecoded()
    {
        var path = CreateArchive("gbk.zip", Encoding.GetEncoding(936), "测试模型/测试.model3.json");

        using var archive = Live2DModelService.OpenArchive(path);

        Assert.Contains("测试模型/测试.model3.json", archive.Entries.Select(entry => entry.FullName));
    }

    [Fact]
    public void Utf8EncodedEntryNamesAreKept()
    {
        var path = CreateArchive("utf8.zip", null, "测试模型/测试.model3.json");

        using var archive = Live2DModelService.OpenArchive(path);

        Assert.Contains("测试模型/测试.model3.json", archive.Entries.Select(entry => entry.FullName));
    }

    private string CreateArchive(string fileName, Encoding? entryNameEncoding, string entryName)
    {
        var path = Path.Combine(_root, fileName);
        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding);
        using var writer = new StreamWriter(archive.CreateEntry(entryName).Open());
        writer.Write("{}");
        return path;
    }
}
