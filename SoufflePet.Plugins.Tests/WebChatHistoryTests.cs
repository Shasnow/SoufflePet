// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.IO;
using SoufflePet.Plugins.WebChat;
using SoufflePet.Plugins.WebChat.History;
using Xunit;

namespace SoufflePet.Plugins.Tests;

public sealed class WebChatHistoryTests
{
    [Fact]
    public void Add_assigns_incrementing_ids_and_GetSince_filters()
    {
        var history = new WebChatHistory();

        var first = history.Add(WebChatHistory.UserRole, "你好");
        var second = history.Add(WebChatHistory.AssistantRole, "你好呀");

        Assert.Equal(1, first.Id);
        Assert.Equal(2, second.Id);

        var since = history.GetSince(1);
        Assert.Single(since);
        Assert.Equal(2, since[0].Id);
        Assert.Equal("你好呀", since[0].Text);
    }

    [Fact]
    public void History_caps_at_max_messages()
    {
        var history = new WebChatHistory();

        for (var i = 0; i < WebChatHistory.MaxMessages + 10; i++)
            history.Add(WebChatHistory.UserRole, $"m{i}");

        var recent = history.GetRecent(WebChatHistory.MaxMessages);
        Assert.Equal(WebChatHistory.MaxMessages, recent.Count);
        Assert.Equal(11, recent[0].Id);
        Assert.Equal("m10", recent[0].Text);
    }

    [Fact]
    public void Save_and_load_roundtrip_skips_broken_lines()
    {
        var directory = Path.Combine(Path.GetTempPath(), "soufflepet-webchat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "history.jsonl");

        try
        {
            var history = new WebChatHistory(path);
            history.Add(WebChatHistory.UserRole, "第一条");
            history.Add(WebChatHistory.AssistantRole, "第二条");
            File.AppendAllText(path, "这不是 JSON\n");

            var loaded = new WebChatHistory(path);
            var recent = loaded.GetRecent(10);

            Assert.Equal(2, recent.Count);
            Assert.Equal("第一条", recent[0].Text);
            Assert.Equal("第二条", recent[1].Text);
            Assert.Equal(3, loaded.Add(WebChatHistory.UserRole, "第三条").Id);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
