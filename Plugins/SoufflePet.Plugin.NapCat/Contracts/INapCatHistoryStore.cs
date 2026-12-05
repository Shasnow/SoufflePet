// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Collections.Generic;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Plugins.NapCat.Contracts;

/// <summary>
/// 会话历史的模块边界：调用方只通过这里读写记录，不接触存储内部索引。
/// 记录只存正文与结构化标记字段，展示行由 <see cref="NapCatStoredMessage.FormatLine" /> 在读取侧统一拼接。
/// </summary>
internal interface INapCatHistoryStore
{
    /// <summary>列出收到过消息的会话，按最近活跃排序。</summary>
    IReadOnlyList<PlatformConversation> GetConversations();

    /// <summary>取指定会话最近若干条消息的展示行。</summary>
    IReadOnlyList<string> GetRecentLines(string conversationId, int count);

    /// <summary>取桌宠上次回复之后、当前消息之前的消息，用作唤醒上下文。</summary>
    IReadOnlyList<NapCatStoredMessage> GetMessagesSinceLastReply(
        string conversationId,
        int maxCount,
        long selfId,
        string? currentMessageId = null);

    /// <summary>取会话展示名；没有记录时返回 null。</summary>
    string? GetConversationName(string conversationId);

    /// <summary>记录会话展示名；名字没变时返回 false。</summary>
    bool SetConversationName(string conversationId, string? name);

    /// <summary>写入一条收到的消息；正文是纯正文，装饰走字段。</summary>
    void RecordMessage(
        string conversationId,
        string? messageId,
        string text,
        long userId,
        string sender,
        string? displayName,
        bool mentionsSelf = false,
        string? quotedId = null);

    /// <summary>写入一条自己发出的消息。</summary>
    void RecordSentMessage(string conversationId, string? messageId, string text, string? senderName, long selfId);

    /// <summary>取会话里自己最近发送的一条消息（带回消息 id）；没有时返回 null。</summary>
    NapCatStoredMessage? GetLastSentMessage(string conversationId, long selfId);

    /// <summary>删除一条已撤回的消息记录；返回是否找到并删除。</summary>
    bool RemoveMessage(string conversationId, string messageId);

    /// <summary>合并远端拉到的历史（按消息 id 去重）。</summary>
    void MergeHistory(string conversationId, IReadOnlyList<NapCatStoredMessage> messages);

    /// <summary>把已记录消息的正文替换成补全后的版本。</summary>
    void PatchMessage(string conversationId, string? messageId, string oldText, string newText);

    /// <summary>把反查到的引用摘要写回记录。</summary>
    void PatchQuote(string conversationId, string? messageId, string quote);

    /// <summary>按引用内容反查消息 id；无法唯一定位时返回 null。</summary>
    string? FindMessageIdByText(string conversationId, string quotedText);

    /// <summary>解析 [quote:…] 目标：先当消息 id，再按内容反查。</summary>
    string? ResolveQuoteTarget(string conversationId, string target);

    /// <summary>按昵称反查 QQ 号；无法唯一确定时返回 0。</summary>
    long FindUserIdBySender(string conversationId, string senderName, long excludeUserId = 0);

    /// <summary>按 QQ 号反查昵称。</summary>
    string? ResolveDisplayName(string conversationId, long userId);

    /// <summary>启动时恢复会话缓存。</summary>
    void Load();

    /// <summary>启动定时落盘。</summary>
    void StartAutoSave();

    /// <summary>停止定时落盘。</summary>
    void StopAutoSave();
}
