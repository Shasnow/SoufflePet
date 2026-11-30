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

/// <summary>
/// QQ 官方机器人消息平台：通过 WebSocket 网关接收群聊消息（@ 机器人或全量模式）与单聊消息，
/// 用 REST 接口按会话回复；优先使用被动回复（msg_id + msg_seq），窗口用尽时可按配置回退主动消息。
/// 会话 id 形如 group:&lt;group_openid&gt; 或 private:&lt;user_openid&gt;。
/// </summary>
public sealed partial class QqBotPlugin : PluginBase, IMessagePlatform
{
    /// <summary>每个会话最多保留的历史消息条数。</summary>
    private const int MaxHistoryMessages = 50;

    /// <summary>历史记录里机器人自己发送的消息使用的发送者名称。</summary>
    private const string AssistantLabel = "你";

    /// <summary>最多保留的会话数，超出时淘汰最久未活跃的会话。</summary>
    private const int MaxConversations = 200;

    /// <summary>单个入站附件允许下载的最大字节数。</summary>
    private const long MaxAttachmentBytes = 20L * 1024 * 1024;

    /// <summary>图片附件的发送上限。</summary>
    private const long MaxSendImageBytes = 5L * 1024 * 1024;

    /// <summary>其他文件的发送上限。</summary>
    private const long MaxSendFileBytes = 50L * 1024 * 1024;

    /// <summary>群聊被动回复窗口：5 分钟内最多 5 条。</summary>
    private static readonly TimeSpan PassiveGroupWindow = TimeSpan.FromMinutes(5);
    private const int PassiveGroupLimit = 5;

    /// <summary>单聊被动回复窗口：60 分钟内最多 4 条。</summary>
    private static readonly TimeSpan PassivePrivateWindow = TimeSpan.FromMinutes(60);
    private const int PassivePrivateLimit = 4;

    private static readonly TimeSpan AttachmentDownloadTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http = Ipv4HttpClient.Create();
    private readonly Lock _sync = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly Dictionary<string, List<QqStoredMessage>> _history = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _conversationNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastActive = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PassiveReplyContext> _passive = new(StringComparer.Ordinal);

    /// <summary>已处理的消息 id：官方可能重复推送同一 msg_id，需要用它去重。</summary>
    private readonly HashSet<string> _recentMessageIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _recentMessageIdOrder = new();

    /// <summary>已唤醒过的消息 id：同一条消息可能先来全量事件、再来 @ 事件，只唤醒一次。</summary>
    private readonly HashSet<string> _wokenMessageIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _wokenMessageIdOrder = new();

    /// <summary>去重时最多保留的消息 id 数量。</summary>
    private const int MaxRecentMessageIds = 256;

    private readonly CancellationTokenSource _cts = new();

    /// <summary>会话缓存落盘间隔；只在有变更时写文件。</summary>
    private static readonly TimeSpan CacheSaveInterval = TimeSpan.FromSeconds(5);
    private const string ConversationCacheFileName = "conversations.json";

    private Timer? _cacheSaveTimer;
    private volatile bool _cacheDirty;

    private QqApiClient? _api;
    private QqGateway? _gateway;
    private Task? _pump;
    private bool _stopped;

    private string _appId = string.Empty;
    private string _clientSecret = string.Empty;
    private string _apiBaseUrl = string.Empty;
    private string _wsUrl = string.Empty;
    private HashSet<string> _allowedUsers = [];
    private HashSet<string> _allowedGroups = [];
    /// <summary>允许在平台消息里执行命令的 openid 列表；为空表示禁止本平台执行命令。</summary>
    private HashSet<string> _commandAdmins = [];
    private Dictionary<string, string> _openIdNames = new(StringComparer.Ordinal);
    private bool _wakeOnPrivateMessage = true;

    /// <summary>群聊唤醒词：消息正文命中任意一个即唤醒（无需 @）；为空表示不启用。</summary>
    private string[] _wakeWords = [];

    /// <summary>群聊概率唤醒：未 @、未命中唤醒词时按此概率随机唤醒；0 表示关闭。</summary>
    private double _replyProbability;
    private bool _allowActiveMessage = true;
    private bool _downloadAttachments = true;
    private int _maxReplyChars = 1500;
    private string _attachmentCacheDir = string.Empty;
    private string _rolePrompt = string.Empty;

    /// <summary>平台 id，供工具的 platform 参数使用。</summary>
    public string Id => "qqbot";

    /// <summary>只有插件设置里「命令管理员」列出的 openid 才能在平台消息里执行 /model 等命令。</summary>
    public bool AllowsPlatformCommands(string? senderId)
        => senderId is { Length: > 0 } && _commandAdmins.Contains(senderId.Trim());

