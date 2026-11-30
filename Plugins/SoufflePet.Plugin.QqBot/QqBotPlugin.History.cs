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

/// <summary>会话历史缓存、裁剪与持久化。</summary>
public sealed partial class QqBotPlugin
{
    /// <summary>把一条消息（正文 + 发送者昵称）写入所属会话的历史记录。</summary>
    private void RecordMessage(string conversationId, string sender, string text, string? displayName)
    {
        lock (_sync)
        {
            if (!_history.TryGetValue(conversationId, out var history))
            {
                history = [];
                _history[conversationId] = history;
            }

            history.Add(new QqStoredMessage(sender, text));
            while (history.Count > MaxHistoryMessages) history.RemoveAt(0);

            if (!string.IsNullOrWhiteSpace(displayName)) _conversationNames[conversationId] = displayName;
            _lastActive[conversationId] = DateTimeOffset.Now;
            TrimConversations();
        }

        _cacheDirty = true;
    }

    /// <summary>会话数超过上限时，淘汰最久未活跃的会话（调用方需持有锁）。</summary>
    private void TrimConversations()
    {
        while (_history.Count > MaxConversations)
        {
            string? oldest = null;
            var oldestTime = DateTimeOffset.MaxValue;
            foreach (var key in _history.Keys)
            {
                var time = _lastActive.GetValueOrDefault(key, DateTimeOffset.MinValue);
                if (time >= oldestTime) continue;

                oldestTime = time;
                oldest = key;
            }

            if (oldest is null) break;

            _history.Remove(oldest);
            _conversationNames.Remove(oldest);
            _lastActive.Remove(oldest);
            _passive.Remove(oldest);
        }
    }

    /// <summary>会话缓存的落盘路径。</summary>
    private string ConversationCachePath
        => Path.Combine(Context.DataDirectory, ConversationCacheFileName);

    /// <summary>启动时恢复会话列表、显示名与最近消息，重启后仍能按会话读取。</summary>
    private void LoadConversationCache()
    {
        var path = ConversationCachePath;
        if (!File.Exists(path)) return;

        try
        {
            var cache = JsonSerializer.Deserialize<ConversationCache>(File.ReadAllText(path));
            if (cache is null) return;

            var restored = 0;
            lock (_sync)
            {
                foreach (var entry in cache.Conversations)
                {
                    if (string.IsNullOrWhiteSpace(entry.Id)) continue;

                    // 旧缓存存的是拼好前缀的整行（没有正文），这类记录读出来是空正文：直接丢弃，
                    // 避免把空行喂给模型；下一次落盘时它们就不会再出现
                    var messages = (entry.Messages ?? [])
                        .Where(message => !string.IsNullOrWhiteSpace(message.Text))
                        .ToList();
                    if (messages.Count == 0) continue;

                    _history[entry.Id] = messages;
                    if (!string.IsNullOrWhiteSpace(entry.Name)) _conversationNames[entry.Id] = entry.Name;
                    _lastActive[entry.Id] = entry.LastActive;
                    restored++;
                }

                TrimConversations();
            }

            Context.Logger.LogInformation("已恢复 {Count} 个 QQ 会话缓存", restored);
        }
        catch (Exception ex)
        {
            Context.Logger.LogWarning(ex, "读取 QQ 会话缓存失败，将使用空缓存");
        }
    }

    /// <summary>有变更时把会话缓存写入磁盘；由定时器与关闭流程调用。</summary>
    private void SaveConversationCacheIfDirty()
    {
        if (!_cacheDirty) return;
        _cacheDirty = false;

        ConversationCache cache;
        lock (_sync)
        {
            cache = new ConversationCache
            {
                Conversations =
                [
                    .. _history
                        .Where(pair => pair.Value.Count > 0)
                        .Select(pair => new ConversationCacheEntry
                        {
                            Id = pair.Key,
                            Name = _conversationNames.GetValueOrDefault(pair.Key),
                            LastActive = _lastActive.GetValueOrDefault(pair.Key, DateTimeOffset.MinValue),
                            Messages = [.. pair.Value],
                        }),
                ],
            };
        }

        try
        {
            Directory.CreateDirectory(Context.DataDirectory);
            var path = ConversationCachePath;
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(cache));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _cacheDirty = true;
            Context.Logger.LogWarning(ex, "写入 QQ 会话缓存失败");
        }
    }

    /// <summary>把会话 id 规范成 kind:id，无法识别时返回空串。</summary>
    private static string NormalizeConversationId(string conversationId)
        => TryParseConversationId(conversationId, out var target)
            ? ConversationKey(target)
            : string.Empty;

    /// <summary>解析会话 id：支持 group:&lt;group_openid&gt; / private:&lt;user_openid&gt;，也兼容 群/群聊、c2c/私聊 前缀。</summary>
    private static bool TryParseConversationId(
        string? conversationId,
        out QqConversationTarget target)
    {
        target = default;
        var raw = conversationId?.Trim() ?? string.Empty;
        if (raw.Length == 0) return false;

        var separator = raw.IndexOfAny([':', '：']);
        if (separator < 0) return false;

        var kindText = raw[..separator].Trim().ToLowerInvariant();
        var openId = raw[(separator + 1)..].Trim();
        if (openId.Length == 0) return false;

        QqConversationKind kind;
        switch (kindText)
        {
            case "group":
            case "群":
            case "群聊":
                kind = QqConversationKind.Group;
                break;

            case "private":
            case "user":
            case "c2c":
            case "私聊":
            case "用户":
                kind = QqConversationKind.Private;
                break;

            default:
                return false;
        }

        target = new QqConversationTarget(kind, openId);
        return true;
    }

}
