// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.NapCat.Common;
using SoufflePet.Plugins.NapCat.Configuration;
using SoufflePet.Plugins.NapCat.Contracts;

namespace SoufflePet.Plugins.NapCat.Messaging;

/// <summary>通过 OneBot action 向会话发送文本、图片与文件，并记录自己发出的消息 id。</summary>
internal sealed class NapCatSender : INapCatSender
{
    /// <summary>图片作为消息段发送时的最大字节数（base64 编码会膨胀）。</summary>
    private const long MaxSendImageBytes = 5L * 1024 * 1024;

    /// <summary>文件走 base64 上传的上限；更大的文件传本地绝对路径，避免内存与 WebSocket 压力。</summary>
    private const long MaxBase64FileBytes = 10L * 1024 * 1024;

    private readonly ILogger _logger;
    private readonly INapCatConnection _connection;
    private readonly INapCatHistoryStore _store;
    private readonly NapCatConfig _config;
    private readonly NapCatSelfIdentity _identity;
    private readonly NapCatOutboundText _outbound;

    /// <summary>自身昵称：首次发送时用 get_login_info 取一次，取不到就退回自己的 QQ 号。</summary>
    private string? _selfSender;

    /// <summary>昵称是否已经尝试解析过（失败也置位，避免每条消息都重试 get_login_info）。</summary>
    private bool _selfSenderResolved;

    public NapCatSender(
        ILogger logger,
        INapCatConnection connection,
        INapCatHistoryStore store,
        NapCatConfig config,
        NapCatSelfIdentity identity)
    {
        _logger = logger;
        _connection = connection;
        _store = store;
        _config = config;
        _identity = identity;
        _outbound = new NapCatOutboundText(logger, config.SegmentRegex, config.SegmentFilterRegex);
    }

    /// <summary>
    /// 向指定会话发送文本：先解析开头的引用标记，再按分段正则切分并过滤内容，
    /// 每条之间按下一句的长度计算间隔（模拟打字速度），避免长回复瞬间刷屏。
    /// 带引用标记时，第一段会带上 reply 段引用对应消息。
    /// </summary>
    public async Task SendMessageAsync((string Kind, long Id) conversation, string message)
    {
        if (!_connection.IsConnected)
            throw new InvalidOperationException("NapCat WebSocket 未连接，消息没有发送。");

        var text = message.Trim();
        if (text.Length == 0) return;

        // 回复开头可以带 [quote:被引用的原句]，解析成真实引用；标记本身不发给对方
        var conversationId = NapCatConversationId.Format(conversation.Kind, conversation.Id);
        var replyTo = _outbound.ExtractQuoteMarker(
            ref text,
            quote => _store.ResolveQuoteTarget(conversationId, quote));
        if (text.Length == 0) return;

        // [at:...] 先解析成占位符，避免分段时把标记切成两半
        var isGroup = conversation.Kind == "group";
        text = _outbound.PrepareAtMarkers(
            text,
            isGroup,
            target => ResolveAtTarget(conversationId, target));

        // 超过长度上限时不分段（也不加分段延迟），只做内容过滤后整条发送
        var enableSegmentation = text.Length <= _config.SegmentMaxMessageChars;
        var chunks = _outbound.BuildChunks(text, enableSegmentation);
        if (chunks.Count == 0) return;

        var selfSender = await ResolveSelfSenderAsync().ConfigureAwait(false);

        for (var index = 0; index < chunks.Count; index++)
        {
            // 间隔按「下一句」长度计算：分段模式下，发第 2 条起先等待与本条长度相关的时间
            if (index > 0 && enableSegmentation)
            {
                var delay = NapCatOutboundText.ComputeDelay(
                    chunks[index],
                    _config.SegmentDelayMsPerChar,
                    _config.SegmentMaxDelayMs);
                if (delay > 0)
                    await Task.Delay(delay, _connection.ShutdownToken).ConfigureAwait(false);
            }

            var parameters = BuildTextParameters(
                conversation,
                chunks[index],
                index == 0 ? replyTo : null);

            try
            {
                var response = await _connection.SendActionAsync(
                        isGroup ? "send_group_msg" : "send_private_msg",
                        parameters)
                    .ConfigureAwait(false);

                // 自己说过的话也记进历史：模型读上下文、按内容引用自己的发言都靠它（需要 message_id）
                var sentId = NapCatResponses.GetSentMessageId(response);
                if (sentId is null) _logger.LogDebug("NapCat 发送响应缺少 message_id，本条自身消息无法被引用");
                _store.RecordSentMessage(
                    conversationId, sentId, NapCatOutboundText.DisplayText(chunks[index]), selfSender, _identity.Value);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 单段失败（含 at 段被平台拒绝）不中断后续分段，前面已发的内容照常保留
                _logger.LogWarning(ex, "发送第 {Index} 段消息失败", index + 1);
                continue;
            }
        }

        _logger.LogInformation(
            "已向{Kind} {Id} 发送 {Count} 段消息",
            isGroup ? "群" : "用户",
            conversation.Id,
            chunks.Count);
    }

