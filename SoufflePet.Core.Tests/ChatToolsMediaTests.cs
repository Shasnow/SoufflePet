// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>媒体读取：GIF 需要取首帧转 PNG，避免上游直接拒绝 image/gif。</summary>
public sealed class ChatToolsMediaTests
{
    private const string OnePixelGif =
        "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";

    [Fact]
    public void GifIsConvertedToPngFirstFrame()
    {
        var png = ChatTools.TryConvertGifFirstFrame(Convert.FromBase64String(OnePixelGif));

        Assert.NotNull(png);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png![..4]);
    }

    [Fact]
    public void InvalidGifReturnsNull()
    {
        Assert.Null(ChatTools.TryConvertGifFirstFrame([1, 2, 3]));
    }
}
