// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Plugins.NapCat.Configuration;

/// <summary>插件配置：连接参数、白名单、唤醒策略、分段、附件与群管理。</summary>
internal sealed class NapCatConfig
{
    public string WsUrl { get; init; } = "ws://127.0.0.1:3001";

    public string AccessToken { get; init; } = string.Empty;

    public HashSet<long> AllowedUsers { get; init; } = [];

    public HashSet<long> AllowedGroups { get; init; } = [];

    /// <summary>允许在平台消息里执行命令（/model、/stop、/help）的 QQ 号；为空表示禁止本平台执行命令。</summary>
    public HashSet<long> CommandAdmins { get; init; } = [];

    public bool WakeOnPrivateMessage { get; init; } = true;

    /// <summary>唤醒词（仅群聊生效）：消息正文只要含有其中任意一个（不区分大小写）就唤醒桌宠（无需 @）；为空表示不启用。</summary>
    public string[] WakeWords { get; init; } = [];

    /// <summary>
    /// 唤醒时附带上一次回复之后的消息（最多这么多条），让模型不必主动调用 get_platform_messages；
    /// 0 表示不附带上下文。
    /// </summary>
    public int WakeContextMessages { get; init; } = 50;

    /// <summary>概率回复（仅群聊生效）：非 @、非引用桌宠、也未命中唤醒词的消息，按此概率（0-1）随机唤醒桌宠；0 表示关闭。</summary>
    public double ReplyProbability { get; init; }

    /// <summary>禁止主动回复的群号：这些群里不再按概率随机搭话，@、引用与唤醒词仍然生效。</summary>
    public HashSet<long> ProactiveReplyBlockedGroups { get; init; } = [];

    /// <summary>是否把戳一戳事件转发给桌宠，由大语言模型决定怎么回复。</summary>
    public bool PokeLlmReply { get; init; }

    /// <summary>自动回戳的概率（0-1）；0 表示不回戳，1 表示每次必回。</summary>
    public double PokeBackProbability { get; init; }

    /// <summary>同一用户戳一戳的响应冷却秒数；0 表示不冷却。</summary>
    public int PokeCooldownSeconds { get; init; } = 60;

    /// <summary>跟戳概率（0-1）：别人戳的是其他用户时，桌宠按此概率跟着戳被戳的人；0 表示关闭。</summary>
    public double FollowPokeProbability { get; init; }

    /// <summary>分段正则：命中的内容作为分段点被移除，把回复切成多段；留空表示不分段。</summary>
    public string SegmentRegex { get; init; } = string.Empty;

    /// <summary>内容过滤正则：命中的内容从每段文本里移除；留空表示不过滤。</summary>
    public string SegmentFilterRegex { get; init; } = string.Empty;

    /// <summary>分段长度上限：消息字数超过此值时不分段（也不加分段延迟），默认 150。</summary>
    public int SegmentMaxMessageChars { get; init; } = 150;

    /// <summary>分段之间每字延迟（毫秒）：实际间隔 = 下一句字数 × 此值；0 表示不延迟。</summary>
    public int SegmentDelayMsPerChar { get; init; }

    /// <summary>单段之间的最大延迟（毫秒），避免长句等待过久。</summary>
    public int SegmentMaxDelayMs { get; init; } = 3000;

    /// <summary>是否把收到的图片/文件下载到本地，并把路径写进消息。</summary>
    public bool DownloadAttachments { get; init; } = true;

    /// <summary>附件缓存目录（绝对路径）。</summary>
    public string AttachmentCacheDir { get; init; } = string.Empty;

    /// <summary>平台提示词里的身份说明（例如「你正在托管主人的 QQ」），注入系统提示词；为空则不注入。</summary>
    public string RolePrompt { get; init; } = string.Empty;

    /// <summary>允许群管理工具操作的群号；为空表示不暴露群管理工具。</summary>
    public HashSet<long> ManagedGroups { get; init; } = [];

    /// <summary>是否自动审批加群申请。</summary>
    public bool AutoApproveJoin { get; init; } = true;

    /// <summary>自动审批生效的群号；为空表示全部群。</summary>
    public HashSet<long> ApproveGroups { get; init; } = [];

    /// <summary>同意关键词：验证信息含有任意一个就同意；为空表示无需验证信息，直接同意。</summary>
    public string[] ApproveKeywords { get; init; } = [];

    /// <summary>拒绝关键词：验证信息含有任意一个就拒绝，优先级高于同意关键词。</summary>
    public string[] RejectKeywords { get; init; } = [];

    /// <summary>自动拒绝申请时返回给申请人的理由。</summary>
    public string RejectReason { get; init; } = "未通过群自动审核";

