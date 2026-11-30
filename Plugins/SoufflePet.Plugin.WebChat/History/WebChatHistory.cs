// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace SoufflePet.Plugins.WebChat.History;

/// <summary>
/// 单会话聊天历史：线程安全、超过上限时裁掉最旧的消息，并按 JSONL 追加落盘。
/// 落盘是为了插件重载（例如保存配置）后网页刷新仍能看到之前的对话。
/// </summary>
internal sealed class WebChatHistory
{
    public const string UserRole = "user";
    public const string AssistantRole = "assistant";
    public const int MaxMessages = 500;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly Lock _gate = new();
    private readonly List<WebChatMessage> _messages = [];
    private readonly string? _path;
    private readonly ILogger? _logger;

    private long _nextId = 1;

    public WebChatHistory(string? path = null, ILogger? logger = null)
    {
        _path = path;
        _logger = logger;
        if (path is not null) Load(path);
    }

    /// <summary>最近一条消息的 id；没有消息时为 0。</summary>
    public long LastId
    {
        get
        {
            lock (_gate) return _nextId - 1;
        }
    }

    /// <summary>追加一条消息；超过 <see cref="MaxMessages" /> 时裁掉最旧的一条。</summary>
    public WebChatMessage Add(string role, string text)
    {
        lock (_gate)
        {
            var message = new WebChatMessage(_nextId++, role, text, DateTimeOffset.Now);
            _messages.Add(message);

            var trimmed = _messages.Count > MaxMessages;
            if (trimmed) _messages.RemoveRange(0, _messages.Count - MaxMessages);

            if (_path is not null)
            {
                // 裁掉旧消息后文件也要同步收敛，否则会无限增长
                if (trimmed) RewriteLocked();
                else AppendLocked(message);
            }

            return message;
        }
    }

    /// <summary>返回 id 大于 <paramref name="afterId" /> 的消息快照。</summary>
    public List<WebChatMessage> GetSince(long afterId)
    {
        lock (_gate) return _messages.Where(message => message.Id > afterId).ToList();
    }

    /// <summary>返回最近 <paramref name="limit" /> 条消息。</summary>
    public List<WebChatMessage> GetRecent(int limit)
    {
        lock (_gate)
        {
            var count = Math.Clamp(limit, 1, MaxMessages);
            return _messages.Count <= count
                ? [.. _messages]
                : _messages.Skip(_messages.Count - count).ToList();
        }
    }

    private void Load(string path)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            if (!File.Exists(path)) return;

            var loaded = new List<WebChatMessage>();
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                try
                {
                    var message = JsonSerializer.Deserialize<WebChatMessage>(line, JsonOptions);
                    if (message is { Id: > 0 }) loaded.Add(message);
                }
                catch (JsonException)
                {
                    // 损坏行直接跳过，不能让一条坏记录拖垮整段历史
                }
            }

            if (loaded.Count == 0) return;

            var skip = Math.Max(0, loaded.Count - MaxMessages);
            _messages.AddRange(loaded.Skip(skip));
            _nextId = _messages.Max(message => message.Id) + 1;
            if (skip > 0) RewriteLocked();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "读取 web-chat 历史失败，将从空历史开始");
        }
    }

    private void AppendLocked(WebChatMessage message)
    {
        try
        {
            File.AppendAllText(
                _path!,
                JsonSerializer.Serialize(message, JsonOptions) + "\n",
                Encoding.UTF8);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "写入 web-chat 历史失败");
        }
    }

    private void RewriteLocked()
    {
        try
        {
            File.WriteAllLines(
                _path!,
                _messages.Select(message => JsonSerializer.Serialize(message, JsonOptions)),
                Encoding.UTF8);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "重写 web-chat 历史失败");
        }
    }
}

/// <summary>一条网页聊天消息。</summary>
internal sealed record WebChatMessage(long Id, string Role, string Text, DateTimeOffset Time);
