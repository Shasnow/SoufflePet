// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SoufflePet.Chat;
using SoufflePet.Core.Chat;

namespace SoufflePet.Services;

/// <summary>
/// 会话工具：列出本地会话、读取指定会话的历史，以及把用户消息投递到另一个会话。
/// 目标会话收到消息后会像收到用户输入一样开始自己的回复，当前会话不等待它完成。
/// </summary>
public sealed partial class ChatTools
{
    /// <summary>
    /// 列出本地所有会话（id、标题、工作区、更新时间、消息数）；子代理会话属于内部执行细节，不在列表里出现。
    /// </summary>
    private string ListSessions(
        [Description("只列出该日期更新过的会话，格式 yyyy-MM-dd；不传则列出全部会话")]
        string? date = null)
    {
        var store = ChatSessionStore.CreateDefault();
        if (!TryLoadSessionIndex(store, out var index, out var error)) return error;
        if (!TryParseSessionDay(date, out var day, out error)) return error;

        // 子代理会话是内部执行细节：列表里隐藏，但仍可按 id 用 get_session_history 直接读取
        var visible = index.Sessions
            .Where(record => string.IsNullOrEmpty(record.ParentSessionId))
            .ToList();
        return visible.Count == 0
            ? "当前没有任何会话记录。"
            : DescribeSessions(visible, CurrentSessionId(), day);
    }

    /// <summary>读取指定会话最近若干轮 / 指定日期的用户与助手消息（含子代理会话）。</summary>
    private string GetSessionHistory(
        [Description("会话 id")]
        string sessionId,
        [Description("最多返回多少轮对话（默认 20，上限 200；传 date 时忽略）")]
        int maxTurns = SessionHistoryDefaultTurns,
        [Description("只取该日期的记录，格式 yyyy-MM-dd；不传则取最近的对话")]
        string? date = null)
    {
        var id = (sessionId ?? string.Empty).Trim();
        if (id.Length == 0)
            return "请提供会话 id；先用 list_sessions 查看会话列表。";

        var store = ChatSessionStore.CreateDefault();
        if (!TryLoadSessionIndex(store, out var index, out var error)) return error;
        if (!TryParseSessionDay(date, out var day, out error)) return error;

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
        if (day is { } target)
        {
            var (start, end) = LocalDayRange(target);
            turns = memory.TurnsBetween(start, end, includeTools: false);
        }
        else
        {
            maxTurns = Math.Clamp(maxTurns, 1, SessionHistoryMaxTurns);
            turns = memory.RecentTurns(maxTurns, includeTools: false);
        }

        if (turns.Count == 0)
            return day is { } emptyDay
                ? $"会话「{record.Title}」（id={record.Id}）在 {FormatSessionDate(emptyDay)} 没有对话记录。"
                : $"会话「{record.Title}」（id={record.Id}）还没有对话记录。";

        var rangeText = day is { } readDay
            ? $"{FormatSessionDate(readDay)} 的 {turns.Count} 条记录"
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
                builder.Append("\n…（记录过长，已截断；可指定 date 或减小 maxTurns）");
                break;
            }
        }

        return builder.ToString();
    }

    private async Task<string> SendSessionMessage(
        [Description("目标会话 id；先用 list_sessions 获取")]
        string sessionId,
        [Description("要发送给目标会话的消息正文")]
        string message,
        CancellationToken cancellationToken = default)
    {
        var id = (sessionId ?? string.Empty).Trim();
        if (id.Length == 0)
            return "请提供目标会话 id；先用 list_sessions 查看会话列表。";

        var text = (message ?? string.Empty).Trim();
        if (text.Length == 0) return "消息内容不能为空。";

        if (string.Equals(id, CurrentSessionId(), StringComparison.OrdinalIgnoreCase))
            return "不能给当前会话发消息：你已经在当前会话里，直接回复即可。";

        var manager = _sessions();
        var record = manager.Sessions.FirstOrDefault(item =>
            string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
        if (record is null)
            return $"没有找到会话「{id}」；可以先用 list_sessions 查看会话列表。";

        if (!string.IsNullOrEmpty(record.ParentSessionId))
            return "这是子代理会话：请用 send_message 继续给子代理派活，而不是直接发用户消息。";

        try
        {
            var session = await manager.ResolveAsync(record.Id, cancellationToken).ConfigureAwait(false);
            await session.SendAsync(text, null, cancellationToken).ConfigureAwait(false);
            return $"已把消息发送到会话「{record.Title}」（id={record.Id}），回复会显示在那个会话里。";
        }
        catch (ChatSessionException ex) when (ex.Code == "conflict")
        {
            return $"会话「{record.Title}」正在生成回复或压缩上下文，请稍后再发。";
        }
        catch (ChatSessionException ex)
        {
            return $"向会话「{record.Title}」发送失败：{ex.Message}";
        }
        catch (Exception ex)
        {
            return $"向会话「{record.Title}」发送失败：{ex.Message}";
        }
    }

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

        var directory = ToolInvocationContext.BackupDirectory;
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

    /// <summary>本地日期的起止时间，区间为 [当天 00:00, 次日 00:00)。</summary>
    private static (DateTimeOffset Start, DateTimeOffset End) LocalDayRange(DateOnly date)
    {
        var localStart = date.ToDateTime(TimeOnly.MinValue);
        var start = new DateTimeOffset(localStart, TimeZoneInfo.Local.GetUtcOffset(localStart));
        return (start, start.AddDays(1));
    }

    private static DateOnly LocalDate(DateTimeOffset time) =>
        DateOnly.FromDateTime(time.ToLocalTime().DateTime);

    private static string WorkspaceText(string? workspacePath) =>
        string.IsNullOrWhiteSpace(workspacePath) ? "（默认）" : workspacePath;
}