    /// <summary>是否启用群管理工具（需要至少配置一个群号）。</summary>
    public bool HasManagedGroups => ManagedGroups.Count > 0;

    /// <summary>该群是否允许执行群管理操作；空数组表示拒绝所有群。</summary>
    public bool CanManage(long groupId) => ManagedGroups.Contains(groupId);

    /// <summary>该群是否参与入群自动审批。</summary>
    public bool ShouldAutoApprove(long groupId) => ApproveGroups.Count == 0 || ApproveGroups.Contains(groupId);

    /// <summary>该群是否允许概率回复（主动搭话）；唤醒词不受影响。</summary>
    public bool AllowsProactiveReply(long groupId) => !ProactiveReplyBlockedGroups.Contains(groupId);

    /// <summary>读取插件配置；缺省值与 plugin.json 的默认段保持一致。</summary>
    public static NapCatConfig Load(JsonElement? config, string pluginDirectory)
    {
        var cacheDir = PluginConfigReader.GetString(config, "attachmentCacheDir", "attachments").Trim();
        if (cacheDir.Length == 0) cacheDir = "attachments";

        var rejectReason = PluginConfigReader.GetString(config, "rejectReason", "未通过群自动审核").Trim();
        if (rejectReason.Length == 0) rejectReason = "未通过群自动审核";

        return new NapCatConfig
        {
            WsUrl = PluginConfigReader.GetString(config, "wsUrl", "ws://127.0.0.1:3001"),
            AccessToken = PluginConfigReader.GetString(config, "accessToken", string.Empty),
            AllowedUsers = PluginConfigReader.GetIdSet(config, "allowedUsers"),
            AllowedGroups = PluginConfigReader.GetIdSet(config, "allowedGroups"),
            CommandAdmins = PluginConfigReader.GetIdSet(config, "commandAdmins"),
            WakeOnPrivateMessage = PluginConfigReader.GetBool(config, "wakeOnPrivateMessage", true),
            WakeWords = PluginConfigReader.GetWords(config, "wakeWords"),
            WakeContextMessages = Math.Clamp(PluginConfigReader.GetInt32(config, "wakeContextMessages", 50), 0, 200),
            ReplyProbability = Math.Clamp(PluginConfigReader.GetDouble(config, "replyProbability", 0), 0, 1),
            ProactiveReplyBlockedGroups = PluginConfigReader.GetIdSet(config, "proactiveReplyBlockedGroups"),
            PokeLlmReply = PluginConfigReader.GetBool(config, "pokeLlmReply", false),
            PokeBackProbability = Math.Clamp(PluginConfigReader.GetDouble(config, "pokeBackProbability", 0), 0, 1),
            PokeCooldownSeconds = Math.Clamp(PluginConfigReader.GetInt32(config, "pokeCooldownSeconds", 60), 0, 86400),
            FollowPokeProbability = Math.Clamp(PluginConfigReader.GetDouble(config, "followPokeProbability", 0), 0, 1),
            SegmentRegex = PluginConfigReader.GetString(config, "segmentRegex", string.Empty).Trim(),
            SegmentFilterRegex = PluginConfigReader.GetString(config, "segmentFilterRegex", string.Empty).Trim(),
            SegmentMaxMessageChars = Math.Clamp(PluginConfigReader.GetInt32(config, "segmentMaxMessageChars", 150), 1, 4000),
            SegmentDelayMsPerChar = Math.Clamp(PluginConfigReader.GetInt32(config, "segmentDelayMsPerChar", 0), 0, 500),
            SegmentMaxDelayMs = Math.Clamp(PluginConfigReader.GetInt32(config, "segmentMaxDelayMs", 3000), 0, 60000),
            DownloadAttachments = PluginConfigReader.GetBool(config, "downloadAttachments", true),
            RolePrompt = PluginConfigReader.GetString(config, "rolePrompt", string.Empty).Trim(),
            ManagedGroups = PluginConfigReader.GetIdSet(config, "managedGroups"),
            AutoApproveJoin = PluginConfigReader.GetBool(config, "autoApproveJoin", true),
            ApproveGroups = PluginConfigReader.GetIdSet(config, "approveGroups"),
            ApproveKeywords = PluginConfigReader.GetWords(config, "approveKeywords"),
            RejectKeywords = PluginConfigReader.GetWords(config, "rejectKeywords"),
            RejectReason = rejectReason,
            AttachmentCacheDir = Path.GetFullPath(
                Path.IsPathRooted(cacheDir) ? cacheDir : Path.Combine(pluginDirectory, cacheDir)),
        };
    }
}
