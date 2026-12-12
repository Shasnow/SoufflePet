// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using SoufflePet.Core.Chat;

namespace SoufflePet.Presentation.Web.Rpc;

/// <summary>AppWebWindow 暴露给桥的窗口命令（拖拽/缩放/三键/状态/文件与目录选择/剪贴板）。</summary>
public interface IAppWindowCommands
{
    void BeginDrag();
    void BeginResize(string edge);
    void Minimize();
    void ToggleMaximize();
    /// <summary>切换窗口置顶；宿主会保存并广播 window.state。</summary>
    void ToggleAlwaysOnTop();
    void HideWindow();
    WindowStateDto GetWindowState();

    /// <summary>打开系统文件选择器；用户取消时返回空列表。</summary>
    Task<IReadOnlyList<string>> PickFilesAsync();

    /// <summary>打开系统文件选择器（单个文件 + 扩展名过滤）；用户取消时返回 null。</summary>
    Task<string?> PickFileAsync(string title, IReadOnlyList<string> extensions);

    /// <summary>打开系统目录选择器；用户取消时返回 null。</summary>
    Task<string?> PickFolderAsync(string title);

    /// <summary>读取剪贴板里的图片（PNG 字节）；没有图片时返回 null。</summary>
    Task<ClipboardImage?> ReadClipboardImageAsync();
}

public sealed record ClipboardImage(byte[] Data, string FileName);

