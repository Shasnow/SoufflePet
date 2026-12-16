// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.ComponentModel;
using System.Globalization;
using System.Text;

namespace SoufflePet.Core.Services.Tools;

/// <summary>
/// 定时任务工具：列出由独立的 <c>list_scheduled_tasks</c> 承载；查看 / 新建 / 修改 / 删除由
/// <c>scheduled_task</c> 承载，由 <c>action</c> 参数（get / create / update / delete）选择行为。
/// </summary>
public sealed partial class ChatTools
{
    /// <summary>定时任务工具名：审批气泡与工具声明共用同一个字符串，避免两处手写脱钩。</summary>
    private const string ScheduledTaskToolName = "scheduled_task";

    /// <summary>
    /// 定时任务工具的唯一入口：<paramref name="action" /> 选择行为（get / create / update / delete），
    /// 其余参数按行为取用，不适用的参数忽略。各行为的参数校验与结果见对应的私有方法。
    /// </summary>
    private Task<string> ScheduledTask(
        [Description("Action: get=view one task, create=create, update=modify, delete=delete")] string action,
        [Description("Task id or a unique task name (required for get / update / delete; use list_scheduled_tasks to look it up first)")] string? id = null,
        [Description("Task name, e.g. 'drink water reminder'")] string? name = null,
        [Description("Task content, e.g. 'remind me to drink water'")] string? content = null,
        [Description("Schedule kind: once, daily, weekly, monthly, interval; create defaults to once, update keeps the current schedule when omitted")] string? kind = null,
        [Description("Trigger time in 24-hour HH:mm, e.g. 09:30; not needed for interval")] string? time = null,
        [Description("Trigger date for once in yyyy-MM-dd, e.g. 2026-10-27; omitted means today")] string? date = null,
        [Description("Weekdays for weekly, comma separated, 1=Monday to 7=Sunday, e.g. '1,3,5'; empty means every day")] string? weekdays = null,
        [Description("Day of month for monthly, 1-31; if the month is shorter the last day is used (e.g. 31 in February means 28/29)")] int? dayOfMonth = null,
        [Description("Interval in minutes for interval, 1-10080; default 60")] int? intervalMinutes = null,
        [Description("Whether the task is enabled; create defaults to enabled, update keeps the current state when omitted")] bool? enabled = null,
        [Description("Workspace directory the task runs in; relative paths resolve against the current session workspace; omitted delivers to the global scheduled-task conversation; update with an empty string reverts to global")] string? workspace = null,
        [Description("Target conversation id or title; when set, reminders go straight to that conversation (workspace no longer applies). Omitted uses the task's own conversation; update with an empty string reverts to the task's own conversation")] string? session = null,
        CancellationToken cancellationToken = default)
    {
        var verb = action?.Trim().ToLowerInvariant() ?? string.Empty;
        return verb switch
        {
            "get" => Task.FromResult(GetScheduledTask(id ?? string.Empty)),
            "create" => CreateScheduledTask(
                name ?? string.Empty, content ?? string.Empty, kind, time, date, weekdays, dayOfMonth,
                intervalMinutes, enabled, workspace, session, cancellationToken),
            "update" => UpdateScheduledTask(
                id ?? string.Empty, name, content, kind, time, date, weekdays, dayOfMonth, intervalMinutes,
                enabled, workspace, session, cancellationToken),
            "delete" => DeleteScheduledTask(id ?? string.Empty, cancellationToken),
            _ => Task.FromResult(UnknownTaskAction(action)),
        };
    }

    /// <summary>列出全部定时任务（数据取自调度服务，这里只负责转成可读文本）。</summary>
    private string ListScheduledTasks()
    {
        var tasks = _scheduledTasks.ListScheduledTasks();
        if (tasks.Count == 0) return "当前没有任何定时任务。";

        var builder = new StringBuilder($"共 {tasks.Count} 条定时任务：");
        foreach (var task in tasks)
        {
            builder.Append("\n- id=").Append(task.Id)
                .Append(" 名称「").Append(task.Name).Append('」')
                .Append(" 状态=").Append(task.Enabled ? "启用" : "停用")
                .Append(" 计划=").Append(task.ScheduleText)
                .Append(" 下次触发=").Append(task.NextRunText)
                .Append(" 投递=").Append(TaskTargetText(task.SessionId, task.WorkspacePath))
                .Append(" 内容=").Append(ContentPreview(task.Content));
        }
        return builder.ToString();
    }

