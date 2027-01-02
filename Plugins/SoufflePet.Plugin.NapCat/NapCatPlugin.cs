// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.NapCat.Common;
using SoufflePet.Plugins.NapCat.Configuration;
using SoufflePet.Plugins.NapCat.Contracts;
using SoufflePet.Plugins.NapCat.Events;
using SoufflePet.Plugins.NapCat.Features;
using SoufflePet.Plugins.NapCat.History;
using SoufflePet.Plugins.NapCat.Messaging;
using SoufflePet.Plugins.NapCat.Support;
using SoufflePet.Plugins.NapCat.Transport;

namespace SoufflePet.Plugins.NapCat;

/// <summary>
/// NapCat（OneBot 11）消息平台：以正向 WebSocket 客户端连接 NapCat，接收消息事件并用同一连接发送 action。
/// 群聊里 @ 到桌宠、群聊里命中唤醒词（无需 @）、以及允许用户的私聊会通过
/// <see cref="OnMentioned" /> 主动唤醒桌宠；还可为群聊配置概率回复，让非 @、非引用、未命中唤醒词的消息也按概率随机唤醒。
/// 插件始终忽略桌宠自己发出的消息，避免自己回复自己。
/// 支持按会话 id（group:群号 / private:QQ号）读写指定会话的消息。
/// 同时提供群管理工具（禁言、解除禁言、全员禁言、踢出成员、修改群名片、查询成员），并按配置自动审批加群申请。
/// 还提供撤回消息工具：自己的消息限 2 分钟内，群管理员可以撤回其他普通成员的消息。
/// 收到戳一戳时可以转发给桌宠智能回复，或按概率自动回戳，并对同一用户做冷却。
/// 回复里可以用 [quote:被引用的原句] 引用消息、用 [at:QQ号或昵称] @ 别人，插件会把它们替换成真实消息段。
/// </summary>
/// <remarks>
/// 本类只做装配与平台契约实现：事件分派、消息路由、补全、唤醒、历史同步、群管理与发送
/// 分别由 <c>Events</c> / <c>History</c> / <c>Features</c> / <c>Messaging</c> / <c>Support</c> 下的协作者承担。
/// </remarks>
public sealed class NapCatPlugin : PluginBase, IMessagePlatform
{
    /// <summary>告诉模型如何主动引用消息与 @ 别人；插件会把标记替换成真实消息段。</summary>
    private const string InteractionHint =
        "需要引用某条消息时，在回复开头写 [quote:消息 id]，"
        + "也可以写 [quote:被引用的原句片段] 让插件按内容反查。"
        + "需要 @ 某人时写 [at:QQ号或昵称]，[at:all] 表示 @全体成员。"
        + "插件会把这些标记替换成真实引用和 @；不需要时就不要写。使用qq_withdraw_message 撤回消息。";

    private readonly NapCatSelfIdentity _identity = new();

    private NapCatConfig _config = new();
    private INapCatConnection? _connection;
    private INapCatHistoryStore? _store;
    private INapCatSender? _sender;
    private NapCatHistorySynchronizer? _history;
    private NapCatEventDispatcher? _dispatcher;
    private NapCatMessageRouter? _router;
    private NapCatGroupTools? _groupTools;
    private NapCatWithdrawTools? _withdrawTools;

    /// <summary>平台 id，供工具的 platform 参数使用。</summary>
    public string Id => "napcat";

    /// <summary>平台提示词：角色说明（用户配置）加上引用与 @ 的写法，交给宿主注入系统提示词。</summary>
    public string? PlatformPrompt => _config.RolePrompt.Length == 0
        ? InteractionHint
        : _config.RolePrompt + "\n" + InteractionHint;

    /// <summary>收到需要桌宠处理的消息时触发，由宿主订阅后唤醒桌宠。</summary>
    public event EventHandler<PlatformIncomingMessage>? OnMentioned;

    /// <summary>只有插件设置里「命令管理员」列出的 QQ 号才能在平台消息里执行 /model 等命令。</summary>
    public bool AllowsPlatformCommands(string? senderId) =>
        long.TryParse(senderId?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var userId)
        && _config.CommandAdmins.Contains(userId);

