// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Plugins.NapCat.Common;

/// <summary>
/// 命令文本判定：与宿主 <c>SlashCommandParser.TryParse</c> 的规则保持一致，
/// 用于决定一条入站消息是否只是控制命令（<c>/model</c>、<c>/help</c> 等）。
/// 命中后插件不把它写进会话历史、也不做附件 / 引用补全。
/// </summary>
internal static class NapCatCommandText
{
    /// <summary>
    /// 是否是一条命令：单行、去掉前导空白后以 <c>/</c> 开头，且 <c>/</c> 后紧跟命令名（不是空白）。
    /// 与宿主一致地按 <see cref="char.IsWhiteSpace(char)" /> 判定空白（含全角空格）。
    /// 宿主不认识的命令（如 <c>/unknown</c>）同样会被判定为命令——这是可接受的近似：
    /// 它们本来也不会产生对话，写进历史只会污染上下文。
    /// </summary>
    public static bool IsCommand(string text)
    {
        if (text.Contains('\n') || text.Contains('\r')) return false;

        var trimmed = text.TrimStart();
        return trimmed.Length >= 2 && trimmed[0] == '/' && !char.IsWhiteSpace(trimmed[1]);
    }
}
