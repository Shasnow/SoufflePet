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
    private void ReadConfiguration()
    {
        var config = Context.Configuration;
        _appId = PluginConfigReader.GetString(config, "appId", string.Empty).Trim();
        _clientSecret = PluginConfigReader.GetString(config, "clientSecret", string.Empty).Trim();
        _apiBaseUrl = PluginConfigReader.GetString(config, "apiBaseUrl", "https://api.bot.qq.com").Trim();
        _wsUrl = PluginConfigReader.GetString(config, "wsUrl", "wss://api.bot.qq.com/websocket/").Trim();
        _allowedUsers = ReadConfigList(config, "allowedUsers");
        _allowedGroups = ReadConfigList(config, "allowedGroups");
        _commandAdmins = ReadConfigList(config, "commandAdmins");
        _openIdNames = ReadOpenIdNames(config);
        _wakeOnPrivateMessage = PluginConfigReader.GetBool(config, "wakeOnPrivateMessage", true);
        _wakeWords = PluginConfigReader.GetWords(config, "wakeWords");
        _wakeContextMessages = Math.Clamp(PluginConfigReader.GetInt32(config, "wakeContextMessages", 50), 0, 200);
        _replyProbability = Math.Clamp(PluginConfigReader.GetDouble(config, "replyProbability", 0), 0, 1);
        _proactiveReplyBlockedGroups = ReadConfigList(config, "proactiveReplyBlockedGroups");
        _allowActiveMessage = PluginConfigReader.GetBool(config, "allowActiveMessage", true);
        _managedGroups = ReadConfigList(config, "managedGroups");
        _autoApproveJoin = PluginConfigReader.GetBool(config, "autoApproveJoin", true);
        _approveGroups = ReadConfigList(config, "approveGroups");
        _approveKeywords = PluginConfigReader.GetWords(config, "approveKeywords");
        _rejectKeywords = PluginConfigReader.GetWords(config, "rejectKeywords");
        _rejectReason = PluginConfigReader.GetString(config, "rejectReason", "未通过群自动审核").Trim();
        if (_rejectReason.Length == 0) _rejectReason = "未通过群自动审核";
        _maxReplyChars = Math.Clamp(PluginConfigReader.GetInt32(config, "maxReplyChars", 1500), 200, 4000);
        _segmentRegex = PluginConfigReader.GetString(config, "segmentRegex", string.Empty).Trim();
        _segmentFilterRegex = PluginConfigReader.GetString(config, "segmentFilterRegex", string.Empty).Trim();
        _segmentMaxMessageChars = Math.Clamp(
            PluginConfigReader.GetInt32(config, "segmentMaxMessageChars", 150), 1, 4000);
        _segmentDelayMsPerChar = Math.Clamp(
            PluginConfigReader.GetInt32(config, "segmentDelayMsPerChar", 0), 0, 500);
        _segmentMaxDelayMs = Math.Clamp(
            PluginConfigReader.GetInt32(config, "segmentMaxDelayMs", 3000), 0, 60000);
        _outbound = new QqOutboundText(Context.Logger, _segmentRegex, _segmentFilterRegex);
        _downloadAttachments = PluginConfigReader.GetBool(config, "downloadAttachments", true);
        _rolePrompt = PluginConfigReader.GetString(config, "rolePrompt", string.Empty).Trim();

        var cacheDir = PluginConfigReader.GetString(config, "attachmentCacheDir", "attachments").Trim();
        if (cacheDir.Length == 0) cacheDir = "attachments";
        _attachmentCacheDir = Path.GetFullPath(
            Path.IsPathRooted(cacheDir) ? cacheDir : Path.Combine(Context.PluginDirectory, cacheDir));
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