    /// <summary>
    /// 发送命令回执：命令的输入与回执都不进入会话历史，因此这里既不分段、也不记录自身消息，
    /// 而是把整条文本作为一条消息发出（命令回执通常很短），避免回执被模型当成对话内容。
    /// </summary>
    public async Task SendCommandReplyAsync((string Kind, long Id) conversation, string message)
    {
        if (!_connection.IsConnected)
            throw new InvalidOperationException("NapCat WebSocket 未连接，消息没有发送。");

        var text = message.Trim();
        if (text.Length == 0) return;

        var parameters = BuildTextParameters(conversation, text, replyToMessageId: null);
        await _connection.SendActionAsync(
                conversation.Kind == "group" ? "send_group_msg" : "send_private_msg",
                parameters)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 把 @ 标记里的目标解析成 QQ 号：支持 all（@全体成员）、直接写 QQ 号，
    /// 以及按昵称在会话历史里反查；解析不出时返回 null。
    /// </summary>
    private string? ResolveAtTarget(string conversationId, string target)
    {
        var value = target.Trim();
        if (value.Length == 0) return null;

        if (value.Equals("all", StringComparison.OrdinalIgnoreCase)
            || value is "全体成员" or "所有人" or "全体")
            return "all";

        if (value.Length is >= 5 and <= 12
            && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var userId)
            && userId > 0)
            return userId.ToString(CultureInfo.InvariantCulture);

        // 排除桌宠自己：自消息现在也带自己的 QQ 号，否则 [at:自己的昵称] 会 @ 到自己
        var found = _store.FindUserIdBySender(conversationId, value, _identity.Value);
        return found > 0 ? found.ToString(CultureInfo.InvariantCulture) : null;
    }

    /// <summary>
    /// 发送附件：图片走消息段（base64），文件走 upload_group_file / upload_private_file；
    /// 小文件用 base64 避免路径权限差异，大文件保留绝对路径减少内存占用。
    /// </summary>
    public async Task SendAttachmentAsync(
        (string Kind, long Id) conversation,
        PlatformAttachment attachment)
    {
        var path = Path.GetFullPath(attachment.FilePath);
        if (!File.Exists(path))
            throw new InvalidOperationException($"文件不存在：{path}");

        var name = string.IsNullOrWhiteSpace(attachment.DisplayName)
            ? Path.GetFileName(path)
            : attachment.DisplayName.Trim();

        if (!_connection.IsConnected)
            throw new InvalidOperationException("NapCat WebSocket 未连接，附件没有发送。");

        var isGroup = conversation.Kind == "group";
        if (attachment.Kind == PlatformAttachmentKind.Image)
        {
            await SendImageAsync(conversation, path, name).ConfigureAwait(false);
        }
        else
        {
            await SendFileAsync(conversation, path, name).ConfigureAwait(false);
        }

        _logger.LogInformation(
            "已向{Kind} {Id} 发送{Label}「{Name}」",
            isGroup ? "群" : "用户",
            conversation.Id,
            attachment.Kind == PlatformAttachmentKind.Image ? "图片" : "文件",
            name);
    }

    /// <summary>图片按 OneBot 消息段发送：数组格式避免 CQ 码转义，base64 不依赖 NapCat 的文件权限。</summary>
    private async Task SendImageAsync((string Kind, long Id) conversation, string path, string name)
    {
        var info = new FileInfo(path);
        if (info.Length > MaxSendImageBytes)
            throw new InvalidOperationException(
                $"图片「{name}」大小为 {info.Length} 字节，超过 {MaxSendImageBytes} 的发送上限。");

        var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        var parameters = BuildMessageParameters(
            conversation,
            new object[]
            {
                new Dictionary<string, object?>
                {
                    ["type"] = "image",
                    ["data"] = new Dictionary<string, object?>
                    {
                        ["file"] = "base64://" + Convert.ToBase64String(bytes),
                    },
                },
            });

        var response = await _connection.SendActionAsync(
                conversation.Kind == "group" ? "send_group_msg" : "send_private_msg",
                parameters)
            .ConfigureAwait(false);

        _store.RecordSentMessage(
            NapCatConversationId.Format(conversation.Kind, conversation.Id),
            NapCatResponses.GetSentMessageId(response),
            $"[图片] {name}",
            await ResolveSelfSenderAsync().ConfigureAwait(false),
            _identity.Value);
    }

