// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using SoufflePet.Plugins.QqBot;
using SoufflePet.Plugins.QqBot.Transport;

namespace SoufflePet.Plugins.Tests;

public sealed class QqBotGroupToolsTests
{
    private static QqGroupMember Member(int index)
        => new($"M{index}", $"user{index}", "member", false);

    [Fact]
    public async Task CollectMemberPages_returns_whole_first_page_when_limit_is_smaller_than_page_size()
    {
        var page = new QqGroupMemberPage(
            Enumerable.Range(1, 30).Select(Member).ToList(),
            "cursor-2");

        var (members, next) = await QqBotPlugin.CollectMemberPagesAsync(
            null,
            10,
            _ => Task.FromResult(page));

        Assert.Equal(30, members.Count);
        Assert.Equal("cursor-2", next);
    }

    [Fact]
    public async Task CollectMemberPages_stops_at_page_boundary_and_keeps_cursor_for_unreturned_page()
    {
        var pages = new Dictionary<string, QqGroupMemberPage>(StringComparer.Ordinal)
        {
            [""] = new(Enumerable.Range(1, 30).Select(Member).ToList(), "cursor-2"),
            ["cursor-2"] = new(Enumerable.Range(31, 30).Select(Member).ToList(), "cursor-3"),
        };

        var (members, next) = await QqBotPlugin.CollectMemberPagesAsync(
            null,
            50,
            cursor => Task.FromResult(pages[cursor ?? string.Empty]));

        Assert.Equal(30, members.Count);
        Assert.Equal("cursor-2", next);
    }

    [Fact]
    public async Task CollectMemberPages_returns_multiple_full_pages_within_limit()
    {
        var pages = new Dictionary<string, QqGroupMemberPage>(StringComparer.Ordinal)
        {
            [""] = new(Enumerable.Range(1, 30).Select(Member).ToList(), "cursor-2"),
            ["cursor-2"] = new(Enumerable.Range(31, 30).Select(Member).ToList(), "cursor-3"),
        };

        var (members, next) = await QqBotPlugin.CollectMemberPagesAsync(
            null,
            60,
            cursor => Task.FromResult(pages[cursor ?? string.Empty]));

        Assert.Equal(60, members.Count);
        Assert.Equal("cursor-3", next);
    }
}