    protected override Task OnInitializedAsync(CancellationToken cancellationToken)
    {
        _config = NapCatConfig.Load(Context.Configuration, Context.PluginDirectory);

        var store = new NapCatConversationStore(Context.Logger, Context.DataDirectory);
        store.Load();
        store.StartAutoSave();
        _store = store;

        var connection = new NapCatConnection(Context.Logger, _config.AccessToken, HandleEvent);
        _connection = connection;
        // 每次连上（含重连）都补拉一次历史，把桌宠离线期间的消息补进本地会话缓存
        connection.Connected += () => _ = _history?.BackfillAsync();

        var groupNames = new NapCatGroupNameResolver(Context.Logger, connection, store);
        _sender = new NapCatSender(Context.Logger, connection, store, _config, _identity);

        var downloader = new NapCatAttachmentDownloader(
            Context.Logger,
            _config.AttachmentCacheDir,
            connection.ShutdownToken);
        // 启动时后台清理超过保留期的附件，避免缓存目录无限增长
        _ = Task.Run(downloader.CleanupExpired, CancellationToken.None);

        // 引用反查也要下载被引用的图片 / 文件，摘要里带上本地路径，模型才能读取
        var quotes = new NapCatQuoteTracker(Context.Logger, connection, downloader, _config);

        var forwardResolver = new NapCatForwardResolver(Context.Logger, connection, _identity);
        var groupAdmin = new NapCatGroupAdmin(Context.Logger, connection, _config);
        _groupTools = new NapCatGroupTools(groupAdmin, _config);
        _withdrawTools = new NapCatWithdrawTools(
            new NapCatMessageWithdraw(Context.Logger, connection, _config, store, _identity));
        var joinApprover = new NapCatGroupJoinApprover(Context.Logger, connection, _config);

        var wake = new NapCatWakeService(store, _config, _identity, Id, groupNames, EmitMentioned);
        var enricher = new NapCatMessageEnricher(
            Context.Logger,
            store,
            downloader,
            forwardResolver,
            quotes,
            wake,
            _identity);
        _router = new NapCatMessageRouter(
            Context.Logger,
            _config,
            store,
            _identity,
            groupNames,
            enricher,
            wake);
        var pokeResponder = new NapCatPokeResponder(
            Context.Logger,
            connection,
            _config,
            _identity,
            wake.HandlePokeResponse);
        _dispatcher = new NapCatEventDispatcher(
            Context.Logger,
            connection,
            _router,
            pokeResponder,
            joinApprover,
            _identity);
        _history = new NapCatHistorySynchronizer(
            Context.Logger,
            connection,
            store,
            _config,
            _identity,
            forwardResolver,
            quotes);

        if (!Uri.TryCreate(_config.WsUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != "ws" && uri.Scheme != "wss"))
        {
            Context.Logger.LogWarning("NapCat WebSocket 地址无效：{Url}，插件不会发起连接", _config.WsUrl);
            return Task.CompletedTask;
        }

        Context.Logger.LogInformation(
            "NapCat 平台将连接 {Url}；私聊白名单 {Users} 个，群白名单 {Groups} 个，可管理群 {ManagedGroups} 个，自动审批加群 {AutoApprove}",
            _config.WsUrl,
            _config.AllowedUsers.Count,
            _config.AllowedGroups.Count,
            _config.ManagedGroups.Count,
            _config.AutoApproveJoin ? "已开启" : "已关闭");

        connection.Start(uri);
        return Task.CompletedTask;
    }

    protected override void OnToolsBuilding(ICollection<AIFunction> tools)
    {
        _groupTools?.Register(tools);
        _withdrawTools?.Register(tools);
    }

    /// <summary>向指定会话发送消息；conversationId 形如 group:12345 或 private:777。</summary>
    public async Task SendMessageAsync(string conversationId, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;

        if (!NapCatConversationId.TryParse(conversationId, out var conversation))
            throw new ArgumentException(
                $"无法识别的会话 id「{conversationId}」，应形如 group:12345 或 private:777。",
                nameof(conversationId));

        await _sender!.SendMessageAsync(conversation, message).ConfigureAwait(false);
    }

    /// <summary>向指定会话发送命令回执：不进会话历史、不分段；conversationId 形如 group:12345 或 private:777。</summary>
    public async Task SendCommandReplyAsync(string conversationId, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;

        if (!NapCatConversationId.TryParse(conversationId, out var conversation))
            throw new ArgumentException(
                $"无法识别的会话 id「{conversationId}」，应形如 group:12345 或 private:777。",
                nameof(conversationId));

        await _sender!.SendCommandReplyAsync(conversation, message).ConfigureAwait(false);
    }

    /// <summary>向指定会话发送图片或文件；conversationId 形如 group:12345 或 private:777。</summary>
    public async Task SendAttachmentAsync(string conversationId, PlatformAttachment attachment)
    {
        if (!NapCatConversationId.TryParse(conversationId, out var conversation))
            throw new ArgumentException(
                $"无法识别的会话 id「{conversationId}」，应形如 group:12345 或 private:777。",
                nameof(conversationId));

        await _sender!.SendAttachmentAsync(conversation, attachment).ConfigureAwait(false);
    }

    /// <summary>列出本次运行期间收到过消息的会话，按最近活跃排序。</summary>
    public Task<IReadOnlyList<PlatformConversation>> GetConversationsAsync()
        => Task.FromResult(_store!.GetConversations());

    /// <summary>
    /// 读取指定会话最近的消息：优先向 NapCat 查询历史（含插件启动前的消息），
    /// 未连接或查询失败时退回本次运行缓存。
    /// </summary>
    public async Task<string> GetMessagesAsync(string conversationId, int limit = 20)
    {
        if (!NapCatConversationId.TryParse(conversationId, out var conversation)) return string.Empty;
        var id = NapCatConversationId.Format(conversation.Kind, conversation.Id);

        var count = Math.Clamp(limit, 1, NapCatConversationStore.MaxHistoryMessages);
        var remote = await _history!.FetchHistoryLinesAsync(conversation, count).ConfigureAwait(false);
        if (remote.Count > 0) return string.Join('\n', remote);

        var history = _store!.GetRecentLines(id, count);
        return history.Count == 0 ? string.Empty : string.Join('\n', history);
    }

    public override async Task ShutdownAsync(CancellationToken cancellationToken)
    {
        if (_connection is not null) await _connection.ShutdownAsync().ConfigureAwait(false);
        _store?.StopAutoSave();
    }

    /// <summary>WebSocket 接收线程上的入口：只做分派，不在这里等待 action 响应。</summary>
    private void HandleEvent(JsonElement root) => _dispatcher?.Handle(root);

    /// <summary>把唤醒消息交给宿主；宿主回调抛异常时只记日志，不能影响接收循环。</summary>
    private void EmitMentioned(PlatformIncomingMessage message)
    {
        var handler = OnMentioned;
        if (handler is null) return;

        try
        {
            handler(this, message);
        }
        catch (Exception ex)
        {
            Context.Logger.LogWarning(ex, "向宿主转发 NapCat 平台消息失败");
        }
    }
}
