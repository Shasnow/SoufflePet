// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>媒体读取：按内容识别图片，动图/非 PNG/JPEG 取首帧转 PNG，避免上游拒绝动态内容或后缀不符的字节。</summary>
public sealed class ChatToolsMediaTests
{
    private const string OnePixelGif =
        "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";

    private const string OnePixelPng =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    [Fact]
    public void GifContentIsConvertedToPng()
    {
        var normalized = ChatTools.NormalizeImage(Convert.FromBase64String(OnePixelGif));

        Assert.NotNull(normalized);
        Assert.Equal("image/png", normalized!.Value.MediaType);
        Assert.True(normalized.Value.Converted);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, normalized.Value.Data[..4]);
    }

    [Fact]
    public void GifContentWithJpgSuffixStillConverted()
    {
        // 模拟「后缀是 .jpg、内容其实是动图」：转换只看字节内容，不看后缀。
        var normalized = ChatTools.NormalizeImage(Convert.FromBase64String(OnePixelGif));

        Assert.NotNull(normalized);
        Assert.True(normalized!.Value.Converted);
        Assert.Equal("image/png", normalized.Value.MediaType);
    }

    [Fact]
    public void StaticPngIsPassedThroughWithCorrectedMediaType()
    {
        var data = Convert.FromBase64String(OnePixelPng);
        var normalized = ChatTools.NormalizeImage(data);

        Assert.NotNull(normalized);
        Assert.False(normalized!.Value.Converted);
        Assert.Equal("image/png", normalized.Value.MediaType);
        Assert.Same(data, normalized.Value.Data);
    }

    [Fact]
    public void InvalidImageReturnsNull()
    {
        Assert.Null(ChatTools.NormalizeImage([1, 2, 3]));
    }
}
