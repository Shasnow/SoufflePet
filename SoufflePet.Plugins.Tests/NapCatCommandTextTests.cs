// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using SoufflePet.Plugins.NapCat.Common;

namespace SoufflePet.Plugins.Tests;

/// <summary>
/// 命令文本判定：规则要与宿主 SlashCommandParser 对齐，
/// 否则命令会被写进会话历史（污染上下文）或普通对话被误当成命令。
/// </summary>
public sealed class NapCatCommandTextTests
{
    [Theory]
    [InlineData("/model")]
    [InlineData("/model reason")]
    [InlineData("/m")]
    [InlineData(" /help")]
    [InlineData("　/stop")]
    [InlineData("/model　reason")]
    public void RecognizesCommands(string text)
        => Assert.True(NapCatCommandText.IsCommand(text));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/")]
    [InlineData("/ model")]
    [InlineData("hello /model")]
    [InlineData("请 /help 一下")]
    [InlineData("第一行\n/model")]
    [InlineData("/model\r\n")]
    public void RejectsNonCommands(string text)
        => Assert.False(NapCatCommandText.IsCommand(text));
}
