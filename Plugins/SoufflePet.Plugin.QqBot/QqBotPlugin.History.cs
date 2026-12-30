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
    private void RecordMessage(
        string conversationId,
        string sender,
        string text,
        string? displayName,
        string? messageId = null,
        string? senderId = null,
        bool isSelf = false,
        string? quote = null)
    {
        lock (_sync)
        {
            if (!_history.TryGetValue(conversationId, out var history))
            {
                history = [];
                _history[conversationId] = history;
            }

            history.Add(new QqStoredMessage(sender, text)
            {
                MessageId = messageId?.Trim() ?? string.Empty,
                SenderId = senderId?.Trim() ?? string.Empty,
                IsSelf = isSelf,
                Quote = quote,
                ReceivedAt = DateTimeOffset.UtcNow,
            });
            while (history.Count > MaxHistoryMessages) history.RemoveAt(0);

            if (!string.IsNullOrWhiteSpace(displayName)) _conversationNames[conversationId] = displayName;
            _lastActive[conversationId] = DateTimeOffset.Now;
            TrimConversations();
        }

        _cacheDirty = true;
    }

    /// <summary>
    /// 取桌宠上次回复之后、且在 <paramref name="currentMessageId" /> 之前的消息
    /// （按时间正序，最多保留最近 <paramref name="maxCount" /> 条），用作唤醒时附带的上下文；
    /// 还没回复过时退回最近的消息。
    /// </summary>
    private List<QqStoredMessage> GetMessagesSinceLastReply(
        string conversationId,
        int maxCount,
        string? currentMessageId)
    {
        if (maxCount <= 0) return [];

        lock (_sync)
        {
            if (!_history.TryGetValue(conversationId, out var history) || history.Count == 0) return [];

            // 当前消息的位置（不含它本身）；找不到时取到历史末尾
            var end = history.Count;
            if (currentMessageId is { Length: > 0 })
            {
                for (var index = history.Count - 1; index >= 0; index--)
                {
                    if (!string.Equals(history[index].MessageId, currentMessageId, StringComparison.Ordinal))
                        continue;
                    end = index;
                    break;
                }
            }

            // 在范围内从后往前找自己最后一条回复，它之后的才是「这次要回的内容」
            var start = 0;
            for (var index = end - 1; index >= 0; index--)
            {
                if (!IsSelfMessage(history[index])) continue;
                start = index + 1;
                break;
            }

            if (start >= end) return [];
            return [.. history.Skip(start).Take(end - start).TakeLast(maxCount)];
        }
    }

    /// <summary>旧缓存没有 IsSelf 字段，发送者为助手标签时同样视为机器人自己发的。</summary>
    private static bool IsSelfMessage(QqStoredMessage message)
        => message.IsSelf || string.Equals(message.Sender, AssistantLabel, StringComparison.Ordinal);

    /// <summary>按消息 id 或原句片段在会话历史里反查引用目标；找不到时返回 null。</summary>
    private string? ResolveQuoteTarget(string conversationId, string quote)
    {
        var value = quote.Trim();
        if (value.Length == 0) return null;

        lock (_sync)
        {
            if (!_history.TryGetValue(conversationId, out var history) || history.Count == 0) return null;

            for (var index = history.Count - 1; index >= 0; index--)
            {
                if (string.Equals(history[index].MessageId, value, StringComparison.Ordinal)
                    && history[index].MessageId.Length > 0)
                    return history[index].MessageId;
            }

            for (var index = history.Count - 1; index >= 0; index--)
            {
                var message = history[index];
                if (message.MessageId.Length == 0) continue;
                if (message.Text.Contains(value, StringComparison.OrdinalIgnoreCase))
                    return message.MessageId;
            }
        }

        return null;
    }

    /// <summary>按 openid 或昵称在会话历史里反查 @ 目标；找不到时返回 null。</summary>
    private string? ResolveAtTarget(string conversationId, string target)
    {
        var value = target.Trim();
        if (value.Length == 0) return null;

        if (value.Equals("all", StringComparison.OrdinalIgnoreCase)
            || value is "全体成员" or "所有人" or "全体")
            return "all";

        if (LooksLikeOpenId(value)) return value;

        foreach (var pair in _openIdNames)
        {
            if (string.Equals(pair.Key, value, StringComparison.OrdinalIgnoreCase)
                || string.Equals(pair.Value, value, StringComparison.OrdinalIgnoreCase))
                return pair.Key;
        }

        lock (_sync)
        {
            if (!_history.TryGetValue(conversationId, out var history) || history.Count == 0) return null;

            for (var index = history.Count - 1; index >= 0; index--)
            {
                var message = history[index];
                if (IsSelfMessage(message) || message.SenderId.Length == 0) continue;
                if (string.Equals(message.SenderId, value, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(message.Sender, value, StringComparison.OrdinalIgnoreCase))
                    return message.SenderId;
            }
        }

        return null;
    }

    /// <summary>QQ 官方 openid 为 32 位十六进制字符串；命中时视为显式 openid 直接使用，无需先出现在历史中。</summary>
    internal static bool LooksLikeOpenId(string value)
        => value.Length == 32 && value.All(char.IsAsciiHexDigit);

    /// <summary>被引用的内容是否来自机器人自己；用于把「引用机器人的话」也视为直接叫它。</summary>
    private bool IsQuotingSelf(string conversationId, string quotedContent)
    {
        var value = quotedContent.Trim();
        if (value.Length == 0) return false;

        lock (_sync)
        {
            if (!_history.TryGetValue(conversationId, out var history) || history.Count == 0) return false;

            for (var index = history.Count - 1; index >= 0; index--)
            {
                var message = history[index];
                if (!IsSelfMessage(message)) continue;
                if (string.Equals(message.Text.Trim(), value, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    /// <summary>按消息 id 查找所属会话 id；找不到时返回 null。</summary>
    private string? FindConversationByMessageId(string messageId)
    {
        var id = messageId.Trim();
        if (id.Length == 0) return null;

        lock (_sync)
        {
            foreach (var pair in _history)
            {
                if (pair.Value.Any(message => string.Equals(message.MessageId, id, StringComparison.Ordinal)))
                    return pair.Key;
            }
        }

        return null;
    }

    /// <summary>取指定会话里自己最近发送的一条带消息 id 的记录；没有时返回 null。</summary>
    private QqStoredMessage? GetLastSentMessage(string conversationId)
    {
        lock (_sync)
        {
            if (!_history.TryGetValue(conversationId, out var history)) return null;

            for (var index = history.Count - 1; index >= 0; index--)
            {
                var message = history[index];
                if (IsSelfMessage(message) && message.MessageId.Length > 0) return message;
            }

            return null;
        }
    }

    /// <summary>删除一条已撤回的消息记录；返回是否找到并删除。</summary>
    private bool RemoveMessage(string conversationId, string messageId)
    {
        var id = messageId.Trim();
        if (id.Length == 0) return false;

        var removed = false;
        lock (_sync)
        {
            if (_history.TryGetValue(conversationId, out var history))
                removed = history.RemoveAll(message => string.Equals(message.MessageId, id, StringComparison.Ordinal)) > 0;
        }

        if (removed) _cacheDirty = true;
        return removed;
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
                        .Select(message => message.IsSelf
                            || !string.Equals(message.Sender, AssistantLabel, StringComparison.Ordinal)
                            ? message
                            : message with { IsSelf = true })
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
