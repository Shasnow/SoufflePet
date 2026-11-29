// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Microsoft.Extensions.Logging.Abstractions;
using SoufflePet.Plugins.NapCat.Messaging;

namespace SoufflePet.Plugins.Tests;

/// <summary>
/// 出站正文的纯逻辑：引用标记、@ 占位符、分段与过滤。
/// 这些行为直接决定发出去的消息长什么样，抽成纯函数后在这里锁住。
/// </summary>
public sealed class NapCatOutboundTextTests
{
    private static NapCatOutboundText Create(
        string? segmentRegex = null,
        string? filterRegex = null)
        => new(NullLogger.Instance, segmentRegex, filterRegex);

    [Fact]
    public void QuoteMarkerIsRemovedAndResolved()
    {
        var outbound = Create();
        var text = "[quote:42] 你好";

        var replyTo = outbound.ExtractQuoteMarker(ref text, target => target == "42" ? "42" : null);

        Assert.Equal("42", replyTo);
        Assert.Equal("你好", text);
    }

    [Fact]
    public void UnresolvedQuoteMarkerIsStillRemoved()
    {
        var outbound = Create();
        var text = "[quote:不存在的原句] 你好";

        var replyTo = outbound.ExtractQuoteMarker(ref text, _ => null);

        Assert.Null(replyTo);
        Assert.Equal("你好", text);
    }

    [Fact]
    public void QuoteMarkerSupportsNestedBrackets()
    {
        var outbound = Create();
        var text = "[quote:[图片] 截图] 好看吗";

        var replyTo = outbound.ExtractQuoteMarker(ref text, target => target == "[图片] 截图" ? "7" : null);

        Assert.Equal("7", replyTo);
        Assert.Equal("好看吗", text);
    }

    [Fact]
    public void AtMarkerBecomesRealAtSegmentInGroups()
    {
        var outbound = Create();
        var prepared = outbound.PrepareAtMarkers("[at:10002] 看一下", isGroup: true, target => target == "10002" ? "10002" : null);

        var body = Assert.IsType<List<object>>(NapCatOutboundText.BuildMessageBody(prepared));
        var at = Assert.IsType<Dictionary<string, object?>>(body[0]);
        Assert.Equal("at", at["type"]);

        var data = Assert.IsType<Dictionary<string, object?>>(at["data"]);
        Assert.Equal("10002", data["qq"]);
        // 历史里记录的是可读文本，不是内部占位符
        Assert.Equal("@10002 看一下", NapCatOutboundText.DisplayText(prepared));
    }

    [Fact]
    public void AtMarkerFallsBackToTextInPrivateChat()
    {
        var outbound = Create();

        var prepared = outbound.PrepareAtMarkers("[at:10002] 看一下", isGroup: false, _ => "10002");

        Assert.Equal("@10002 看一下", prepared);
    }

    [Fact]
    public void SegmentsSplitAtMatchesAndApplyFilter()
    {
        var outbound = Create(segmentRegex: "[。！？]", filterRegex: "<think>[\\s\\S]*?</think>");

        var chunks = outbound.BuildChunks("一。二！<think>忽略</think>三？", enableSegmentation: true);

        Assert.Equal(new[] { "一", "二", "三" }, chunks);
    }

    [Fact]
    public void SegmentationDisabledKeepsSingleChunk()
    {
        var outbound = Create(segmentRegex: "[。！？]");

        var chunks = outbound.BuildChunks("一。二。三", enableSegmentation: false);

        Assert.Equal(new[] { "一。二。三" }, chunks);
    }

    [Fact]
    public void InvalidRegexFallsBackToNoSegmentation()
    {
        var outbound = Create(segmentRegex: "(");

        var chunks = outbound.BuildChunks("一。二", enableSegmentation: true);

        Assert.Equal(new[] { "一。二" }, chunks);
    }

    [Theory]
    [InlineData("12345", 10, 30, 30)]
    [InlineData("12345", 10, 3000, 50)]
    [InlineData("12345", 0, 3000, 0)]
    public void ComputeDelayUsesNextChunkLength(string next, int perChar, int max, int expected)
        => Assert.Equal(expected, NapCatOutboundText.ComputeDelay(next, perChar, max));
}
