// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.ComponentModel;
using System.Globalization;
using System.Text;

namespace SoufflePet.Core.Services.Tools;

/// <summary>
/// 会话工具：列出本地会话，以及读取指定会话的历史记录。
/// </summary>
public sealed partial class ChatTools
{
    /// <summary>
    /// 列出本地会话（id、标题、工作区、更新时间、消息数）；子代理会话属于内部执行细节，
    /// 定时任务的独立会话默认也不列出——它们由任务自己维护，混进列表会淹没用户主动开的会话。
    /// 两类会话都仍可按 id 用 get_session_history 直接读取。
    /// </summary>
    private string ListSessions(
        [Description("Only list conversations updated on this date, format yyyy-MM-dd; omitted lists all conversations")]
        string? date = null,
        [Description("Whether to include the scheduled tasks' own conversations; default false (not listed)")]
        bool includeScheduledTasks = false)
    {
        var store = ChatSessionStore.CreateDefault();
        if (!TryLoadSessionIndex(store, out var index, out var error)) return error;
        if (!TryParseSessionDay(date, out var day, out error)) return error;

        // 子代理会话是内部执行细节：列表里隐藏；定时任务会话默认隐藏，显式要求时才列出
        var visible = FilterSessionsForList(index.Sessions, includeScheduledTasks);
        if (visible.Count == 0)
        {
            // 有日期过滤时沿用 DescribeSessions 的「某天没有更新」说法；否则说明是被隐藏的两类会话
            if (day is not null) return DescribeSessions(visible, CurrentSessionId(), day);
            return index.Sessions.Count == 0
                ? "当前没有任何会话记录。"
                : "当前没有可列出的会话（子代理与定时任务会话默认不列出；可按 id 用 get_session_history 直接读取，或传 includeScheduledTasks）。";
        }

        return DescribeSessions(visible, CurrentSessionId(), day);
    }

