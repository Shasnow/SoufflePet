// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Plugins.NapCat.Common;

/// <summary>OneBot CQ 码参数反转义：方括号、逗号与 &amp; 在字符串格式里会被转义。</summary>
internal static class NapCatCqCode
{
    public static string Unescape(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        return text
            .Replace("&#91;", "[", System.StringComparison.Ordinal)
            .Replace("&#93;", "]", System.StringComparison.Ordinal)
            .Replace("&#44;", ",", System.StringComparison.Ordinal)
            .Replace("&amp;", "&", System.StringComparison.Ordinal);
    }
}