/// <summary>
/// 真实桥实现（M4 起）：会话/对话走 Core 的 ChatSessionManager / ChatSession，
/// 设置面板仍由 M2 的外观接口 + M5 的 SettingsApi 补齐；窗口命令与主题不变。
/// </summary>
public sealed class ChatRpc : IWebRpcHandler, IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<ChatRpc>();

    /// <summary>可直接交给 ShellExecute 的高风险扩展名：聊天附件里即使出现也拒绝打开。</summary>
    private static readonly HashSet<string> BlockedOpenExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".msi", ".msp", ".scr", ".pif", ".cpl", ".dll", ".sys",
        ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".reg", ".lnk",
        ".url", ".jar", ".application", ".appref-ms",
    };

    private const int MaxDroppedFiles = 20;
    private const long MaxDroppedFileBytes = 20L * 1024 * 1024;
    private const long MaxDroppedTotalBytes = 40L * 1024 * 1024;

    /// <summary>单个上传分块的原始字节上限：base64 后约 171 KB，仍在桥接 256 KB 载荷契约内。</summary>
    private const int MaxUploadChunkBytes = 128 * 1024;

    /// <summary>会话历史按页下发：打开会话只带最新一页，滚到顶部再向前取。</summary>
    private const int HistoryPageSize = 50;

    /// <summary>页面拖入文件的分块上传状态：页面拿不到本地路径，只能分块传字节，由宿主拼成临时文件。</summary>
    private sealed class PendingUpload
    {
        public required string SessionId { get; init; }

        public required string Name { get; init; }

        public required string TempPath { get; init; }

        public long Written { get; set; }
    }

    private readonly Dictionary<string, PendingUpload> _uploads = [];
    private readonly object _uploadGate = new();

    private readonly IAppWindowCommands _window;
    private readonly ChatSessionManager _sessions;
    private readonly SouffleSettings _settings;
    private readonly ThemeService _theme;
    private readonly IStatisticsService _statistics;
    private readonly ILocalFileServer _files;
    private readonly IMcpToolService _mcpTools;
    private readonly IMcpConfigStore _mcpConfig;
    private readonly ISkillService _skills;
    private readonly SettingsApi _settingsApi;
    private bool _disposed;

    /// <summary>session.updated 合帧窗口：并发生成时各会话会连续改摘要，窗口内只推一次全量列表。</summary>
    private const int SessionPushDelayMs = 40;

    private readonly object _sessionPushGate = new();
    private bool _sessionPushScheduled;

    public ChatRpc(
        IAppWindowCommands window,
        ChatSessionManager sessions,
        SouffleSettings settings,
        ThemeService theme,
        IStatisticsService statistics,
        ILocalFileServer files,
        IMcpToolService mcpTools,
        IMcpConfigStore mcpConfig,
        ISkillService skills,
        SettingsApi settingsApi)
    {
        _window = window;
        _sessions = sessions;
        _settings = settings;
        _theme = theme;
        _statistics = statistics;
        _files = files;
        _mcpTools = mcpTools;
        _mcpConfig = mcpConfig;
        _skills = skills;
        _settingsApi = settingsApi;

        _sessions.OpsProduced += OnSessionOps;
        _sessions.SessionsChanged += OnSessionsChanged;
    }

    public string Role => "app";

    public event Action<string, object?>? EventProduced;

    public AppSnapshotDto BuildSnapshot()
    {
        var active = _sessions.ActiveSession;
        var chat = active is null ? null : MapChat(active.Snapshot);
        var records = _sessions.Sessions;

        return new AppSnapshotDto(
            1,
            Role,
            active is null ? "#/chat" : $"#/chat/{active.Id}",
            new PetDto(_settings.PetName, InitialOf(_settings.PetName)),
            _theme.GetTheme(),
            ToGlobalUsage(_statistics.GlobalUsage),
            MapSessions(records),
            _sessions.ActiveSessionId,
            chat,
            MapWorkspaces());
    }

    /// <summary>全部已知工作区（含没有任何会话的），侧栏据此保留空工作区分组与新建入口。</summary>
    private IReadOnlyList<WorkspaceDto> MapWorkspaces()
    {
        var result = new List<WorkspaceDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var workspacePath in _settings.WorkspacePaths)
        {
            if (string.IsNullOrWhiteSpace(workspacePath)) continue;
            string full;
            try
            {
                full = Path.GetFullPath(workspacePath);
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "invalid workspace path {Path}", workspacePath);
                continue;
            }

            // 目录已被删除的工作区不再展示，与 ChatSnapshot.Workspaces 的过滤规则保持一致
            if (!Directory.Exists(full) || !seen.Add(full)) continue;
            result.Add(new WorkspaceDto(full, _settings.WorkspaceDisplayName(full)));
        }

        return result;
    }

    public async Task<object?> HandleAsync(
        string method,
        JsonElement parameters,
        CancellationToken cancellationToken)
    {
        try
        {
            if (method.StartsWith("settings.", StringComparison.Ordinal))
            {
                var result = await _settingsApi.HandleAsync(method, parameters, cancellationToken).ConfigureAwait(false);

                // 提供商/模型清单变化后，对话页的模型选择器要立即跟上（不必等下一次快照）
                // 多会话并行时每个已打开会话都要刷新，不能只刷活动会话
                if (method.StartsWith("settings.llm.", StringComparison.Ordinal))
                {
                    foreach (var session in _sessions.OpenSessions) session.RefreshModels();
                }
                return result;
            }

            switch (method)
            {
                case "window.drag":
                    _window.BeginDrag();
                    return null;
                case "window.resize":
                {
                    var edge = GetString(parameters, "edge") ?? string.Empty;
                    if (edge is not ("l" or "r" or "t" or "b" or "lt" or "rt" or "lb" or "rb"))
                        throw new BridgeRpcException("invalid_argument", "未知的缩放方向");
                    _window.BeginResize(edge);
                    return null;
                }
                case "window.minimize":
                    _window.Minimize();
                    return null;
                case "window.maximize":
                    _window.ToggleMaximize();
                    return null;
                case "window.toggleTopmost":
                    _window.ToggleAlwaysOnTop();
                    return _window.GetWindowState();
                case "window.close":
                    _window.HideWindow();
                    return null;
                case "window.state":
                    return _window.GetWindowState();

                case "session.list":
                    return MapSessions(_sessions.Sessions);
                case "session.search":
                    return MapSessions(await _sessions.SearchAsync(
                        GetString(parameters, "query") ?? string.Empty, cancellationToken).ConfigureAwait(false));
                case "session.new":
                    return MapSession(await _sessions.CreateAsync(
                        GetString(parameters, "workspacePath"), cancellationToken).ConfigureAwait(false));
                case "session.open":
                {
                    var session = await _sessions.OpenAsync(
                        RequireString(parameters, "sessionId"), cancellationToken).ConfigureAwait(false);
                    return MapChat(session.Snapshot);
                }
                case "session.history":
                {
                    // 向前翻页：before 是当前已加载的第一条消息 id，缺省表示从最新一页往前取
                    var session = await _sessions.ResolveAsync(
                        RequireString(parameters, "sessionId"), cancellationToken).ConfigureAwait(false);
                    var limit = Math.Clamp(GetLong(parameters, "limit") ?? HistoryPageSize, 1, 200);
                    var page = PageMessages(session.Snapshot.Messages, GetString(parameters, "before"), (int)limit);
                    return new ChatHistoryPageDto([.. page.Messages.Select(MapMessage)], page.HasMore);
                }
                case "session.close":
                    await _sessions.CloseAsync(
                        RequireString(parameters, "sessionId"), cancellationToken).ConfigureAwait(false);
                    return null;
                case "session.rename":
                    await _sessions.RenameAsync(
                        RequireString(parameters, "sessionId"),
                        RequireString(parameters, "title"),
                        cancellationToken).ConfigureAwait(false);
                    return MapSessions(_sessions.Sessions)
                        .First(record => record.Id == RequireString(parameters, "sessionId"));
                case "session.delete":
                {
                    var payload = await _sessions.DeleteAsync(
                        RequireString(parameters, "sessionId"), cancellationToken).ConfigureAwait(false);
                    return new { sessions = MapSessions(payload.Sessions), activeId = payload.ActiveId };
                }

                case "chat.send":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    var ids = GetStringArray(parameters, "attachmentIds");
                    await session.SendAsync(GetString(parameters, "text") ?? string.Empty, ids, cancellationToken)
                        .ConfigureAwait(false);
                    return null;
                }
                case "chat.stop":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    await session.StopAsync().ConfigureAwait(false);
                    return null;
                }
                case "chat.command.arguments":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    var command = (GetString(parameters, "command") ?? string.Empty).Trim().TrimStart('/');
                    return new SlashArgumentListDto(ResolveCommandArguments(session, command));
                }
                case "chat.rollback":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    DateTimeOffset? turnTime = null;
                    if (GetString(parameters, "turnTime") is { Length: > 0 } raw
                        && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind, out var parsed))
                        turnTime = parsed;

                    var result = await session.RollbackToCheckpointAsync(
                        GetString(parameters, "checkpointId"),
                        turnTime,
                        cancellationToken).ConfigureAwait(false);

                    if (result.Status == SessionRollbackStatus.Conflict)
                        throw new BridgeRpcException("conflict", result.Message);
                    if (result.Status == SessionRollbackStatus.NotFound)
                        throw new BridgeRpcException("not_found", result.Message);

                    return new SessionRollbackDto(
                        result.Draft ?? string.Empty,
                        result.RemovedMessages,
                        result.RemovedTurns,
                        result.RestoredFiles,
                        result.DeletedFiles,
                        result.NoFileChanges,
                        result.Failures ?? [],
                        result.Message);
                }
                case "chat.draft":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    await session.SetDraftAsync(GetString(parameters, "text") ?? string.Empty).ConfigureAwait(false);
                    return null;
                }
                case "chat.attach.pick":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    var paths = await _window.PickFilesAsync().ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (paths.Count > 0) await session.AddAttachmentsAsync(paths).ConfigureAwait(false);
                    return new { attachments = MapAttachments(session.Snapshot.Attachments) };
                }
                case "chat.attach.paste":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    var image = await _window.ReadClipboardImageAsync().ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (image is null) throw new BridgeRpcException("invalid_argument", "剪贴板里没有图片");
                    await session.AddPastedImageAsync(image.Data, image.FileName).ConfigureAwait(false);
                    return new { attachments = MapAttachments(session.Snapshot.Attachments) };
                }
                case "chat.attach.begin":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    return BeginUpload(session, parameters);
                }
                case "chat.attach.chunk":
                {
                    return AppendUpload(parameters);
                }
                case "chat.attach.finish":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    return await FinishUploadsAsync(session, parameters).ConfigureAwait(false);
                }
                case "chat.attach.remove":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    var list = await session.RemoveAttachmentAsync(RequireString(parameters, "id"))
                        .ConfigureAwait(false);
                    return new { attachments = MapAttachments(list) };
                }
                case "chat.model.select":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    await session.SelectModelAsync(RequireString(parameters, "key")).ConfigureAwait(false);
                    return null;
                }
                case "chat.command.list":
                    return new { commands = MapSlashCommands() };
                case "chat.skill.list":
                {
                    // 技能目录跟着会话工作区走：命令面板按目标会话的 workspace 扫描，
                    // 不同会话看到的技能互不影响（与对话轮次内的技能目录一致）。
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    var workspace = session.Snapshot.Workspace?.Path;
                    using var scope = WorkspaceContext.Enter(
                        string.IsNullOrWhiteSpace(workspace) ? WorkspaceContext.Fallback : workspace);
                    return new
                    {
                        skills = _skills.DiscoverEnabled()
                            .Select(skill => new SlashSkillDto(skill.Name, skill.Description))
                            .ToList(),
                    };
                }
                case "chat.command.execute":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    var text = RequireString(parameters, "text");

                    // 草稿由界面提交命令时自行清空并同步，宿主不碰草稿：命令可能跑几分钟（/compact），
                    // 期间用户输入的新内容不能被命令成功后的回调冲掉。
                    var result = await SlashCommands.ExecuteAsync(session, text, fromPlatform: false)
                        .ConfigureAwait(false);

                    return new SlashCommandResultDto(result.Success, result.CommandName, result.Message,
                        result.ModelKey, result.Skipped);
                }
                case "chat.approval.mode":
                {
                    var mode = GetString(parameters, "mode");
                    if (mode is not ("manual" or "full"))
                        throw new BridgeRpcException("invalid_argument", "审批模式只能是 manual 或 full");
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    await session.SetApprovalModeAsync(mode).ConfigureAwait(false);
                    return null;
                }
                case "chat.approval.decide":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    await session.DecideApprovalAsync(
                        RequireString(parameters, "messageId"),
                        GetBool(parameters, "approve")).ConfigureAwait(false);
                    return null;
                }
                case "chat.workspace.switch":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    var workspace = await session.SwitchWorkspaceAsync(
                        GetString(parameters, "path") ?? string.Empty).ConfigureAwait(false);
                    ResetMcpIfNeeded();
                    return new
                    {
                        workspace = MapWorkspace(workspace),
                        workspaces = MapWorkspaces(session.Snapshot.Workspaces),
                    };
                }
                case "chat.workspace.pick":
                {
                    var path = await _window.PickFolderAsync("选择工作区").ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    return path is null ? null : MapWorkspace(new ChatWorkspaceState(path, _settings.WorkspaceDisplayName(path)));
                }
                case "chat.workspace.rename":
                {
                    var workspaces = await _sessions.RenameWorkspaceAsync(
                        GetString(parameters, "path") ?? string.Empty,
                        GetString(parameters, "name"),
                        cancellationToken).ConfigureAwait(false);
                    return new { workspaces = MapWorkspaces(workspaces) };
                }
                case "chat.workspace.delete":
                {
                    var path = GetString(parameters, "path") ?? string.Empty;
                    // 侧栏删除工作区会连同组内会话一起移入回收站；输入区的工作区菜单只移除历史记录
                    if (GetBool(parameters, "deleteSessions"))
                    {
                        var payload = await _sessions.DeleteWorkspaceAsync(path, cancellationToken)
                            .ConfigureAwait(false);
                        return new
                        {
                            sessions = MapSessions(payload.Sessions),
                            activeId = payload.ActiveId,
                        };
                    }

                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    var workspaces = await session.DeleteWorkspaceAsync(path).ConfigureAwait(false);
                    return new { workspaces = MapWorkspaces(workspaces) };
                }
                case "chat.ask":
                {
                    var payload = parameters.ValueKind == JsonValueKind.Object
                        && parameters.TryGetProperty("payload", out var value)
                            ? value.Clone()
                            : default;
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    await session.SubmitAskAsync(
                        RequireString(parameters, "requestId"),
                        RequireString(parameters, "action"),
                        payload).ConfigureAwait(false);
                    return null;
                }
                case "chat.msg.expand":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    await session.ExpandMessageAsync(
                        RequireString(parameters, "messageId"),
                        GetBool(parameters, "expanded")).ConfigureAwait(false);
                    return null;
                }
                case "chat.file.open":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    OpenFile(session, RequireString(parameters, "path"));
                    return null;
                }
                case "chat.mention.search":
                {
                    var session = await ResolveSessionAsync(parameters, cancellationToken).ConfigureAwait(false);
                    return new
                    {
                        entries = SearchMentionEntries(
                            session.Snapshot.Workspace?.Path,
                            GetString(parameters, "query")),
                    };
                }
                case "chat.link.open":
                    OpenLink(RequireString(parameters, "url"));
                    return null;
                case "chat.workspace.open":
                    OpenWorkspace(RequireString(parameters, "path"));
                    return null;

                default:
                    throw new BridgeRpcException("unknown_method", $"未知方法 {method}");
            }
        }
        catch (ChatSessionException ex)
        {
            throw new BridgeRpcException(ex.Code, ex.Message);
        }
    }

    private ChatSession RequireSession() =>
        _sessions.ActiveSession ?? throw new BridgeRpcException("not_found", "当前没有活动会话");

    /// <summary>
    /// chat.* 的目标会话：显式 sessionId 优先，缺省回退到活动会话（v1 向后兼容）。
    /// 按 id 解析不会改变宿主的活动会话，多个会话可以并行交互。
    /// </summary>
    private async Task<ChatSession> ResolveSessionAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var sessionId = GetString(parameters, "sessionId");
        if (string.IsNullOrWhiteSpace(sessionId)) return RequireSession();
        return await _sessions.ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);
    }

    private void OnSessionOps(ChatOpBatch batch)
    {
        // 注意：这里由 ChatSession 在持锁（_gate）状态下同步调用。
        // 生成开始/结束不再补推 session.updated：全量摘要的序列化与 InvokeScript 会阻塞消息 patch，
        // 页面改用 chat.ops 里的 turn 增量维护侧栏加载图标。
        Raise("chat.ops", new { sessionId = batch.SessionId, ops = MapOps(batch.Ops) });
    }

    /// <summary>
    /// 会话摘要变化（标题/消息数/更新时间…）只做「待推送」标记，40ms 内合并成一次全量推送。
    /// 多会话并发时每轮会触发多次摘要变化，逐个推送会让序列化次数随会话数线性增长。
    /// </summary>
    private void OnSessionsChanged(ChatSessionListPayload payload)
    {
        lock (_sessionPushGate)
        {
            if (_disposed || _sessionPushScheduled) return;
            _sessionPushScheduled = true;
        }

        _ = PushSessionsAsync();
    }

    private async Task PushSessionsAsync()
    {
        try
        {
            await Task.Delay(SessionPushDelayMs).ConfigureAwait(false);
        }
        finally
        {
            lock (_sessionPushGate) _sessionPushScheduled = false;
        }

        if (_disposed) return;

        // 推送时再取最新快照：合帧期间可能有更多摘要变化，payload 参数只是变更通知
        Raise("session.updated", new
        {
            sessions = MapSessions(_sessions.Sessions),
            activeId = _sessions.ActiveSessionId,
        });
    }

    private void Raise(string name, object? payload)
    {
        if (_disposed) return;
        try
        {
            EventProduced?.Invoke(name, payload);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "raise chat event {Name} failed", name);
        }
    }

    // ===== DTO 映射 =====

    private ChatSnapshotDto MapChat(ChatSessionSnapshot snapshot) => MapChat(snapshot, null);

    /// <summary>
    /// 快照转 DTO 时只带最新一页消息：长会话首帧不必下发全部气泡，
    /// 更早的内容由 <c>session.history</c> 按 before 游标继续向前取。
    /// </summary>
    private ChatSnapshotDto MapChat(ChatSessionSnapshot snapshot, string? beforeMessageId)
    {
        var page = PageMessages(snapshot.Messages, beforeMessageId, HistoryPageSize);
        return new(
            snapshot.SessionId,
            [.. page.Messages.Select(MapMessage)],
            snapshot.Draft,
            MapAttachments(snapshot.Attachments),
            snapshot.Generating,
            snapshot.Models.Select(model => new ChatModelDto(model.Key, model.Provider, model.Name, model.ModelId))
                .ToList(),
            snapshot.SelectedModelKey,
            snapshot.ApprovalMode,
            MapWorkspace(snapshot.Workspace),
            MapWorkspaces(snapshot.Workspaces),
            MapUsage(snapshot.Usage),
            MapAsk(snapshot.Ask),
            MapContextUsage(snapshot.ContextUsage),
            page.HasMore);
    }

    /// <summary>
    /// 取 <paramref name="beforeId" /> 之前的最近 <paramref name="limit" /> 条消息；
    /// beforeId 为空时取最新一页。返回消息保持原顺序，HasMore 表示前面还有更早的记录。
    /// </summary>
    private static (IReadOnlyList<ChatMessageState> Messages, bool HasMore) PageMessages(
        IReadOnlyList<ChatMessageState> all,
        string? beforeId,
        int limit)
    {
        var end = all.Count;
        if (beforeId is { Length: > 0 })
        {
            var index = -1;
            for (var i = 0; i < all.Count; i++)
            {
                if (!string.Equals(all[i].Id, beforeId, StringComparison.Ordinal)) continue;
                index = i;
                break;
            }

            // 游标对应的消息已被裁剪或不属于该会话：按没有更早内容处理，避免界面反复请求
            if (index < 0) return ([], false);
            end = index;
        }

        var start = Math.Max(0, end - limit);
        var page = new List<ChatMessageState>(end - start);
        for (var i = start; i < end; i++) page.Add(all[i]);
        return (page, start > 0);
    }

    private ChatMessageDto MapMessage(ChatMessageState message) => new(
        message.Id,
        message.Kind,
        message.Text,
        message.Time.ToString("O"),
        message.Expanded,
        message.Pending,
        message.ReasoningDone,
        message.Tool is { } tool
            // 有文件引用时正文不在快照里下发：气泡只渲染文件链接，正文按需重读
            ? new ToolDetailDto(tool.Name, tool.Args, tool.Ref is null ? tool.Result : string.Empty,
                tool.Label, MapDiffs(tool.Diffs), MapToolRef(tool.Ref))
            : null,
        MapUsage(message.Usage),
        MapAttachment(message.Attachment),
        message.Approval is { } approval
            ? new ApprovalDetailDto(approval.ToolName, approval.Detail, approval.Pending, approval.Outcome)
            : null,
        message.RawText);

    private static ToolRefDto? MapToolRef(ChatToolRefState? reference) => reference is null
        ? null
        : new ToolRefDto(reference.Path, reference.Offset, reference.Limit, reference.Size,
            reference.ContentHash);

    private static IReadOnlyList<FileDiffDto>? MapDiffs(IReadOnlyList<ChatFileDiffState>? diffs)
    {
        if (diffs is not { Count: > 0 }) return null;

        var result = new List<FileDiffDto>(diffs.Count);
        foreach (var diff in diffs)
        {
            var hunks = new List<DiffHunkDto>(diff.Hunks.Count);
            foreach (var hunk in diff.Hunks)
            {
                var lines = new List<DiffLineDto>(hunk.Lines.Count);
                foreach (var line in hunk.Lines) lines.Add(new DiffLineDto(line.Kind, line.Text));
                hunks.Add(new DiffHunkDto(hunk.OldStart, hunk.OldLines, hunk.NewStart, hunk.NewLines, lines));
            }

            result.Add(new FileDiffDto(diff.Path, diff.Added, diff.Removed, diff.Truncated, hunks));
        }

        return result;
    }

    private IReadOnlyList<AttachmentDto> MapAttachments(IReadOnlyList<ChatAttachmentState> attachments) =>
        [.. attachments.Select(attachment => MapAttachment(attachment)!)];

    private AttachmentDto? MapAttachment(ChatAttachmentState? attachment)
    {
        if (attachment is null) return null;

        string? url = null;
        if (attachment is { IsImage: true, Path.Length: > 0 })
        {
            try
            {
                if (File.Exists(attachment.Path))
                    url = $"/local-file?token={_files.RegisterFile(attachment.Path)}";
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "register image url failed path={Path}", attachment.Path);
            }
        }

        return new AttachmentDto(attachment.Id, attachment.Name, attachment.Path, attachment.IsImage, url,
            attachment.Size);
    }

    private static UsageDto? MapUsage(ChatUsageState? usage) => usage is null
        ? null
        : new UsageDto(usage.InputTokens, usage.OutputTokens, usage.CachedInputTokens, usage.Model,
            usage.Time?.ToString("O"));

    private static AskStateDto? MapAsk(ChatAskState? ask) => ask is null
        ? null
        : new AskStateDto(
            ask.RequestId,
            ask.Questions.Select(question => new AskQuestionDto(
                question.Text,
                question.Options.Select(option => new AskOptionDto(option.Text, option.Description)).ToList()))
                .ToList());

    private static ChatContextUsageDto? MapContextUsage(ChatContextUsageState? usage) =>
        usage is null ? null : new ChatContextUsageDto(usage.InputTokens, usage.WindowTokens, usage.TriggerTokens);

    private static WorkspaceDto? MapWorkspace(ChatWorkspaceState? workspace) =>
        workspace is null ? null : new WorkspaceDto(workspace.Path, workspace.Name);

    private static IReadOnlyList<WorkspaceDto> MapWorkspaces(IReadOnlyList<ChatWorkspaceState> workspaces) =>
        [.. workspaces.Select(workspace => new WorkspaceDto(workspace.Path, workspace.Name))];

    /// <summary>命令目录：定义是 Core 里的静态表，界面只用来渲染菜单与预览。</summary>
    private static IReadOnlyList<SlashCommandDto> MapSlashCommands() =>
        [.. SlashCommandCatalog.All.Select(command => new SlashCommandDto(
            command.Name,
            command.Usage,
            command.Summary,
            command.Description,
            command.Argument.WireName(),
            command.ArgumentLabel,
            command.AliasList))];

    private SessionSummaryDto MapSession(SessionRecord record) =>
        MapSession(record,
            _sessions.GeneratingSessionIds().Contains(record.Id),
            _sessions.WaitingForUserSessionIds().Contains(record.Id));

    private SessionSummaryDto MapSession(SessionRecord record, bool generating, bool waitingForUser = false) => new(
        record.Id,
        record.Title,
        record.WorkspacePath,
        record.WorkspacePath is { Length: > 0 } path ? _settings.WorkspaceDisplayName(path) : null,
        record.CreatedAt.ToString("O"),
        record.UpdatedAt.ToString("O"),
        record.MessageCount,
        record.LastUserText,
        record.ModelKey,
        generating,
        record.ParentSessionId,
        waitingForUser,
        record.ScheduledTaskId,
        ChatSessionManager.IsPlatformInbox(record));

    private IReadOnlyList<SessionSummaryDto> MapSessions(IReadOnlyList<SessionRecord> records)
    {
        var generating = _sessions.GeneratingSessionIds();
        var waiting = _sessions.WaitingForUserSessionIds();
        return [.. records.Select(record =>
            MapSession(record, generating.Contains(record.Id), waiting.Contains(record.Id)))];
    }

    private IReadOnlyList<object> MapOps(IReadOnlyList<ChatOp> ops) => [.. ops.Select(MapOp)];

    /// <summary>
    /// 命令参数候选的统一入口：参数列表由宿主按命令名决定，界面不为某条命令写特例。
    /// 目前只有 `/rollback` 需要动态候选（检查点）；其他命令的候选由界面本地生成。
    /// </summary>
    private static IReadOnlyList<SlashArgumentDto> ResolveCommandArguments(ChatSession session, string command) =>
        command.ToLowerInvariant() switch
        {
            "rollback" or "rewind" or "checkpoint" =>
            [
                .. session.ListRollbackCheckpoints().Select(item =>
                    new SlashArgumentDto(item.Id, item.Label, item.Detail)),
            ],
            _ => [],
        };

    private object MapOp(ChatOp op) => op switch
    {
        ChatOpMessageAdd add => new { op = "msg:add", msg = MapMessage(add.Msg) },
        ChatOpMessageInsert insert => new
        {
            op = "msg:insert",
            index = insert.Index,
            msg = MapMessage(insert.Msg),
            beforeId = insert.BeforeId,
        },
        ChatOpMessageRemove remove => new { op = "msg:remove", id = remove.Id },
        ChatOpMessageText text => new { op = "msg:text", id = text.Id, mode = text.Mode, text = text.Text },
        ChatOpMessagePatchOp patch => new { op = "msg:patch", id = patch.Id, patch = MapPatch(patch.Patch) },
        ChatOpTurn turn => new { op = "turn", generating = turn.Generating },
        ChatOpAttachments attachments => new { op = "attachments", attachments = MapAttachments(attachments.Attachments) },
        ChatOpApproval approval => new { op = "approval", mode = approval.Mode },
        ChatOpWorkspace workspace => new
        {
            op = "workspace",
            workspace = MapWorkspace(workspace.Workspace),
            workspaces = MapWorkspaces(workspace.Workspaces),
        },
        ChatOpModels models => new
        {
            op = "models",
            models = models.Models.Select(model => new ChatModelDto(model.Key, model.Provider, model.Name,
                model.ModelId)).ToList(),
            selectedModelKey = models.SelectedModelKey,
        },
        ChatOpAsk ask => new { op = "ask", ask = MapAsk(ask.Ask) },
        ChatOpUsage usage => new { op = "usage", usage = MapUsage(usage.Usage) },
        ChatOpContextUsage context => new { op = "context", contextUsage = MapContextUsage(context.ContextUsage) },
        ChatOpSessionReset reset => new
        {
            op = "session:reset",
            draft = reset.Draft,
            messages = reset.Messages.Select(MapMessage).ToList(),
            usage = MapUsage(reset.Usage),
            contextUsage = MapContextUsage(reset.ContextUsage),
        },
        _ => new { op = "noop" },
    };

    private Dictionary<string, object?> MapPatch(ChatMessagePatch patch)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (patch.Kind is not null) result["kind"] = patch.Kind;
        if (patch.Text is not null) result["text"] = patch.Text;
        if (patch.Expanded is { } expanded) result["expanded"] = expanded;
        if (patch.Pending is { } pending) result["pending"] = pending;
        if (patch.ReasoningDone is { } reasoningDone) result["reasoningDone"] = reasoningDone;
        if (patch.Tool is { } tool)
            result["tool"] = new ToolDetailDto(tool.Name, tool.Args,
                tool.Ref is null ? tool.Result : string.Empty, tool.Label,
                MapDiffs(tool.Diffs), MapToolRef(tool.Ref));
        if (patch.Usage is { } usage) result["usage"] = MapUsage(usage);
        if (patch.Attachment is { } attachment) result["attachment"] = MapAttachment(attachment);
        if (patch.Approval is { } approval)
            result["approval"] = new ApprovalDetailDto(approval.ToolName, approval.Detail, approval.Pending,
                approval.Outcome);
        return result;
    }

    // ===== 工作区 / MCP =====

    private void ResetMcpIfNeeded()
    {
        if (!HasCwdDependentMcpServer()) return;
        _ = ResetMcpConnectionsAsync();
    }

    private bool HasCwdDependentMcpServer() => _mcpConfig.Load().Any(server =>
        server is { Enabled: true, Transport: McpTransportType.Stdio }
        && string.IsNullOrWhiteSpace(server.WorkingDirectory));

    private async Task ResetMcpConnectionsAsync()
    {
        try
        {
            await _mcpTools.ResetAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "reset MCP connections after workspace switch failed");
        }
    }

    private static GlobalUsageDto ToGlobalUsage(GlobalUsageSnapshot usage) => new(
        usage.InputTokens,
        usage.OutputTokens,
        usage.CachedInputTokens,
        usage.ConversationCount,
        usage.PokeCount,
        usage.HeadPatCount,
        usage.RunSeconds);

    private static string InitialOf(string name) =>
        string.IsNullOrWhiteSpace(name) ? "舒" : name.Trim()[..1];

    // ===== 参数解析 =====

    /// <summary>
    /// 开始一次拖拽上传：只登记文件名与大小，字节由页面分块送来。
    /// 桥梁单条载荷 256 KB，整文件一次性 base64 传不过来。
    /// </summary>
    private object BeginUpload(ChatSession session, JsonElement parameters)
    {
        var rawName = GetString(parameters, "name");
        var name = Path.GetFileName(rawName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(name)) name = "file";

        var size = GetLong(parameters, "size") ?? -1;
        if (size <= 0) throw new BridgeRpcException("invalid_argument", "文件内容为空");
        if (size > MaxDroppedFileBytes) throw new BridgeRpcException("invalid_argument", $"文件过大：{name}");

        var directory = UploadDirectory(session.Id);
        Directory.CreateDirectory(directory);

        lock (_uploadGate)
        {
            if (_uploads.Count >= MaxDroppedFiles)
                throw new BridgeRpcException("invalid_argument", $"一次最多拖入 {MaxDroppedFiles} 个文件");

            // 清理一分钟以上没有继续上传的残留分块文件（页面中断、刷新等）
            foreach (var stale in Directory.EnumerateFiles(directory, "*.part"))
            {
                if (File.GetLastWriteTimeUtc(stale) >= DateTime.UtcNow.AddMinutes(-1)) continue;
                try
                {
                    File.Delete(stale);
                    _uploads.Remove(Path.GetFileNameWithoutExtension(stale));
                }
                catch (IOException)
                {
                    // 还在被占用：下次再清
                }
            }

            var uploadId = Guid.NewGuid().ToString("N");
            var tempPath = Path.Combine(directory, uploadId + ".part");
            File.WriteAllBytes(tempPath, []);
            _uploads[uploadId] = new PendingUpload
            {
                SessionId = session.Id,
                Name = name,
                TempPath = tempPath,
            };
            return new { uploadId };
        }
    }

    /// <summary>追加一个分块；单个分块解码后不得超过 128 KB。</summary>
    private object AppendUpload(JsonElement parameters)
    {
        var uploadId = GetString(parameters, "uploadId");
        var data = GetString(parameters, "data");
        if (string.IsNullOrWhiteSpace(uploadId) || string.IsNullOrEmpty(data))
            throw new BridgeRpcException("invalid_argument", "缺少上传内容");

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(data);
        }
        catch (FormatException)
        {
            throw new BridgeRpcException("invalid_argument", "上传内容损坏");
        }

        if (bytes.Length > MaxUploadChunkBytes)
            throw new BridgeRpcException("invalid_argument", "单个分块过大");

        lock (_uploadGate)
        {
            if (!_uploads.TryGetValue(uploadId, out var upload))
                throw new BridgeRpcException("invalid_argument", "上传已失效，请重新拖入");

            upload.Written += bytes.Length;
            if (upload.Written > MaxDroppedFileBytes)
                throw new BridgeRpcException("invalid_argument", $"文件过大：{upload.Name}");

            using (var stream = new FileStream(upload.TempPath, FileMode.Append, FileAccess.Write, FileShare.None))
                stream.Write(bytes);

            return new { size = upload.Written };
        }
    }

    /// <summary>
    /// 结束本批上传：把临时文件移到会话附件目录并登记为附件。
    /// 任一环节失败都回滚本批已落盘的文件，避免留下无人引用的副本。
    /// </summary>
    private async Task<object> FinishUploadsAsync(ChatSession session, JsonElement parameters)
    {
        var ids = ReadUploadIds(parameters);
        var directory = SoufflePaths.AttachmentsFor(session.Id);
        var paths = new List<string>(ids.Count);
        var temporary = new List<string>(ids.Count);
        long total = 0;

        try
        {
            lock (_uploadGate)
            {
                Directory.CreateDirectory(directory);
                foreach (var id in ids)
                {
                    if (!_uploads.Remove(id, out var upload))
                        throw new BridgeRpcException("invalid_argument", "上传已失效，请重新拖入");
                    if (!string.Equals(upload.SessionId, session.Id, StringComparison.Ordinal))
                        throw new BridgeRpcException("invalid_argument", "上传与会话不匹配");

                    total += upload.Written;
                    if (total > MaxDroppedTotalBytes)
                        throw new BridgeRpcException("invalid_argument", "拖入的文件总大小超出限制");

                    var target = Path.Combine(directory, $"{Guid.NewGuid():N}_{upload.Name}");
                    temporary.Add(upload.TempPath);
                    paths.Add(target);
                    File.Move(upload.TempPath, target);
                }
            }

            var before = session.Snapshot.Attachments.Count;
            await session.AddAttachmentsAsync(paths).ConfigureAwait(false);
            var attachments = session.Snapshot.Attachments;
            return new { attachments = MapAttachments(attachments), added = attachments.Count - before };
        }
        catch
        {
            lock (_uploadGate)
            {
                foreach (var path in paths)
                {
                    try
                    {
                        if (File.Exists(path)) File.Delete(path);
                    }
                    catch (IOException)
                    {
                        // 删不掉就留给保留期清理
                    }
                }

                foreach (var path in temporary)
                {
                    try
                    {
                        if (File.Exists(path)) File.Delete(path);
                    }
                    catch (IOException)
                    {
                        // 同上
                    }
                }
            }

            throw;
        }
    }

    private static List<string> ReadUploadIds(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("uploads", out var uploads)
            || uploads.ValueKind != JsonValueKind.Array)
            throw new BridgeRpcException("invalid_argument", "缺少 uploads");

        var ids = new List<string>(uploads.GetArrayLength());
        foreach (var item in uploads.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString())) continue;
            ids.Add(item.GetString()!);
        }

        if (ids.Count == 0) throw new BridgeRpcException("invalid_argument", "没有可添加的文件");
        if (ids.Count > MaxDroppedFiles)
            throw new BridgeRpcException("invalid_argument", $"一次最多拖入 {MaxDroppedFiles} 个文件");

        return ids;
    }

    private static string UploadDirectory(string sessionId) =>
        Path.Combine(SoufflePaths.AttachmentsFor(sessionId), ".upload");

    private static long? GetLong(JsonElement parameters, string name) =>
        parameters.ValueKind == JsonValueKind.Object
        && parameters.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var result)
            ? result
            : null;

    /// <summary>
    /// 输入框里 @ 引用的候选：按「已进入的目录 + 关键字」列出工作区条目。
    /// <c>query</c> 形如 <c>tools/re</c> 时先进入 tools 目录，再用 re 过滤；文件夹排在文件前面。
    /// 只枚举工作区内的目录，越界路径直接返回空。
    /// </summary>
    private static List<object> SearchMentionEntries(string? workspacePath, string? query)
    {
        const int limit = 50;
        if (string.IsNullOrWhiteSpace(workspacePath)) return [];

        List<object> empty = [];
        string root;
        try
        {
            root = Path.GetFullPath(workspacePath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return empty;
        }

        if (!Directory.Exists(root)) return empty;

        var raw = (query ?? string.Empty).Replace('\\', '/');
        var slash = raw.LastIndexOf('/');
        var prefix = slash >= 0 ? raw[..slash] : string.Empty;
        var fragment = slash >= 0 ? raw[(slash + 1)..] : raw;

        string current;
        try
        {
            current = string.IsNullOrEmpty(prefix) ? root : Path.GetFullPath(Path.Combine(root, prefix));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return empty;
        }

        if (!string.Equals(current, root, StringComparison.OrdinalIgnoreCase)
            && !current.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return empty;
        if (!Directory.Exists(current)) return empty;

        try
        {
            var entries = new DirectoryInfo(current)
                .EnumerateFileSystemInfos()
                .Where(info => info.Name.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(info => info is DirectoryInfo)
                .ThenBy(info => info.Name, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .Select(info => (object)new
                {
                    name = info.Name,
                    path = string.IsNullOrEmpty(prefix) ? info.Name : $"{prefix}/{info.Name}",
                    isDirectory = info is DirectoryInfo,
                })
                .ToList();
            return entries;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return empty;
        }
    }

    private static string? GetString(JsonElement parameters, string name) =>
        parameters.ValueKind == JsonValueKind.Object
        && parameters.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string RequireString(JsonElement parameters, string name) =>
        GetString(parameters, name) ?? throw new BridgeRpcException("invalid_argument", $"缺少参数 {name}");

    private static bool GetBool(JsonElement parameters, string name) =>
        parameters.ValueKind == JsonValueKind.Object
        && parameters.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.True;

    /// <summary>读取布尔参数；缺省或不是布尔值时返回 <paramref name="fallback" />。</summary>
    private static bool GetBool(JsonElement parameters, string name, bool fallback)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty(name, out var value))
            return fallback;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback,
        };
    }

    private static IReadOnlyList<string>? GetStringArray(JsonElement parameters, string name)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.Array)
            return null;

        return [.. value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!)
            .Where(item => item.Length > 0)];
    }

    /// <summary>
    /// 只允许打开该会话已登记的附件、该会话工作区内的文件，或该会话里 read_file 气泡引用过的文件。
    /// 实际打开交给系统默认程序；可执行/脚本扩展名一律拦截。
    /// </summary>
    private void OpenFile(ChatSession session, string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            throw new BridgeRpcException("invalid_argument", $"路径无效：{ex.Message}");
        }

        if (!IsOpenablePath(session, full))
            throw new BridgeRpcException("forbidden", "只能打开当前会话的附件、工作区内的文件，或本会话读取过的文件");
        if (BlockedOpenExtensions.Contains(Path.GetExtension(full)))
            throw new BridgeRpcException("forbidden", "出于安全考虑，不能直接打开可执行/脚本文件");
        if (!File.Exists(full)) throw new BridgeRpcException("not_found", "文件不存在");
        try
        {
            Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            throw new BridgeRpcException("io_error", $"打开文件失败：{ex.Message}");
        }
    }

    private static bool IsOpenablePath(ChatSession session, string full)
    {
        var snapshot = session.Snapshot;
        foreach (var attachment in snapshot.Attachments)
        {
            if (SamePath(full, attachment.Path)) return true;
        }

        foreach (var message in snapshot.Messages)
        {
            if (message.Attachment is { } attachment && SamePath(full, attachment.Path)) return true;
            // read_file 的气泡本身就是文件链接：允许打开模型读过的那个文件
            // （可执行文件仍由扩展名黑名单拦截）
            if (message.Tool?.Ref is { } reference && SamePath(full, reference.Path)) return true;
        }

        if (snapshot.Workspace is { } current && IsUnder(full, current.Path)) return true;
        foreach (var workspace in snapshot.Workspaces)
        {
            if (IsUnder(full, workspace.Path)) return true;
        }

        return false;
    }

    private static bool SamePath(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsUnder(string full, string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        try
        {
            var normalizedRoot = Path.GetFullPath(root)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (normalizedRoot.Length == 0) return false;
            return string.Equals(full, normalizedRoot, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 在资源管理器里打开工作区目录。只允许打开已登记的工作区，
    /// 避免网页层借这个入口浏览本机任意目录。
    /// </summary>
    private void OpenWorkspace(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            throw new BridgeRpcException("invalid_argument", $"路径无效：{ex.Message}");
        }

        // 复用 SamePath：它会统一 GetFullPath 并裁掉尾随分隔符，避免「D:\foo」与「D:\foo\」被当成不同目录
        var known = _settings.WorkspacePaths.Any(item => SamePath(item, full))
            || SamePath(_settings.ActiveWorkspacePath, full);
        if (!known)
            throw new BridgeRpcException("forbidden", "只能打开已登记的工作区文件夹");
        if (!Directory.Exists(full))
            throw new BridgeRpcException("not_found", "工作区文件夹不存在");

        try
        {
            Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            throw new BridgeRpcException("io_error", $"打开文件夹失败：{ex.Message}");
        }
    }

    private static void OpenLink(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new BridgeRpcException("invalid_argument", "只允许 http/https 链接");

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            throw new BridgeRpcException("io_error", $"打开链接失败：{ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sessions.OpsProduced -= OnSessionOps;
        _sessions.SessionsChanged -= OnSessionsChanged;
    }
}