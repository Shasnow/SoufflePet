// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using SoufflePet.Plugins.NapCat.Contracts;

namespace SoufflePet.Plugins.Tests;

/// <summary>会话 id 的规范化与格式化：宿主、发送与群管理都依赖同一套规则。</summary>
public sealed class NapCatConversationIdTests
{
    [Theory]
    [InlineData("group:123", "group:123")]
    [InlineData("GROUP:123", "group:123")]
    [InlineData("群：123", "group:123")]
    [InlineData("群聊:123", "group:123")]
    [InlineData("private:777", "private:777")]
    [InlineData("私聊：777", "private:777")]
    [InlineData("user:777", "private:777")]
    // 纯数字按私聊处理，兼容宿主传昵称/旧格式
    [InlineData("777", "private:777")]
    // 非法输入返回空串
    [InlineData("", "")]
    [InlineData("group:abc", "")]
    [InlineData("weird:1", "")]
    [InlineData("group:0", "")]
    public void NormalizeFollowsConversationFormat(string input, string expected)
        => Assert.Equal(expected, NapCatConversationId.Normalize(input));

    [Theory]
    [InlineData("group:123", "group", 123)]
    [InlineData("群：123", "group", 123)]
    [InlineData("private:777", "private", 777)]
    [InlineData("777", "private", 777)]
    public void TryParseAcceptsSupportedForms(string input, string kind, long id)
    {
        Assert.True(NapCatConversationId.TryParse(input, out var conversation));
        Assert.Equal(kind, conversation.Kind);
        Assert.Equal(id, conversation.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("group:")]
    [InlineData("group:-1")]
    [InlineData("unknown:1")]
    [InlineData("group:1:2")]
    public void TryParseRejectsInvalidInput(string input)
        => Assert.False(NapCatConversationId.TryParse(input, out _));

    [Fact]
    public void FormatAndHelpersProduceStableIds()
    {
        Assert.Equal("group:42", NapCatConversationId.Format("group", 42));
        Assert.Equal("group:42", NapCatConversationId.ForGroup(42));
        Assert.Equal("private:7", NapCatConversationId.ForPrivate(7));
    }
}
