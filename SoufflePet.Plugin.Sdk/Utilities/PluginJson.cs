// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace SoufflePet.Plugin.Sdk;

/// <summary>
/// 插件里通用的 JsonElement 取值工具：统一处理「字符串 / 数字」混用与字段缺失，
/// 避免每个平台插件各写一份取值逻辑。
/// </summary>
public static class PluginJson
{
    /// <summary>取字符串字段；数字按原始文本返回，缺失或其它类型返回 null。</summary>
    public static string? GetString(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    /// <summary>取整数（int64）字段；字符串里是整数时也接受，缺失或非法返回 0。</summary>
    public static long GetInt64(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
            return 0;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), out var parsed) => parsed,
            _ => 0,
        };
    }

    /// <summary>取对象字段：存在且是 JSON 对象时返回 true。</summary>
    public static bool TryGetObject(JsonElement element, string property, [NotNullWhen(true)] out JsonElement? value)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(property, out var candidate)
            && candidate.ValueKind == JsonValueKind.Object)
        {
            value = candidate;
            return true;
        }

        value = null;
        return false;
    }
}