    /// <summary>
    /// 查看单条定时任务：给出列表里被截断的内容全文，以及调度、投递目标、上次与下次触发等详情。
    /// id 或唯一名称都可以定位（与修改 / 删除工具一致）。
    /// </summary>
    private string GetScheduledTask(
        [Description("Task id or a unique task name")] string id)
        => _scheduledTasks.FindTask(id) is { } task
            ? DescribeTask(task)
            : TaskLookupFailed(id, _scheduledTasks.ListScheduledTasks());

    /// <summary>把一条定时任务转成详情文本（列表里只给截断预览，这里给全文与运行态信息）。</summary>
    internal static string DescribeTask(ScheduledTask task)
    {
        var builder = new StringBuilder()
            .Append("定时任务「").Append(task.Name).Append("」（id=").Append(task.Id).Append("）")
            .Append("\n状态：").Append(task.Enabled ? "启用" : "停用")
            .Append(task.Completed ? "（单次任务已执行完毕）" : string.Empty)
            .Append("\n调度：").Append(task.ScheduleText)
            .Append("\n下次触发：").Append(task.NextRunText)
            .Append("\n上次触发：").Append(task.LastRunAt is { } last
                ? last.ToString("yyyy-MM-dd HH:mm")
                : "从未触发")
            .Append("\n投递：").Append(TaskTargetText(task.SessionId, task.WorkspacePath));
        if (!string.IsNullOrWhiteSpace(task.ModelKey))
            builder.Append("\n模型：").Append(task.ModelKey);

        builder.Append("\n内容：").Append(task.Content.Trim() is { Length: > 0 } content
            ? Truncate(content, TaskContentDetailMaxLength)
            : "(空)");
        return builder.ToString();
    }

    /// <summary>新建定时任务：校验参数后交给调度服务落盘。</summary>
    private async Task<string> CreateScheduledTask(
        [Description("Task name, e.g. 'drink water reminder'")] string name,
        [Description("Task content, e.g. 'remind me to drink water'")] string content,
        [Description("Schedule kind: once, daily, weekly, monthly, interval; omitted means once")] string? kind = null,
        [Description("Trigger time in 24-hour HH:mm, e.g. 09:30; not needed for interval")] string? time = null,
        [Description("Trigger date for once in yyyy-MM-dd, e.g. 2026-10-27; omitted means today")] string? date = null,
        [Description("Weekdays for weekly, comma separated, 1=Monday to 7=Sunday, e.g. '1,3,5'; empty means every day")] string? weekdays = null,
        [Description("Day of month for monthly, 1-31; if the month is shorter the last day is used (e.g. 31 in February means 28/29)")] int? dayOfMonth = null,
        [Description("Interval in minutes for interval, 1-10080; default 60")] int? intervalMinutes = null,
        [Description("Whether the task is enabled; default true")] bool? enabled = null,
        [Description("Workspace directory the task runs in; relative paths resolve against the current session workspace; omitted delivers to the global scheduled-task conversation")] string? workspace = null,
        [Description("Target conversation id or title; when set, reminders go straight to that conversation (workspace no longer applies). Omitted uses the task's own conversation")] string? session = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(content))
            return "任务内容不能为空";
        if (!TryParseKind(kind, out var parsedKind)) return UnrecognizedKind(kind);
        if (!TryBuildSchedule(parsedKind, time, date, weekdays, dayOfMonth, intervalMinutes, out var schedule, out var error))
            return error;
        if (!TryResolveTaskSession(session, out var sessionId, out var sessionError))
            return sessionError;

        // 指定了目标会话时工作区不起作用：提醒落到该会话自带的目录
        string? workspacePath = null;
        if (sessionId is null && !TryResolveTaskWorkspace(workspace, out workspacePath, out var workspaceError))
            return workspaceError;

