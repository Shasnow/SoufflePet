// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.NapCat.Common;
using SoufflePet.Plugins.NapCat.Configuration;
using SoufflePet.Plugins.NapCat.Contracts;
using SoufflePet.Plugins.NapCat.Messaging;
using SoufflePet.Plugins.NapCat.Support;

namespace SoufflePet.Plugins.NapCat.Events;

/// <summary>
/// 消息路由：白名单、唤醒判定、记录入库，然后交给补全器（附件 / 合并转发 / 引用）再唤醒。
/// 只负责「这条消息要不要处理、要不要唤醒」，不做任何网络等待。
/// </summary>
internal sealed class NapCatMessageRouter
{
    private readonly ILogger _logger;
    private readonly NapCatConfig _config;
    private readonly INapCatHistoryStore _store;
    private readonly NapCatSelfIdentity _identity;
    private readonly NapCatGroupNameResolver _groupNames;
    private readonly NapCatMessageEnricher _enricher;
    private readonly NapCatWakeService _wake;

    public NapCatMessageRouter(
        ILogger logger,
        NapCatConfig config,
        INapCatHistoryStore store,
        NapCatSelfIdentity identity,
        NapCatGroupNameResolver groupNames,
        NapCatMessageEnricher enricher,
        NapCatWakeService wake)
    {
        _logger = logger;
        _config = config;
        _store = store;
        _identity = identity;
        _groupNames = groupNames;
        _enricher = enricher;
        _wake = wake;
    }

    /// <summary>处理一条消息事件：过滤自身与白名单，解析正文，记录后视情况唤醒。</summary>
    public void Handle(JsonElement root)
    {
        var incomingSelfId = PluginJson.GetInt64(root, "self_id");
        _identity.TrySet(incomingSelfId);
        var selfId = _identity.Value;

        var userId = PluginJson.GetInt64(root, "user_id");
        if (userId <= 0) return;
        // 始终忽略桌宠自己发出的消息，避免自己回复自己
        if (userId == selfId) return;

        var messageType = PluginJson.GetString(root, "message_type");
        var groupId = messageType == "group" ? PluginJson.GetInt64(root, "group_id") : 0;
        // @ 他人的昵称从本地历史里查（不在这条消息里做网络调用）；查不到时正文仍显示 QQ 号
        var conversationId = messageType switch
        {
            "group" when groupId > 0 => NapCatConversationId.ForGroup(groupId),
            "private" => NapCatConversationId.ForPrivate(userId),
            _ => null,
        };

        var parsed = NapCatMessageParser.ParseMessage(
            root,
            selfId,
            _config.DownloadAttachments,
            collectForwards: true,
            resolveAtName: conversationId is null
                ? null
                : NapCatAtNameResolver.Create(_store, conversationId));
        var text = parsed.Text;
        // 只有 @ 或引用、没有正文的消息（群里只 @ 一下）同样要唤醒：正文可以为空，
        // 装饰由 MentionsSelf / Quote 表达，宿主据此拼展示行与提示词。
        var decorated = parsed.MentionsSelf || parsed.QuotedId is not null;
        if (string.IsNullOrWhiteSpace(text) && !decorated) return;

        var sender = NapCatMessageParser.GetSenderName(root, userId);
        var messageId = PluginJson.GetString(root, "message_id");

        if (messageType == "group" && conversationId is { } groupConversation)
        {
            // 白名单为空表示不启用白名单，全部放行（conversationId 非空已保证 groupId > 0）
            if (_config.AllowedGroups.Count > 0 && !_config.AllowedGroups.Contains(groupId)) return;

            // 引用反查、合并转发反查与附件下载都在接收循环之外执行，补完再唤醒桌宠
            // 禁止主动回复的群只是不再按概率随机搭话，@、引用与唤醒词仍然生效
            var wake = parsed.MentionsSelf
                       || ContainsWakeWord(text)
                       || (_config.AllowsProactiveReply(groupId) && RollReplyChance());

            // 命令（/model 等）只是控制指令：不写会话历史、不做附件 / 引用补全，
            // 否则命令输入会污染模型读取的上下文；仍按原唤醒条件交给宿主执行。
            if (NapCatCommandText.IsCommand(text))
            {
                if (wake)
                    _wake.RaiseMentioned(
                        groupConversation, text, sender, userId, messageId, parsed.MentionsSelf, null);
                return;
            }

            // 群名没缓存过就后台查一次；本次仍用「群 群号」占位，拿到名字后缓存里会被覆盖
            _groupNames.Request(groupId);
            // 历史记录里留下消息 id、纯正文与发送者，回复里的 [quote:...] 与 [at:昵称] 靠它反查；
            // 「@ 了你 / 引用了谁」也是字段（mentionsSelf / quotedId），展示用的
            // 「发送者（标记）：」只在读取历史时拼
            _store.RecordMessage(
                groupConversation, messageId, text, userId, sender,
                _groupNames.GetDisplayName(groupId),
                parsed.MentionsSelf, parsed.QuotedId);

            if (parsed.Attachments is not null || parsed.QuotedId is not null || parsed.Forwards is not null)
                _ = _enricher.FinalizeAsync(
                    groupConversation,
                    text,
                    sender,
                    userId,
                    messageId,
                    parsed,
                    wake);
            // 命中唤醒词或概率回复后，群里不 @ 也会唤醒桌宠
            else if (wake)
                _wake.RaiseMentioned(
                    groupConversation, text, sender, userId, messageId, parsed.MentionsSelf, null);

            return;
        }

        if (messageType == "private" && conversationId is { } privateConversation)
        {
            // 白名单为空表示不启用白名单，全部放行
            if (_config.AllowedUsers.Count > 0 && !_config.AllowedUsers.Contains(userId)) return;

            // 唤醒词与概率回复只对群聊生效；私聊是否唤醒只取决于 wakeOnPrivateMessage
            var wake = _config.WakeOnPrivateMessage;

            // 命令不写历史、不做补全，只按原唤醒条件交给宿主执行
            if (NapCatCommandText.IsCommand(text))
            {
                if (wake)
                    _wake.RaiseMentioned(
                        privateConversation, text, sender, userId, messageId, parsed.MentionsSelf, null);
                return;
            }

            _store.RecordMessage(
                privateConversation, messageId, text, userId, sender, sender,
                parsed.MentionsSelf, parsed.QuotedId);

            if (parsed.Attachments is not null || parsed.QuotedId is not null || parsed.Forwards is not null)
                _ = _enricher.FinalizeAsync(
                    privateConversation, text, sender, userId, messageId, parsed, wake);
            else if (wake)
                _wake.RaiseMentioned(
                    privateConversation, text, sender, userId, messageId, parsed.MentionsSelf, null);
        }
    }

    /// <summary>消息正文是否含有任一唤醒词（不区分大小写）；未配置唤醒词时始终返回 false。</summary>
    private bool ContainsWakeWord(string text)
    {
        foreach (var word in _config.WakeWords)
        {
            if (text.Contains(word, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>概率回复（仅群聊生效）：非 @、非引用桌宠、也未命中唤醒词的消息，按配置的概率（0-1）随机命中一次唤醒；0 表示关闭。</summary>
    private bool RollReplyChance()
        => _config.ReplyProbability > 0 && Random.Shared.NextDouble() < _config.ReplyProbability;
}