    /// <summary>文件走平台上传接口；小文件用 base64，大文件传绝对路径。</summary>
    private async Task SendFileAsync((string Kind, long Id) conversation, string path, string name)
    {
        var info = new FileInfo(path);
        var file = info.Length <= MaxBase64FileBytes
            ? "base64://" + Convert.ToBase64String(await File.ReadAllBytesAsync(path).ConfigureAwait(false))
            : path;

        var isGroup = conversation.Kind == "group";
        var parameters = new Dictionary<string, object?>
        {
            [isGroup ? "group_id" : "user_id"] = conversation.Id,
            ["file"] = file,
            ["name"] = name,
        };

        await _connection.SendActionAsync(
                isGroup ? "upload_group_file" : "upload_private_file",
                parameters)
            .ConfigureAwait(false);

        _store.RecordSentMessage(
            NapCatConversationId.Format(conversation.Kind, conversation.Id),
            null, // 上传接口不返回 message_id，文件消息无法被后续引用
            $"[文件] {name}",
            await ResolveSelfSenderAsync().ConfigureAwait(false),
            _identity.Value);
    }

    /// <summary>
    /// 构造文本消息参数：正文里的 [at:...] 解析成 at 段，需要引用时再补 reply 段；
    /// 没有任何标记时沿用纯文本加 auto_escape，避免正文里的 CQ 码被平台当成消息段解析。
    /// </summary>
    private static Dictionary<string, object?> BuildTextParameters(
        (string Kind, long Id) conversation,
        string text,
        string? replyToMessageId)
    {
        var parameters = new Dictionary<string, object?>
        {
            [conversation.Kind == "group" ? "group_id" : "user_id"] = conversation.Id,
        };

        var body = NapCatOutboundText.BuildMessageBody(text);
        if (string.IsNullOrWhiteSpace(replyToMessageId))
        {
            parameters["message"] = body;
            if (body is string) parameters["auto_escape"] = true;
            return parameters;
        }

        var segments = body as List<object>;
        if (segments is null) segments = [NapCatOutboundText.TextSegment((string)body)];
        segments.Insert(0, new Dictionary<string, object?>
        {
            ["type"] = "reply",
            ["data"] = new Dictionary<string, object?> { ["id"] = replyToMessageId },
        });
        parameters["message"] = segments;
        return parameters;
    }

    /// <summary>取自身昵称用作历史里的发送者：首次调用 get_login_info，失败时退回自己的 QQ 号（失败结果同样缓存，避免每次发送都重试）。</summary>
    private async Task<string?> ResolveSelfSenderAsync()
    {
        if (_selfSenderResolved) return _selfSender;

        _selfSenderResolved = true;
        try
        {
            var response = await _connection
                .SendActionAsync("get_login_info", new Dictionary<string, object?>())
                .ConfigureAwait(false);
            if (PluginJson.TryGetObject(response, "data", out var data))
            {
                var nickname = PluginJson.GetString(data.Value, "nickname");
                if (string.IsNullOrWhiteSpace(nickname))
                {
                    var id = PluginJson.GetInt64(data.Value, "user_id");
                    if (id > 0) nickname = id.ToString(CultureInfo.InvariantCulture);
                }

                if (!string.IsNullOrWhiteSpace(nickname)) _selfSender = nickname.Trim();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "获取自身昵称失败，历史里退回用 QQ 号记录");
        }

        if (_selfSender is { Length: > 0 }) return _selfSender;

        var selfId = _identity.Value;
        return selfId > 0 ? selfId.ToString(CultureInfo.InvariantCulture) : null;
    }

    /// <summary>构造附件消息参数：附件用消息段数组，不设置 auto_escape。</summary>
    private static Dictionary<string, object?> BuildMessageParameters(
        (string Kind, long Id) conversation,
        object message) => new()
    {
        [conversation.Kind == "group" ? "group_id" : "user_id"] = conversation.Id,
        ["message"] = message,
    };
}
