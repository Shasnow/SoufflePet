// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace SoufflePet.Core.Chat;

/// <summary>定时任务会话：每个任务在自己的工作区下使用与任务同名的独立会话。</summary>
public sealed partial class ChatSessionManager
{
    /// <summary>任务名称为空时的兜底标题；正常任务都有名称，会话标题与任务名保持一致。</summary>
    private const string DefaultScheduledTitle = "定时任务";

    /// <summary>
    /// 取某个定时任务的独立会话：按任务 id 查找，不存在时在任务工作区下新建，标题与任务名一致。
    /// 任务未指定工作区时落到默认分组；指定了模型时只切换该会话的模型，不改全局默认模型。
    /// </summary>
    public async Task<ChatSession> GetOrCreateScheduledTaskSessionAsync(
        string taskId,
        string taskName,
        string? workspacePath,
        string? modelKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return await GetOrCreateDedicatedSessionAsync(
                string.IsNullOrWhiteSpace(taskName) ? DefaultScheduledTitle : taskName.Trim(),
                workspacePath,
                modelKey,
                cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        var workspace = NormalizeWorkspacePath(workspacePath);
        if (workspace is null && !string.IsNullOrWhiteSpace(workspacePath))
            Logger.Warning("scheduled task workspace missing, fallback to default task={Task} path={Path}", taskId,
                workspacePath);

        var model = NormalizeModelKey(modelKey);
        var title = string.IsNullOrWhiteSpace(taskName) ? DefaultScheduledTitle : taskName.Trim();

        SessionRecord record;
        bool created = false;
        bool changed = false;
        bool titleChanged = false;
        SessionRecord? retired = null;
        lock (_gate)
        {
            var index = _records.FindIndex(item =>
                string.Equals(item.ScheduledTaskId, taskId, StringComparison.Ordinal));

            // 任务换了工作区：不搬动已有会话目录，旧会话留在原分组转为普通会话，
            // 任务在新工作区另起一个会话（会话目录跟着工作区搬家会带来跨分组写冲突）
            if (index >= 0 && !string.Equals(_records[index].WorkspacePath, workspace, StringComparison.OrdinalIgnoreCase))
            {
                retired = _records[index];
                _records[index] = retired with { ScheduledTaskId = null };
                index = -1;
                changed = true;
            }

            if (index >= 0)
            {
                var existing = _records[index];
                titleChanged = !string.Equals(existing.Title, title, StringComparison.Ordinal);
                var next = existing with
                {
                    Title = title,
                    WorkspacePath = workspace,
                    ModelKey = model ?? existing.ModelKey,
                    UpdatedAt = DateTimeOffset.Now,
                };
                changed = changed || titleChanged
                          || !string.Equals(existing.ModelKey, next.ModelKey, StringComparison.Ordinal);
                record = changed ? next : existing;
                _records[index] = record;
            }
            else
            {
                record = _store.NewDraftRecord(workspace) with
                {
                    Title = title,
                    ScheduledTaskId = taskId,
                    ModelKey = model,
                };
                _records.Add(record);
                created = true;
            }
        }

        if (retired is not null) _store.ClearScheduledTask(retired.Id, retired.WorkspacePath);

        if (created || changed)
        {
            // 记下工作区分组：索引丢失后按目录重建时仍能还原会话的工作区与定时任务归属
            if (created) _store.EnsureGroup(workspace);
            Save();
            RaiseSessionsChanged();
            Logger.Information(
                "scheduled task session {Action} task={Task} id={Id} workspace={Workspace} model={Model}",
                created ? "created" : "updated", taskId, record.Id, workspace, model);
        }

        var session = await ResolveAsync(record.Id, cancellationToken).ConfigureAwait(false);
        if (!created && titleChanged) session.SetTitle(title);
        if (model is not null) session.ApplyModelForBackgroundTurn(model);
        return session;
    }
}
