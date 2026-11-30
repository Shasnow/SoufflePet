// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;

using SoufflePet.Plugins.QqBot.Transport;

namespace SoufflePet.Plugins.QqBot;

/// <summary>消息拆分与配置读取辅助。</summary>
public sealed partial class QqBotPlugin
{
    /// <summary>按字数拆分超长回复，避免拆开代理对（emoji）。</summary>
    private static IEnumerable<string> SplitMessage(string text, int maxChars)
    {
        text = text.Trim();
        var index = 0;
        while (index < text.Length)
        {
            var length = Math.Min(maxChars, text.Length - index);
            if (index + length < text.Length && char.IsHighSurrogate(text[index + length - 1])) length--;
            if (length <= 0) break;

            yield return text.Substring(index, length);
            index += length;
        }
    }

    private void ReadConfiguration()
    {
        var config = Context.Configuration;
        _appId = GetConfigString(config, "appId", string.Empty).Trim();
        _clientSecret = GetConfigString(config, "clientSecret", string.Empty).Trim();
        _apiBaseUrl = GetConfigString(config, "apiBaseUrl", "https://api.bot.qq.com").Trim();
        _wsUrl = GetConfigString(config, "wsUrl", "wss://api.bot.qq.com/websocket/").Trim();
        _allowedUsers = ReadConfigList(config, "allowedUsers");
        _allowedGroups = ReadConfigList(config, "allowedGroups");
        _commandAdmins = ReadConfigList(config, "commandAdmins");
        _openIdNames = ReadOpenIdNames(config);
        _wakeOnPrivateMessage = GetConfigBool(config, "wakeOnPrivateMessage", true);
        _wakeWords = ReadConfigWords(config, "wakeWords");
        _replyProbability = Math.Clamp(GetConfigDouble(config, "replyProbability", 0), 0, 1);
        _allowActiveMessage = GetConfigBool(config, "allowActiveMessage", true);
        _maxReplyChars = Math.Clamp(GetConfigInt(config, "maxReplyChars", 1500), 200, 4000);
        _downloadAttachments = GetConfigBool(config, "downloadAttachments", true);
        _rolePrompt = GetConfigString(config, "rolePrompt", string.Empty).Trim();

        var cacheDir = GetConfigString(config, "attachmentCacheDir", "attachments").Trim();
        if (cacheDir.Length == 0) cacheDir = "attachments";
        _attachmentCacheDir = Path.GetFullPath(
            Path.IsPathRooted(cacheDir) ? cacheDir : Path.Combine(Context.PluginDirectory, cacheDir));
    }

    private static string GetConfigString(JsonElement? config, string key, string fallback)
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

    private static bool GetConfigBool(JsonElement? config, string key, bool fallback)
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

    private static int GetConfigInt(JsonElement? config, string key, int fallback)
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

    private static double GetConfigDouble(JsonElement? config, string key, double fallback)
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

    /// <summary>读取唤醒词：支持数组或逗号 / 空白分隔的字符串，去重并保持顺序。</summary>
    private static string[] ReadConfigWords(JsonElement? config, string key)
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
                foreach (var part in (value.GetString() ?? string.Empty).Split(
                             [',', '，', ';', '；', ' ', '\n', '\r', '\t'],
                             StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    Add(part);
                }

                break;
        }

        return [.. words];
    }

    /// <summary>读取 openid → 昵称映射：每行一个 openid=昵称，忽略空行与 # 开头的注释。</summary>
    private static Dictionary<string, string> ReadOpenIdNames(JsonElement? config)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (config is not { ValueKind: JsonValueKind.Object } root
            || !root.TryGetProperty("openIdNames", out var value)
            || value.ValueKind != JsonValueKind.Array)
        {
            return map;
        }

        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;

            var text = item.GetString()?.Trim();
            if (string.IsNullOrEmpty(text) || text.StartsWith('#')) continue;

            var separator = text.IndexOf('=');
            if (separator <= 0) continue;

            var openId = text[..separator].Trim();
            var name = text[(separator + 1)..].Trim();
            if (openId.Length > 0 && name.Length > 0) map[openId] = name;
        }

        return map;
    }

    /// <summary>读取 openid 白名单：支持 config 里的数组，也兼容逗号或空白分隔的字符串。</summary>
    private static HashSet<string> ReadConfigList(JsonElement? config, string key)
    {
        var items = new HashSet<string>(StringComparer.Ordinal);
        if (config is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty(key, out var value))
            return items;

        void Add(string? raw)
        {
            var text = raw?.Trim();
            if (text is { Length: > 0 }) items.Add(text);
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    var raw = item.ValueKind == JsonValueKind.Number
                        ? item.GetRawText()
                        : item.GetString();
                    Add(raw);
                }

                break;

            case JsonValueKind.String:
                foreach (var part in (value.GetString() ?? string.Empty).Split(
                             [',', '，', ';', '；', ' ', '\n', '\r', '\t'],
                             StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    Add(part);
                }

                break;

            default:
                Add(value.GetRawText());
                break;
        }

        return items;
    }
}
