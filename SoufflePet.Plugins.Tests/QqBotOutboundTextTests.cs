// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Microsoft.Extensions.Logging.Abstractions;
using SoufflePet.Plugins.QqBot;

namespace SoufflePet.Plugins.Tests;

public sealed class QqBotOutboundTextTests
{
    private static QqOutboundText Create(string? segmentRegex = null, string? filterRegex = null)
        => new(NullLogger.Instance, segmentRegex, filterRegex);

    [Fact]
    public void ExtractQuoteMarker_resolves_by_message_id_and_removes_marker()
    {
        var outbound = Create();
        var text = "[quote:MSG-1] 你好";

        var id = outbound.ExtractQuoteMarker(ref text, target => target == "MSG-1" ? "MSG-1" : null);

        Assert.Equal("MSG-1", id);
        Assert.Equal("你好", text);
    }

    [Fact]
    public void ExtractQuoteMarker_supports_snippet_with_brackets()
    {
        var outbound = Create();
        var text = "【quote：[图片] 截图】 这是什么";

        var id = outbound.ExtractQuoteMarker(
            ref text,
            target => target == "[图片] 截图" ? "MSG-2" : null);

        Assert.Equal("MSG-2", id);
        Assert.Equal("这是什么", text);
    }

    [Fact]
    public void ExtractQuoteMarker_drops_marker_when_target_not_found()
    {
        var outbound = Create();
        var text = "[quote:不存在] 正文";

        var id = outbound.ExtractQuoteMarker(ref text, _ => null);

        Assert.Null(id);
        Assert.Equal("正文", text);
    }

    [Fact]
    public void BuildContent_converts_user_at_to_markdown_and_all_to_text()
    {
        var outbound = Create();
        var text = outbound.PrepareAtMarkers(
            "[at:小明] 看看 [at:all]",
            isGroup: true,
            target => target == "小明" ? "OPENID-1" : target == "all" ? "all" : null);

        var (content, markdown) = QqOutboundText.BuildContent(text);

        Assert.True(markdown);
        Assert.Contains("<qqbot-at-user id=\"OPENID-1\" />", content);
        Assert.Contains("<qqbot-at-everyone />", content);
        Assert.Equal("@OPENID-1 看看 @all", QqOutboundText.DisplayText(text));
    }

    [Fact]
    public void BuildContent_keeps_plain_text_when_only_everyone_is_mentioned()
    {
        var outbound = Create();
        var text = outbound.PrepareAtMarkers("[at:all] 通知", isGroup: true, _ => "all");

        var (content, markdown) = QqOutboundText.BuildContent(text);

        Assert.False(markdown);
        Assert.Equal("<qqbot-at-everyone /> 通知", content);
    }

    [Fact]
    public void PrepareAtMarkers_falls_back_to_plain_text_when_unresolved_or_private()
    {
        var outbound = Create();

        var group = outbound.PrepareAtMarkers("[at:路人] 你好", isGroup: true, _ => null);
        var privateChat = outbound.PrepareAtMarkers("[at:小明] 你好", isGroup: false, _ => "OPENID-1");

        Assert.Equal("@路人 你好", group);
        Assert.Equal("@小明 你好", privateChat);
        Assert.Equal((group, false), QqOutboundText.BuildContent(group));
    }

    [Fact]
    public void BuildChunks_splits_on_regex_and_applies_filter()
    {
        var outbound = Create(segmentRegex: "[。！？\\n]+", filterRegex: "<think>[\\s\\S]*?</think>");

        var chunks = outbound.BuildChunks("<think>思考</think>第一句。第二句！第三句", enableSegmentation: true);

        Assert.Equal(["第一句", "第二句", "第三句"], chunks);
    }

    [Fact]
    public void BuildChunks_skips_segmentation_when_disabled_but_still_filters()
    {
        var outbound = Create(segmentRegex: "[。]+", filterRegex: "<think>[\\s\\S]*?</think>");

        var chunks = outbound.BuildChunks("<think>思考</think>第一句。第二句", enableSegmentation: false);

        Assert.Equal(["第一句。第二句"], chunks);
    }

    [Fact]
    public void SplitByLength_does_not_split_placeholders_or_surrogate_pairs()
    {
        var outbound = Create();
        var text = outbound.PrepareAtMarkers("[at:小明] 你好😀世界", isGroup: true, _ => "OPENID-1");

        var chunks = QqOutboundText.SplitByLength(text, 10).ToList();

        Assert.Equal(2, chunks.Count);
        Assert.Contains("\uE000OPENID-1\uE001", chunks[0]);
        Assert.All(chunks, chunk => Assert.False(char.IsHighSurrogate(chunk[^1])));
        Assert.Equal(text, string.Concat(chunks));
    }

    [Fact]
    public void ComputeDelay_uses_next_chunk_length_and_caps_at_max()
    {
        Assert.Equal(0, QqOutboundText.ComputeDelay("abc", 0, 3000));
        Assert.Equal(150, QqOutboundText.ComputeDelay("abcde", 30, 3000));
        Assert.Equal(1000, QqOutboundText.ComputeDelay("abcde", 500, 1000));
    }

    [Fact]
    public void Summarize_keeps_placeholders_and_truncates_long_text()
    {
        var summary = QqOutboundText.Summarize("这是一段很长的话".PadRight(80, '字') + "[图片 C:\\a\\b.png]");

        Assert.EndsWith("…[图片 C:\\a\\b.png]", summary);
        Assert.True(summary.Length <= 60 + "[图片 C:\\a\\b.png]".Length + 1);
    }

    [Fact]
    public void Summarize_does_not_split_surrogate_pair_at_truncation_boundary()
    {
        var summary = QqOutboundText.Summarize(new string('字', 59) + "😀" + "尾巴");

        Assert.Equal(new string('字', 59) + "…", summary);
        Assert.DoesNotContain(summary, char.IsSurrogate);
    }
}
