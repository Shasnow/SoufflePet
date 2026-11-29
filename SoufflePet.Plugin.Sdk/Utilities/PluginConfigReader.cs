// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace SoufflePet.Plugin.Sdk;

/// <summary>
/// 插件配置读取：宿主注入的 config 段可能是数组、数字或「逗号 / 空白分隔」的字符串，
/// 这里统一成强类型值，避免每个插件重复实现一套读取与容错逻辑。
/// </summary>
public static class PluginConfigReader
{
    /// <summary>读取字符串；数字按原始文本返回，缺失或类型不符时用 <paramref name="fallback" />。</summary>
    public static string GetString(JsonElement? config, string key, string fallback)
    {
        if (config is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty(key, out var value))
            return fallback;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? fallback,
            JsonValueKind.Number => value.GetRawText(),
            _ => fallback,
        };
    }

    /// <summary>读取布尔值；字符串形式的 true / false 也接受。</summary>
    public static bool GetBool(JsonElement? config, string key, bool fallback)
    {
        if (config is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty(key, out var value))
            return fallback;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => fallback,
        };
    }

    /// <summary>读取整数；字符串里是整数时也接受。</summary>
    public static int GetInt32(JsonElement? config, string key, int fallback)
    {
        if (config is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty(key, out var value))
            return fallback;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), out var parsed) => parsed,
            _ => fallback,
        };
    }

    /// <summary>读取浮点数；字符串按不变文化解析，避免不同区域设置下的小数点差异。</summary>
    public static double GetDouble(JsonElement? config, string key, double fallback)
    {
        if (config is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty(key, out var value))
            return fallback;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var number) => number,
            JsonValueKind.String when double.TryParse(
                value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => fallback,
        };
    }

    /// <summary>
    /// 读取 QQ 号 / 群号集合：支持 config 里的数组，也兼容逗号、中文逗号、分号或空白分隔的字符串。
    /// </summary>
    public static HashSet<long> GetIdSet(JsonElement? config, string key)
    {
        var ids = new HashSet<long>();
        if (config is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty(key, out var value))
            return ids;

        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    var raw = item.ValueKind == JsonValueKind.Number ? item.GetRawText() : item.GetString();
                    AddId(raw, ids);
                }

                break;

            case JsonValueKind.String:
                foreach (var part in SplitList(value.GetString()))
                    AddId(part, ids);
                break;

            default:
                AddId(value.GetRawText(), ids);
                break;
        }

        return ids;
    }

    /// <summary>
    /// 读取词表：支持数组与分隔字符串，去重且忽略大小写。
    /// </summary>
    public static string[] GetWords(JsonElement? config, string key)
    {
        if (config is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty(key, out var value))
            return [];

        var words = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? raw)
        {
            var word = raw?.Trim();
            if (string.IsNullOrEmpty(word) || !seen.Add(word)) return;
            words.Add(word);
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                    Add(item.ValueKind == JsonValueKind.String ? item.GetString() : item.GetRawText());
                break;

            case JsonValueKind.String:
                foreach (var part in SplitList(value.GetString()))
                    Add(part);
                break;

            default:
                Add(value.GetRawText());
                break;
        }

        return [.. words];
    }

    private static IEnumerable<string> SplitList(string? raw) =>
        (raw ?? string.Empty).Split(
            [',', '，', ';', '；', ' ', '\n', '\r', '\t'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void AddId(string? raw, HashSet<long> ids)
    {
        if (long.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0)
            ids.Add(id);
    }
}