        var taskName = string.IsNullOrWhiteSpace(name) ? "新任务" : name.Trim();
        var taskContent = content.Trim();
        var preview = ScheduledTaskService.PreviewTask(null, taskName, taskContent, schedule, enabled);
        var detail = $"新建任务「{preview.Name}」（{preview.ScheduleText}，{(preview.Enabled ? "启用" : "停用")}，"
            + $"投递到：{TaskTargetText(sessionId, workspacePath)}）\n"
            + $"内容：{ContentPreview(preview.Content)}";
        if (!await _access.RequestApprovalAsync(ScheduledTaskToolName, detail, cancellationToken).ConfigureAwait(false))
            return ApprovalDenied(cancellationToken, "新建定时任务");

        var created = _scheduledTasks.CreateScheduledTask(
            taskName, taskContent, schedule, workspacePath, sessionId: sessionId, enabled: enabled);
        return $"已新建定时任务「{created.Name}」（{created.ScheduleText}，{(created.Enabled ? "启用" : "停用")}，"
            + $"投递到：{TaskTargetText(created.SessionId, created.WorkspacePath)}），"
            + $"下次触发 {created.NextRunText}。";
    }

    /// <summary>修改定时任务：校验参数后交给调度服务落盘（只改传入的字段）。</summary>
    private async Task<string> UpdateScheduledTask(
        [Description("Id of the task to modify")] string id,
        [Description("New task name; omitted keeps the current one")] string? name = null,
        [Description("New task content; omitted keeps the current one")] string? content = null,
        [Description("New schedule kind: once/daily/weekly/monthly/interval; omitted keeps the current one")] string? kind = null,
        [Description("New trigger time, HH:mm; omitted keeps the current one")] string? time = null,
        [Description("New trigger date for once, yyyy-MM-dd; omitted keeps the current one")] string? date = null,
        [Description("New weekdays for weekly, e.g. '1,3,5'; an empty string means every day; omitted keeps the current one")] string? weekdays = null,
        [Description("New day of month for monthly (1-31); omitted keeps the current one")] int? dayOfMonth = null,
        [Description("New interval in minutes for interval, 1-10080; omitted keeps the current one")] int? intervalMinutes = null,
        [Description("Whether the task is enabled; omitted keeps the current state")] bool? enabled = null,
        [Description("New workspace directory; relative paths resolve against the current session workspace, an empty string reverts to the global scheduled-task conversation; omitted keeps the current one")] string? workspace = null,
        [Description("New target conversation id or title; when set the workspace no longer applies, an empty string reverts to the task's own conversation; omitted keeps the current one")] string? session = null,
        CancellationToken cancellationToken = default)
    {
        if (_scheduledTasks.FindTask(id) is not { } task) return TaskLookupFailed(id, _scheduledTasks.ListScheduledTasks());

        var targetKind = task.Kind;
        if (kind is not null && !TryParseKind(kind, out targetKind)) return UnrecognizedKind(kind);

        ScheduledTaskSchedule? schedule = null;
        if (kind is not null || time is not null || date is not null || weekdays is not null
            || dayOfMonth is not null || intervalMinutes is not null)
        {
            if (!TryBuildSchedule(targetKind, time, date, weekdays, dayOfMonth, intervalMinutes, out var parsed, out var error))
                return error;
            schedule = parsed;
        }

        // null 表示保持原样；空字符串表示改回独立会话（交给调度服务清空）
        var sessionSpecified = session is not null;
        string? sessionId = null;
        if (sessionSpecified && !string.IsNullOrWhiteSpace(session))
        {
            if (!TryResolveTaskSession(session, out sessionId, out var sessionError))
                return sessionError;
        }
        else if (sessionSpecified)
        {
            sessionId = string.Empty;
        }

        // null 表示保持原样；空字符串表示改回全局（交给调度服务清空）
        var workspaceSpecified = workspace is not null;
        string? workspacePath = null;
        if (workspaceSpecified && !string.IsNullOrWhiteSpace(workspace))
        {
            if (!TryResolveTaskWorkspace(workspace, out workspacePath, out var workspaceError))
                return workspaceError;
        }
        else if (workspaceSpecified)
        {
            workspacePath = string.Empty;
        }

        var newName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        var newContent = string.IsNullOrWhiteSpace(content) ? null : content.Trim();
        if (newName is null && newContent is null && schedule is null && enabled is null
            && !workspaceSpecified && !sessionSpecified)
            return "没有给出任何要修改的内容：请至少提供名称、内容、调度、工作区、投递会话或启用状态中的一项。";
        var preview = ScheduledTaskService.PreviewTask(task, newName, newContent, schedule, enabled);
        var targetWorkspace = workspaceSpecified ? workspacePath : task.WorkspacePath;
        var targetSession = sessionSpecified ? sessionId : task.SessionId;
        var detail = $"修改任务「{task.Name}」\n"
            + $"当前：{task.ScheduleText}，{(task.Enabled ? "启用" : "停用")}，投递到：{TaskTargetText(task.SessionId, task.WorkspacePath)}\n"
            + $"改动后：{preview.ScheduleText}，{(preview.Enabled ? "启用" : "停用")}，投递到：{TaskTargetText(targetSession, targetWorkspace)}\n"
            + $"内容：{ContentPreview(preview.Content)}";
        if (!await _access.RequestApprovalAsync(ScheduledTaskToolName, detail, cancellationToken).ConfigureAwait(false))
            return ApprovalDenied(cancellationToken, "修改定时任务");

        return _scheduledTasks.UpdateScheduledTask(
            task.Id, newName, newContent, schedule, enabled, workspacePath, sessionId: sessionId) is { } updated
            ? $"已修改定时任务「{updated.Name}」（{updated.ScheduleText}，投递到：{TaskTargetText(updated.SessionId, updated.WorkspacePath)}），"
                + $"下次触发 {updated.NextRunText}。"
            : TaskLookupFailed(id, _scheduledTasks.ListScheduledTasks());
    }

    /// <summary>删除定时任务：先查后交给调度服务删除。</summary>
    private async Task<string> DeleteScheduledTask(
        [Description("Id of the task to delete")] string id,
        CancellationToken cancellationToken = default)
    {
        if (_scheduledTasks.FindTask(id) is not { } task) return TaskLookupFailed(id, _scheduledTasks.ListScheduledTasks());

        var detail = $"删除任务「{task.Name}」（{task.ScheduleText}）\n内容：{ContentPreview(task.Content)}";
        if (!await _access.RequestApprovalAsync(ScheduledTaskToolName, detail, cancellationToken).ConfigureAwait(false))
            return ApprovalDenied(cancellationToken, "删除定时任务");

        return _scheduledTasks.DeleteScheduledTask(task.Id) is { } removed
            ? $"已删除定时任务「{removed.Name}」。"
            : TaskLookupFailed(id, _scheduledTasks.ListScheduledTasks());
    }

    /// <summary>校验并把模型的调度参数组装成强类型对象：全部参数解析成功才返回。</summary>
    private static bool TryBuildSchedule(
        ScheduledTaskKind kind, string? time, string? date, string? weekdays, int? dayOfMonth,
        int? intervalMinutes, out ScheduledTaskSchedule schedule, out string error)
    {
        schedule = new ScheduledTaskSchedule(kind);
        error = string.Empty;

        TimeSpan? parsedTime = null;
        if (time is not null)
        {
            if (!TryParseTimeOfDay(time, out var timeValue))
            {
                error = $"触发时刻「{time}」无法识别，请用 24 小时制 HH:mm，例如 09:30。";
                return false;
            }
            parsedTime = timeValue;
        }

        DateTimeOffset? parsedDate = null;
        if (date is not null)
        {
            if (!TryParseDate(date, out var dateValue))
            {
                error = $"日期「{date}」无法识别，请用 yyyy-MM-dd，例如 2026-10-27。";
                return false;
            }
            parsedDate = dateValue;
        }

        List<DayOfWeek>? parsedWeekdays = null;
        if (weekdays is not null)
        {
            if (!TryParseWeekdays(weekdays, out var daysValue))
            {
                error = $"星期「{weekdays}」无法识别，请用逗号分隔的 1-7（1=周一 … 7=周日），例如 \"1,3,5\"。";
                return false;
            }
            parsedWeekdays = daysValue;
        }

        int? parsedInterval = null;
        if (intervalMinutes is { } minutes)
        {
            if (minutes is < MinTaskIntervalMinutes or > MaxTaskIntervalMinutes)
            {
                error = $"间隔分钟数 {minutes} 超出范围（{MinTaskIntervalMinutes}-{MaxTaskIntervalMinutes}）。";
                return false;
            }
            parsedInterval = minutes;
        }

        int? parsedDayOfMonth = null;
        if (dayOfMonth is { } day)
        {
            if (day is < 1 or > 31)
            {
                error = $"每月触发日期 {day} 超出范围（1-31）。";
                return false;
            }
            parsedDayOfMonth = day;
        }

        schedule = new ScheduledTaskSchedule(
            kind, parsedTime, parsedDate, parsedWeekdays, parsedInterval, parsedDayOfMonth);
        return true;
    }

    /// <summary>解析调度方式（中英文别名）；未提供（null / 空）时按默认的单次任务处理。</summary>
    private static bool TryParseKind(string? kind, out ScheduledTaskKind result)
    {
        result = ScheduledTaskKind.Once;
        switch (kind?.Trim().ToLowerInvariant())
        {
            case null:
            case "":
            case "default":
            case "once":
            case "single":
            case "单次":
                result = ScheduledTaskKind.Once;
                return true;
            case "daily":
            case "day":
            case "每日":
            case "每天":
                result = ScheduledTaskKind.Daily;
                return true;
            case "weekly":
            case "week":
            case "每周":
                result = ScheduledTaskKind.Weekly;
                return true;
            case "monthly":
            case "month":
            case "每月":
                result = ScheduledTaskKind.Monthly;
                return true;
            case "interval":
            case "repeat":
            case "间隔":
            case "循环":
                result = ScheduledTaskKind.Interval;
                return true;
            default:
                return false;
        }
    }

    /// <summary>解析触发时刻（hh:mm / h:mm / hh:mm:ss）。</summary>
    private static bool TryParseTimeOfDay(string time, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        if (TimeSpan.TryParseExact(time.Trim(), [@"hh\:mm", @"h\:mm", @"hh\:mm\:ss", @"h\:mm\:ss"], CultureInfo.InvariantCulture, out var parsed)
            && parsed >= TimeSpan.Zero && parsed < TimeSpan.FromDays(1))
        {
            result = parsed;
            return true;
        }
        return false;
    }

    /// <summary>解析单次任务的日期（yyyy-MM-dd）。</summary>
    private static bool TryParseDate(string date, out DateTimeOffset result)
    {
        if (DateTimeOffset.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            result = parsed;
            return true;
        }
        result = default;
        return false;
    }

    /// <summary>解析星期（1=周一 … 7=周日，逗号/顿号/分隔符分隔；空字符串表示每天）。</summary>
    private static bool TryParseWeekdays(string weekdays, out List<DayOfWeek> result)
    {
        result = [];
        var trimmed = weekdays.Trim();
        if (trimmed.Length == 0) return true;

        foreach (var token in trimmed.Split([',', '，', '、', '/', ';', '；', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(token.Trim(), out var number) || number is < 1 or > 7) return false;
            var day = number == 7 ? DayOfWeek.Sunday : (DayOfWeek)number;
            if (!result.Contains(day)) result.Add(day);
        }
        return result.Count > 0;
    }

    /// <summary>
    /// 解析任务工作区：空表示全局；相对路径按当前会话工作区解析，且必须是已存在的目录，
    /// 避免建出一条触发时静默回落到全局会话的任务。
    /// </summary>
    private static bool TryResolveTaskWorkspace(string? workspace, out string? fullPath, out string error)
    {
        fullPath = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(workspace)) return true;

        var raw = workspace.Trim();
        if (raw.StartsWith('@')) raw = raw[1..].Trim().Trim('"');

        string resolved;
        try
        {
            resolved = WorkspaceContext.Resolve(raw);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"工作区路径无效：{ex.Message}";
            return false;
        }

        if (!Directory.Exists(resolved))
        {
            error = $"工作区「{raw}」不存在或不是目录：{resolved}";
            return false;
        }

        fullPath = resolved;
        return true;
    }

    /// <summary>
    /// 解析任务投递的目标会话：空表示使用任务独立会话；支持会话 id 或标题（同名会话必须唯一），
    /// 只接受已存在的普通会话，避免建出触发时静默回退的任务。
    /// </summary>
    private static bool TryResolveTaskSession(string? session, out string? sessionId, out string error)
    {
        sessionId = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(session)) return true;

        var raw = session.Trim();
        var store = ChatSessionStore.CreateDefault();
        if (!TryLoadSessionIndex(store, out var index, out error)) return false;

        var byId = index.Sessions.FirstOrDefault(record =>
            string.Equals(record.Id, raw, StringComparison.OrdinalIgnoreCase));
        if (byId is not null)
        {
            if (!string.IsNullOrEmpty(byId.ParentSessionId))
            {
                error = $"会话「{raw}」是子代理会话，不能作为定时任务的投递目标。";
                return false;
            }

            sessionId = byId.Id;
            return true;
        }

        var matches = index.Sessions
            .Where(record => string.IsNullOrEmpty(record.ParentSessionId)
                             && string.Equals(record.Title, raw, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count == 1)
        {
            sessionId = matches[0].Id;
            return true;
        }

        error = matches.Count == 0
            ? $"没有找到会话「{raw}」；可以先用 list_sessions 查看会话列表，或改用会话 id。"
            : $"有 {matches.Count} 个同名会话「{raw}」，请改用会话 id。";
        return false;
    }

    /// <summary>任务投递目标的展示文本：指定会话时给出标题与 id，否则按工作区描述。</summary>
    private static string TaskTargetText(string? sessionId, string? workspacePath) =>
        string.IsNullOrWhiteSpace(sessionId) ? TaskWorkspaceText(workspacePath) : $"指定会话 {SessionLabel(sessionId)}";

    /// <summary>会话的「标题（id）」展示文本；索引读取失败或会话已删除时只显示 id。</summary>
    private static string SessionLabel(string sessionId)
    {
        try
        {
            var index = ChatSessionStore.CreateDefault().Load();
            var record = index.Sessions.FirstOrDefault(item =>
                string.Equals(item.Id, sessionId, StringComparison.OrdinalIgnoreCase));
            return record is null ? $"id={sessionId}" : $"「{record.Title}」（id={sessionId}）";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"id={sessionId}";
        }
    }

    /// <summary>任务工作区的展示文本：未指定时为默认分组。</summary>
    private static string TaskWorkspaceText(string? workspacePath) =>
        string.IsNullOrWhiteSpace(workspacePath) ? "默认分组" : workspacePath;

    /// <summary>把任务内容压成单行预览，供审批与结果转述。</summary>
    private static string ContentPreview(string content)
    {
        var singleLine = content.ReplaceLineEndings(" ").Trim();
        return singleLine.Length == 0 ? "(空)" : Truncate(singleLine, TaskContentPreviewLength);
    }

    private static string ApprovalDenied(CancellationToken cancellationToken, string action) =>
        cancellationToken.IsCancellationRequested
            ? $"{action}已取消。"
            : $"用户拒绝{action}，不要重试，改为告知用户已被拒绝。";

    /// <summary>
    /// 没找到任务时的提示：id 与名称都不命中时给出通用提示；名称命中多个任务时说明是重名，
    /// 并列出可用的 id，避免模型把「无法唯一确定」当成「名称不可用」反复重试。
    /// </summary>
    internal static string TaskLookupFailed(string id, IReadOnlyList<ScheduledTask> tasks)
    {
        var key = id.Trim();
        if (key.Length == 0) return "请提供任务 id 或唯一的任务名称，可先用 list_scheduled_tasks 查看。";

        var matches = tasks
            .Where(task => string.Equals(task.Name, key, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length > 1)
        {
            return $"名称「{key}」对应 {matches.Length} 个定时任务，请改用 id："
                + string.Join("、", matches.Select(task => $"{task.Name}（id={task.Id}）")) + "。";
        }

        return $"没有找到 id 或名称为「{key}」的定时任务，请先用 list_scheduled_tasks 确认。";
    }

    private static string UnknownTaskAction(string? action) =>
        $"无法识别的操作「{action}」，请用 action=get / create / update / delete。";

    private static string UnrecognizedKind(string? kind) =>
        $"无法识别的调度方式「{kind}」，请用 once / daily / weekly / monthly / interval。";
}
