// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>get_session_history 的时间段参数解析：本地时间、日期可省略时间、空值表示不限。</summary>
public sealed class ChatToolsSessionHistoryTests
{
    [Fact]
    public void ParsesLocalMinute()
    {
        Assert.True(ChatTools.TryParseSessionTime("2026-12-01 09:30", "start", out var time, out var error));

        Assert.Empty(error);
        var local = DateTime.SpecifyKind(new DateTime(2026, 12, 1, 9, 30, 0), DateTimeKind.Unspecified);
        Assert.Equal(new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)), time);
    }

    [Theory]
    [InlineData("2026-12-01")]
    [InlineData("2026-12-01 09:30")]
    [InlineData("2026-12-01 09:30:15")]
    [InlineData("2026-12-01T09:30")]
    [InlineData("2026-12-01T09:30:15")]
    public void AcceptsDocumentedFormats(string text)
    {
        Assert.True(ChatTools.TryParseSessionTime(text, "start", out _, out _));
    }

    [Fact]
    public void DateOnlyStartsAtMidnight()
    {
        Assert.True(ChatTools.TryParseSessionTime("2026-12-01", "start", out var time, out _));

        Assert.Equal(new TimeOnly(0, 0), TimeOnly.FromDateTime(time!.Value.DateTime));
    }

    [Fact]
    public void EmptyMeansUnbounded()
    {
        Assert.True(ChatTools.TryParseSessionTime("  ", "end", out var time, out var error));
        Assert.Null(time);
        Assert.Empty(error);
    }

    [Fact]
    public void InvalidFormatReturnsReadableError()
    {
        Assert.False(ChatTools.TryParseSessionTime("昨天", "end", out var time, out var error));
        Assert.Null(time);
        Assert.Contains("格式无效", error);
        Assert.Contains("end", error);
    }
}