    /// <summary>平台提示词，交给宿主注入系统提示词；未配置时返回 null（不注入）。</summary>
    public string? PlatformPrompt => _rolePrompt.Length == 0 ? null : _rolePrompt;

    /// <summary>收到需要桌宠处理的消息时触发，由宿主订阅后唤醒桌宠。</summary>
    public event EventHandler<PlatformIncomingMessage>? OnMentioned;

    protected override Task OnInitializedAsync(CancellationToken cancellationToken)
    {
        ReadConfiguration();
        LoadConversationCache();
        _cacheSaveTimer = new Timer(
            _ => SaveConversationCacheIfDirty(),
            null,
            CacheSaveInterval,
            CacheSaveInterval);

        if (_appId.Length == 0 || _clientSecret.Length == 0)
        {
            Context.Logger.LogWarning("QQ 机器人尚未配置 appId / clientSecret，插件保持注册但不会连接");
            return Task.CompletedTask;
        }

        if (!Uri.TryCreate(_apiBaseUrl, UriKind.Absolute, out var apiBase)
            || apiBase.Scheme is not ("http" or "https"))
        {
            Context.Logger.LogWarning("QQ 机器人 API 地址无效：{Url}，插件不会发起连接", _apiBaseUrl);
            return Task.CompletedTask;
        }

        if (!Uri.TryCreate(_wsUrl, UriKind.Absolute, out var wsUri)
            || wsUri.Scheme is not ("ws" or "wss"))
        {
            Context.Logger.LogWarning("QQ 机器人 WebSocket 地址无效：{Url}，插件不会发起连接", _wsUrl);
            return Task.CompletedTask;
        }

        var api = new QqApiClient(_appId, _clientSecret, _apiBaseUrl, Context.Logger);
        _api = api;

        Context.Logger.LogInformation(
            "QQ 机器人平台将连接 {Url}；单聊白名单 {Users} 个，群白名单 {Groups} 个",
            _wsUrl,
            _allowedUsers.Count,
            _allowedGroups.Count);

        var gateway = new QqGateway(wsUri, api.GetAccessTokenAsync, HandleDispatchAsync, Context.Logger);
        _gateway = gateway;
        _pump = Task.Run(() => gateway.RunAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>向指定会话发送消息；conversationId 形如 group:&lt;group_openid&gt; 或 private:&lt;user_openid&gt;。</summary>
    public async Task SendMessageAsync(string conversationId, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;

        var api = _api ?? throw new InvalidOperationException(
            "QQ 机器人尚未配置 appId / clientSecret，无法发送消息。");
        var target = ParseTarget(conversationId);

        await _sendGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var chunks = SplitMessage(message.Trim(), _maxReplyChars).ToList();
            if (chunks.Count == 0) return;

            var slots = CountPassiveSlots(target);
            if (slots < chunks.Count && !_allowActiveMessage)
            {
                throw new InvalidOperationException(
                    $"被动回复窗口仅剩 {slots} 条，待发送 {chunks.Count} 条，且未开启主动消息回退。");
            }

            foreach (var chunk in chunks)
            {
                var passive = TryCreatePassiveReply(target);
                if (passive is null && !_allowActiveMessage)
                {
                    throw new InvalidOperationException(
                        "被动回复窗口已过期或条数用尽，且未开启主动消息回退。");
                }

                var sentId = await api
                    .SendTextAsync(target, chunk, passive, _cts.Token)
                    .ConfigureAwait(false);

                if (passive is not null) MarkPassiveSent(target, passive);

                // 出站消息不会作为网关事件回传，主动写入历史，否则读取历史时只能看到用户消息
                RecordMessage(ConversationKey(target), AssistantLabel, chunk, null);

                Context.Logger.LogInformation(
                    "已向 {Conversation} 发送消息（{Mode}）{MessageId}",
                    ConversationKey(target),
                    passive is not null ? "被动回复" : "主动消息",
                    sentId ?? "-");
            }
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>向指定会话发送本地图片或文件。</summary>
    public async Task SendAttachmentAsync(string conversationId, PlatformAttachment attachment)
    {
        var api = _api ?? throw new InvalidOperationException(
            "QQ 机器人尚未配置 appId / clientSecret，无法发送附件。");
        var target = ParseTarget(conversationId);

        var path = Path.GetFullPath(attachment.FilePath);
        if (!File.Exists(path))
            throw new InvalidOperationException($"文件不存在：{path}");

        var limit = attachment.Kind == PlatformAttachmentKind.Image
            ? MaxSendImageBytes
            : MaxSendFileBytes;
        if (new FileInfo(path).Length > limit)
        {
            throw new InvalidOperationException(
                $"附件超过 {limit / 1024 / 1024} MB 上限：{path}");
        }

        await _sendGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // 上传期间窗口可能过期，这里只判断「当前是否还有被动回复资格」，
            // 真正的 passive 参数在发送前再创建，避免创建一个立即丢弃的对象。
            if (CountPassiveSlots(target) == 0 && !_allowActiveMessage)
            {
                throw new InvalidOperationException(
                    "被动回复窗口已过期或条数用尽，且未开启主动消息回退。");
            }

            var fileType = attachment.Kind == PlatformAttachmentKind.Image ? 1 : 4;
            var fileInfo = await api
                .UploadAsync(target, path, fileType, _cts.Token)
                .ConfigureAwait(false);

            var passive = TryCreatePassiveReply(target);
            if (passive is null && !_allowActiveMessage)
            {
                Context.Logger.LogWarning(
                    "QQ 附件已上传，但被动回复窗口在上传期间关闭且未开启主动消息，文件未发送");
                throw new InvalidOperationException(
                    "上传期间被动回复窗口已关闭，且未开启主动消息回退。");
            }

            await api
                .SendMediaAsync(target, fileInfo, passive, _cts.Token)
                .ConfigureAwait(false);

            if (passive is not null) MarkPassiveSent(target, passive);

            var attachmentName = attachment.DisplayName ?? Path.GetFileName(path);
            RecordMessage(
                ConversationKey(target),
                AssistantLabel,
                $"[{(attachment.Kind == PlatformAttachmentKind.Image ? "图片" : "文件")}] {attachmentName}",
                null);

            Context.Logger.LogInformation(
                "已向 {Conversation} 发送附件「{Name}」（{Mode}）",
                ConversationKey(target),
                attachmentName,
                passive is not null ? "被动回复" : "主动消息");
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>列出本次运行期间收到过消息的会话，按最近活跃排序。</summary>
    public Task<IReadOnlyList<PlatformConversation>> GetConversationsAsync()
    {
        lock (_sync)
        {
            IReadOnlyList<PlatformConversation> list = _history
                .Where(pair => pair.Value.Count > 0)
                .OrderByDescending(pair =>
                    _lastActive.TryGetValue(pair.Key, out var time) ? time : DateTimeOffset.MinValue)
                .Select(pair => new PlatformConversation(
                    pair.Key,
                    _conversationNames.GetValueOrDefault(pair.Key)))
                .ToList();
            return Task.FromResult(list);
        }
    }

    /// <summary>读取该会话本次运行期间缓存的消息。</summary>
    public Task<string> GetMessagesAsync(string conversationId, int limit = 20)
    {
        var id = NormalizeConversationId(conversationId);
        if (id.Length == 0) return Task.FromResult(string.Empty);

        var count = Math.Clamp(limit, 1, MaxHistoryMessages);
        lock (_sync)
        {
            if (!_history.TryGetValue(id, out var history) || history.Count == 0)
                return Task.FromResult(string.Empty);

            return Task.FromResult(
                string.Join('\n', history
                    .Skip(Math.Max(0, history.Count - count))
                    .Select(message => message.FormatLine())));
        }
    }

    /// <summary>一条入站消息建立的被动回复上下文。</summary>
    private sealed class PassiveReplyContext
    {
        public PassiveReplyContext(string messageId)
        {
            MessageId = messageId;
            ReceivedAt = DateTimeOffset.Now;
        }

        public string MessageId { get; }

        public DateTimeOffset ReceivedAt { get; }

        /// <summary>下一条被动回复的 msg_seq，同一 msg_id 下递增。</summary>
        public int NextSeq { get; set; } = 1;

        /// <summary>已发送的被动回复条数。</summary>
        public int ReplyCount { get; set; }
    }

    /// <summary>落盘的会话缓存。</summary>
    private sealed class ConversationCache
    {
        public List<ConversationCacheEntry> Conversations { get; set; } = [];
    }

    private sealed class ConversationCacheEntry
    {
        public string Id { get; set; } = string.Empty;

        public string? Name { get; set; }

        public DateTimeOffset LastActive { get; set; }

        public List<QqStoredMessage> Messages { get; set; } = [];
    }
}

/// <summary>
/// 会话里的一条消息：只存正文与发送者昵称，「发送者：正文」这类展示行在读取时拼，
/// 这样上报给宿主的正文天然不带前缀（宿主据此识别命令）。
/// 行内不重复会话 id：读历史与唤醒上下文本来就在该会话的上下文里。
/// </summary>
internal sealed record QqStoredMessage(string Sender, string Text)
{
    /// <summary>渲染成给人 / 模型看的整行；只在读取侧拼接，正文本身不带前缀。</summary>
    public string FormatLine() => $"{Sender}：{Text}";
}