    /// <summary>读取指定会话最近若干轮或指定时间段的用户与助手消息（含子代理会话）。</summary>
    private string GetSessionHistory(
        [Description("Conversation id")]
        string sessionId,
        [Description("Maximum number of turns to return (default 20, max 200; ignored when start/end are given)")]
        int maxTurns = SessionHistoryDefaultTurns,
        [Description("Optional start time, format yyyy-MM-ddTHH:mm")]
        string? start = null,
        [Description("Optional end time")]
        string? end = null)
    {
        var id = (sessionId ?? string.Empty).Trim();
        if (id.Length == 0)
            return "请提供会话 id；先用 list_sessions 查看会话列表。";

        var store = ChatSessionStore.CreateDefault();
        if (!TryLoadSessionIndex(store, out var index, out var error)) return error;
        if (!TryParseSessionTime(start, "起始时间 start", out var rangeStart, out error)) return error;
        if (!TryParseSessionTime(end, "结束时间 end", out var rangeEnd, out error)) return error;

        if (rangeStart is not null && rangeEnd is not null && rangeStart >= rangeEnd)
            return "时间段无效：start 必须早于 end（end 不含在区间内）。";

        var record = index.Sessions
            .FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
        if (record is null)
            return $"没有找到会话「{id}」；可以先用 list_sessions 查看会话列表。";

        var memory = new ChatMemory(
            _settings,
            store.SessionDirectory(record.Id, record.WorkspacePath),
            "conversation.jsonl",
            store.ProfilePath);

        IReadOnlyList<MemoryTurn> turns;
        string? scope;
        if (rangeStart is not null || rangeEnd is not null)
        {
            turns = memory.TurnsBetween(
                rangeStart ?? DateTimeOffset.MinValue,
                rangeEnd ?? DateTimeOffset.MaxValue,
                includeTools: false);
            scope = DescribeSessionRange(rangeStart, rangeEnd);
        }
        else
        {
            maxTurns = Math.Clamp(maxTurns, 1, SessionHistoryMaxTurns);
            turns = memory.RecentTurns(maxTurns, includeTools: false);
            scope = null;
        }

        if (turns.Count == 0)
            return scope is { } emptyScope
                ? $"会话「{record.Title}」（id={record.Id}）在 {emptyScope} 没有对话记录。"
                : $"会话「{record.Title}」（id={record.Id}）还没有对话记录。";

        var rangeText = scope is { } readScope
            ? $"{readScope} 的 {turns.Count} 条记录"
            : $"最近 {turns.Count} 条记录";
        var builder = new StringBuilder(
            $"会话「{record.Title}」（id={record.Id}，工作区={WorkspaceText(record.WorkspacePath)}，"
            + $"更新于 {FormatSessionTime(record.UpdatedAt)}）{rangeText}：");
        foreach (var turn in turns)
        {
            var role = string.Equals(turn.Role, ChatMemory.UserRole, StringComparison.OrdinalIgnoreCase)
                ? "用户"
                : "你";
            builder.Append('\n')
                .Append('[').Append(FormatSessionTime(turn.Time)).Append("] ")
                .Append(role).Append('：')
                .Append(Truncate(turn.Text, SessionHistoryMessageMaxLength));

            if (builder.Length >= SessionHistoryOutputMaxLength)
            {
                builder.Append("\n…（记录过长，已截断；可指定 start / end 或减小 maxTurns）");
                break;
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// 列表可见范围：始终隐藏子代理会话；定时任务会话默认隐藏（<paramref name="includeScheduledTasks" /> 为 true 时才列出）。
    /// 抽成独立方法便于单测，避免测试要为工具准备完整的会话索引。
    /// </summary>
    internal static List<SessionRecord> FilterSessionsForList(
        IEnumerable<SessionRecord> sessions, bool includeScheduledTasks) =>
        sessions
            .Where(record => string.IsNullOrEmpty(record.ParentSessionId))
            .Where(record => includeScheduledTasks || string.IsNullOrEmpty(record.ScheduledTaskId))
            .ToList();

    /// <summary>读取会话索引；失败时返回可读错误，交给工具原样回传。</summary>
    private static bool TryLoadSessionIndex(
        ChatSessionStore store, out ChatSessionIndex index, out string error)
    {
        try
        {
            index = store.Load();
            error = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            index = null!;
            error = $"读取会话索引失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>解析可选的日期过滤参数（yyyy-MM-dd）；传空表示不过滤。</summary>
    private static bool TryParseSessionDay(string? date, out DateOnly? day, out string error)
    {
        day = null;
        error = string.Empty;
        var raw = (date ?? string.Empty).Trim();
        if (raw.Length == 0) return true;

        if (!DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed))
        {
            error = $"日期「{raw}」格式无效，请用 yyyy-MM-dd（例如 2026-11-08）。";
            return false;
        }

        day = parsed;
        return true;
    }

    /// <summary>时间段参数接受的本地时间格式：只写日期时按当天 00:00 处理。</summary>
    private static readonly string[] SessionTimeFormats =
    [
        "yyyy-MM-dd",
        "yyyy-MM-dd HH:mm",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-ddTHH:mm",
        "yyyy-MM-ddTHH:mm:ss",
    ];

    /// <summary>解析可选的时间段端点（本地时间）；传空表示该端不限，失败时返回可读原因。</summary>
    internal static bool TryParseSessionTime(
        string? value, string parameterName, out DateTimeOffset? time, out string error)
    {
        time = null;
        error = string.Empty;
        var raw = (value ?? string.Empty).Trim();
        if (raw.Length == 0) return true;

        if (!DateTime.TryParseExact(raw, SessionTimeFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed))
        {
            error = $"{parameterName}「{raw}」格式无效，请用 yyyy-MM-dd HH:mm，也可只写 yyyy-MM-dd。";
            return false;
        }

        // 输入没有时区信息：按本地时间解释，和历史记录展示（FormatSessionTime）保持一致
        var local = DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified);
        time = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
        return true;
    }

    /// <summary>时间段在回执里的可读描述；两端都为空时不会走到这里。</summary>
    private static string DescribeSessionRange(DateTimeOffset? start, DateTimeOffset? end) => (start, end) switch
    {
        ({ } from, { } to) => $"{FormatSessionTime(from)} 至 {FormatSessionTime(to)}",
        ({ } from, null) => $"{FormatSessionTime(from)} 之后",
        (null, { } to) => $"{FormatSessionTime(to)} 之前",
        _ => "全部时间",
    };

    /// <summary>会话列表：可只列某天更新过的会话；最后一条用户消息只做短预览；当前会话额外标注。</summary>
    private static string DescribeSessions(
        IReadOnlyList<SessionRecord> records,
        string? currentId,
        DateOnly? day)
    {
        var visible = day is { } filterDay
            ? records.Where(record => LocalDate(record.UpdatedAt) == filterDay).ToList()
            : records;
        if (visible.Count == 0)
            return $"{FormatSessionDate(day!.Value)} 没有更新过的会话。";

        var header = day is { } headerDay
            ? $"共 {visible.Count} 个会话（{FormatSessionDate(headerDay)} 更新；用 get_session_history 读取某个会话）："
            : $"共 {visible.Count} 个会话（用 get_session_history 读取某个会话）：";
        var builder = new StringBuilder(header);
        foreach (var record in visible.OrderByDescending(item => item.UpdatedAt))
        {
            builder.Append("\n- id=").Append(record.Id)
                .Append(" 标题「").Append(record.Title).Append('」')
                .Append(" 更新于=").Append(FormatSessionTime(record.UpdatedAt))
                .Append(" 消息数=").Append(record.MessageCount)
                .Append(" 工作区=").Append(WorkspaceText(record.WorkspacePath));

            if (string.Equals(record.Id, currentId, StringComparison.Ordinal))
                builder.Append("（当前会话）");

            if (!string.IsNullOrWhiteSpace(record.LastUserText))
                builder.Append(" 最后用户消息：").Append(
                    Truncate(record.LastUserText.ReplaceLineEndings(" ").Trim(), SessionHistoryPreviewLength));
        }

        return builder.ToString();
    }

    /// <summary>当前会话 id：优先取对话轮次写入的会话上下文，轮次外再退回会话目录名。</summary>
    private static string? CurrentSessionId()
    {
        if (ToolInvocationContext.CurrentSessionId is { Length: > 0 } sessionId) return sessionId;

        var directory = ToolInvocationContext.SessionDirectory;
        if (string.IsNullOrWhiteSpace(directory)) return null;

        try
        {
            var id = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)));
            return ChatSessionStore.IsSafeId(id) ? id : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string FormatSessionTime(DateTimeOffset time) =>
        time.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    private static string FormatSessionDate(DateOnly date) => date.ToString("yyyy-MM-dd");

    private static DateOnly LocalDate(DateTimeOffset time) =>
        DateOnly.FromDateTime(time.ToLocalTime().DateTime);

    private static string WorkspaceText(string? workspacePath) =>
        string.IsNullOrWhiteSpace(workspacePath) ? "（默认）" : workspacePath;
}
