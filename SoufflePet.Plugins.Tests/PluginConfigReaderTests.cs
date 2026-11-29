// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Plugins.Tests;

/// <summary>SDK 配置读取：数组 / 分隔字符串 / 去重规则供所有插件复用。</summary>
public sealed class PluginConfigReaderTests
{
    [Fact]
    public void IdSetAcceptsArrayAndDelimitedString()
    {
        using var document = JsonDocument.Parse("""
            {
              "fromArray": ["10001", 10002, -1, 0, "abc"],
              "fromString": "10001, 10002，10003;10004 10005"
            }
            """);

        var array = PluginConfigReader.GetIdSet(document.RootElement, "fromArray");
        Assert.True(array.SetEquals([10001, 10002]));

        var text = PluginConfigReader.GetIdSet(document.RootElement, "fromString");
        Assert.True(text.SetEquals([10001, 10002, 10003, 10004, 10005]));
    }

    [Fact]
    public void WordsDedupeIgnoringCase()
    {
        using var document = JsonDocument.Parse("""
            { "words": ["嗨", "HI", "hi", " hey ", ""] }
            """);

        var words = PluginConfigReader.GetWords(document.RootElement, "words");

        Assert.Equal(new[] { "嗨", "HI", "hey" }, words);
    }

    [Fact]
    public void TypedValuesAcceptStringsAndFallBack()
    {
        using var document = JsonDocument.Parse("""
            { "intValue": "42", "doubleValue": "0.5", "boolValue": "true", "text": 7 }
            """);

        Assert.Equal(42, PluginConfigReader.GetInt32(document.RootElement, "intValue", 0));
        Assert.Equal(0.5, PluginConfigReader.GetDouble(document.RootElement, "doubleValue", 0));
        Assert.True(PluginConfigReader.GetBool(document.RootElement, "boolValue", false));
        Assert.Equal("7", PluginConfigReader.GetString(document.RootElement, "text", string.Empty));
        Assert.Equal(9, PluginConfigReader.GetInt32(document.RootElement, "missing", 9));
    }
}
