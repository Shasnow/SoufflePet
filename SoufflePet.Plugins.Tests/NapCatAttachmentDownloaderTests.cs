// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using SoufflePet.Plugins.NapCat.Contracts;
using SoufflePet.Plugins.NapCat.Support;

namespace SoufflePet.Plugins.Tests;

/// <summary>
/// 附件下载去重：被引用的图片与之前收到的图片是同一张时，不能因为地址里的时效令牌变化而重复下载；
/// 文件则不能只按同名去重，否则会把另一个同名文件当成已下载。
/// </summary>
public sealed class NapCatAttachmentDownloaderTests
{
    private static NapCatPendingAttachment Image(string url, string? fileName) =>
        new("[图片#1]", url, "图片", "image", fileName, "[图片]");

    private static NapCatPendingAttachment File(string url, string? fileName) =>
        new("[文件#1]", url, "文件", "file", fileName, "[文件]");

    [Fact]
    public void SameImageKeepsKeyWhenUrlTokenChanges()
    {
        var first = Image("https://example.com/a.png?rkey=one", "ABC123.image");
        var quoted = Image("https://example.com/a.png?rkey=two", "ABC123.image");

        Assert.Equal(NapCatAttachmentDownloader.CacheKey(first), NapCatAttachmentDownloader.CacheKey(quoted));
    }

    [Fact]
    public void DifferentImagesAreNotDeduplicated()
    {
        var first = Image("https://example.com/a.png", "ABC123.image");
        var second = Image("https://example.com/b.png", "DEF456.image");

        Assert.NotEqual(NapCatAttachmentDownloader.CacheKey(first), NapCatAttachmentDownloader.CacheKey(second));
    }

    [Fact]
    public void ImageWithoutFileNameFallsBackToUrl()
    {
        var first = Image("https://example.com/a.png", null);
        var second = Image("https://example.com/a.png", "  ");

        Assert.Equal(NapCatAttachmentDownloader.CacheKey(first), NapCatAttachmentDownloader.CacheKey(second));
    }

    [Fact]
    public void FilesWithSameNameButDifferentUrlAreKeptApart()
    {
        var first = File("https://example.com/1/report.pdf", "报告.pdf");
        var second = File("https://example.com/2/report.pdf", "报告.pdf");

        Assert.NotEqual(NapCatAttachmentDownloader.CacheKey(first), NapCatAttachmentDownloader.CacheKey(second));
    }
}
