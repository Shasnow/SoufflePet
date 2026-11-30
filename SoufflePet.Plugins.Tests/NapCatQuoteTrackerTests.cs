// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;
using SoufflePet.Plugins.NapCat.Messaging;
using SoufflePet.Plugins.NapCat.Support;

namespace SoufflePet.Plugins.Tests;

/// <summary>
/// 被引用消息的摘要：图片 / 文件要先登记下载、摘要里带本地路径（模型据此读取），
/// 长文仍然截断，但占位符里的路径不能被砍掉。
/// </summary>
public sealed class NapCatQuoteTrackerTests
{
    [Fact]
    public void QuotedImageIsCollectedForDownload()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "user_id": 10001,
              "sender": { "nickname": "小明" },
              "message": [
                { "type": "image", "data": { "url": "https://example.com/a.png", "file": "a.png" } }
              ]
            }
            """);

        var parsed = NapCatMessageParser.ParseMessage(document.RootElement, selfId: 90001, collectAttachments: true);

        Assert.Equal("[图片#1]", parsed.Text);
        var attachment = Assert.Single(parsed.Attachments!);
        Assert.Equal("https://example.com/a.png", attachment.Url);
    }

    [Fact]
    public void SummarizeKeepsMediaPathWhole()
    {
        const string path = @"C:\Users\20114\.souffle\attachments\image-0123456789ab.png";

        Assert.Equal($"[图片 {path}]", NapCatQuoteTracker.Summarize($"[图片 {path}]"));
    }

    [Fact]
    public void SummarizeTruncatesLongText()
        => Assert.Equal(new string('好', 60) + "…", NapCatQuoteTracker.Summarize(new string('好', 80)));

    [Fact]
    public void SummarizeKeepsMediaPathAfterLongText()
    {
        // 长文在前、图片占位符在后：正文超限后仍要保留后面的图片路径，否则模型读不到引用图片
        const string path = @"C:\cache\a.png";
        var result = NapCatQuoteTracker.Summarize(new string('好', 80) + $"[图片 {path}]");

        Assert.Contains(path, result);
        Assert.EndsWith($"[图片 {path}]", result);
        Assert.Equal(new string('好', 60) + $"…[图片 {path}]", result);
    }

    [Fact]
    public void SummarizeReportsEmptyAsNonText()
        => Assert.Equal("[非文本消息]", NapCatQuoteTracker.Summarize("\r\n  "));
}
