// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;

namespace SoufflePet.Plugin.Sdk;

/// <summary>插件里通用的文本整理：压成单行、折叠空白、按长度截断。</summary>
public static class PluginText
{
    /// <summary>把换行替换成空格并去掉首尾空白，用于把多行正文压成一行。</summary>
    public static string ToSingleLine(string text)
        => text.Replace('\r', ' ').Replace('\n', ' ').Trim();

    /// <summary>把所有连续空白折叠成一个空格并去掉首尾空白。</summary>
    public static string CollapseWhitespace(string? text)
        => text is null
            ? string.Empty
            : string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>超过 <paramref name="maxLength" /> 时截断并追加省略号；未超长时原样返回。</summary>
    public static string Truncate(string text, int maxLength, string ellipsis = "…")
        => text.Length <= maxLength ? text : text[..maxLength] + ellipsis;
}
