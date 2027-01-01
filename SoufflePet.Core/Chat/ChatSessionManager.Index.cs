// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Chat;

/// <summary>重命名、删除、工作区操作与搜索。</summary>
public sealed partial class ChatSessionManager
{
    public Task RenameAsync(string sessionId, string title, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(title)) throw new ChatSessionException("invalid_argument", "标题不能为空");
        if (title.Length > 80) title = title[..80];

        ChatSession? session;
        lock (_gate)
        {
            var index = _records.FindIndex(record => record.Id == sessionId);
            if (index < 0) throw new ChatSessionException("not_found", "会话不存在");

            // 标题是后台收件箱的身份：既不能改掉专用会话的标题，也不能把普通会话改成这两个标题，
            // 否则平台消息 / 定时任务会认错会话或反复新建。
            var current = _records[index];
            if (current.ScheduledTaskId is null && DedicatedSessionTitles.IsReserved(current.Title))
                throw new ChatSessionException("invalid_argument", $"「{current.Title}」是后台专用会话，不能重命名");
            if (DedicatedSessionTitles.IsReserved(title))
                throw new ChatSessionException("invalid_argument", $"「{title}」是后台专用会话名称，请换一个标题");

            _records[index] = _records[index] with { Title = title, UpdatedAt = DateTimeOffset.Now };
            _open.TryGetValue(sessionId, out session);
        }

        session?.SetTitle(title);
        PersistRecord(sessionId);
        RaiseSessionsChanged();
        return Task.CompletedTask;
    }

    public async Task<ChatSessionListPayload> DeleteAsync(string sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        List<SessionRecord> targets;
        List<ChatSession> openSessions = [];
        HashSet<string> removedIds;
        HashSet<string> draftIds;
        lock (_gate)
        {
            if (_records.All(item => item.Id != sessionId))
                throw new ChatSessionException("not_found", "会话不存在");

            // 子代理会话跟着父会话一起删：它们不在侧栏列出，父会话没了就再也进不去
            removedIds = new HashSet<string>(StringComparer.Ordinal) { sessionId };
            bool grown;
            do
            {
                grown = false;
                foreach (var candidate in _records)
                {
                    if (candidate.ParentSessionId is { Length: > 0 } parent
                        && removedIds.Contains(parent) && removedIds.Add(candidate.Id))
                        grown = true;
                }
            } while (grown);

            targets = [.. _records.Where(record => removedIds.Contains(record.Id))];
            draftIds = [.. targets.Where(record => _drafts.Remove(record.Id)).Select(record => record.Id)];

            foreach (var id in removedIds)
            {
                if (_open.Remove(id, out var open)) openSessions.Add(open);
            }
        }

        foreach (var session in openSessions)
        {
            await session.StopAsync().ConfigureAwait(false);
            await session.DisposeAsync().ConfigureAwait(false);
        }

        if (_plugins is not null)
        {
            foreach (var id in removedIds)
                await _plugins.NotifySessionDeletedAsync(id, CancellationToken.None).ConfigureAwait(false);
        }

        foreach (var record in targets)
        {
            // 附件副本与上传分块跟着会话一起清掉，避免删会话后长期残留
            ChatSession.DeleteSessionAttachments(record.Id);

            // 草稿从没落过盘：删掉可能残留的空目录即可，不进回收站
            if (draftIds.Contains(record.Id))
            {
                _store.DeleteDraft(record.Id, record.WorkspacePath);
                continue;
            }

            // 目录缺失（子代理创建后还没落盘就失败）不该挡住记录清理，失败只记日志
            if (!_store.Delete(record))
                Logger.Debug("delete session directory skipped id={Id}", record.Id);
        }

        string? nextActive;
        lock (_gate)
        {
            _records.RemoveAll(record => removedIds.Contains(record.Id));
            if (_activeId is { } active && removedIds.Contains(active))
            {
                // 子代理会话不在侧栏列出，不能作为新的活动会话
                _activeId = _records
                    .Where(record => !_drafts.Contains(record.Id) && record.ParentSessionId is null)
                    .OrderByDescending(record => record.UpdatedAt)
                    .Select(record => record.Id)
                    .FirstOrDefault();
            }

            nextActive = _activeId;
        }

        if (nextActive is null)
        {
            // 删掉最后一个会话：内存里补一个草稿，保证页面有可打开的会话
            await CreateAsync(null, cancellationToken).ConfigureAwait(false);
        }

        PersistActive();
        RaiseSessionsChanged();

        ChatSessionListPayload payload;
        lock (_gate) payload = new ChatSessionListPayload(PersistedLocked(), _activeId);
        return payload;
    }

    /// <summary>删除工作区：组内会话全部移入回收站，并把工作区从历史列表里移除。</summary>
    public async Task<ChatSessionListPayload> DeleteWorkspaceAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? full = NormalizeWorkspacePath(path);
        if (full is null) throw new ChatSessionException("invalid_argument", "工作区目录不存在");

        List<string> ids;
        lock (_gate)
        {
            // 只取根会话：子会话随父会话级联删除，再单独删一次会因找不到而抛错
            ids = _records
                .Where(record => record.ParentSessionId is null)
                .Where(record => record.WorkspacePath is { Length: > 0 } workspace
                    && string.Equals(workspace, full, StringComparison.OrdinalIgnoreCase))
                .Select(record => record.Id)
                .ToList();
        }

        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await DeleteAsync(id, cancellationToken).ConfigureAwait(false);
        }

        // 会话删完后仍有活动会话（可能已是新建草稿），由它负责移除工作区记录并推送新的工作区状态
        var active = ActiveSession;
        if (active is not null)
        {
            await active.DeleteWorkspaceAsync(full).ConfigureAwait(false);
            if (string.Equals(_settings.ActiveWorkspacePath, full, StringComparison.OrdinalIgnoreCase))
            {
                _settings.ActiveWorkspacePath = string.Empty;
                _settings.Save();
            }
        }
        else
        {
            lock (_gate)
            {
                _settings.WorkspacePaths = _settings.WorkspacePaths
                    .Where(item => !string.Equals(item, full, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                _settings.WorkspaceNames = _settings.WorkspaceNames
                    .Where(entry => !string.Equals(entry.Key, full, StringComparison.OrdinalIgnoreCase))
                    .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
                if (string.Equals(_settings.ActiveWorkspacePath, full, StringComparison.OrdinalIgnoreCase))
                    _settings.ActiveWorkspacePath = string.Empty;
            }

            _settings.Save();
        }

        RaiseSessionsChanged();

        ChatSessionListPayload payload;
        lock (_gate) payload = new ChatSessionListPayload(PersistedLocked(), _activeId);
        return payload;
    }

    /// <summary>重命名工作区展示名（只改界面显示，不改磁盘目录）。</summary>
    public async Task<IReadOnlyList<ChatWorkspaceState>> RenameWorkspaceAsync(
        string path,
        string? name,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var active = ActiveSession ?? throw new ChatSessionException("not_found", "当前没有活动会话");
        var workspaces = await active.RenameWorkspaceAsync(path, name).ConfigureAwait(false);
        RaiseSessionsChanged();
        return workspaces;
    }

    public Task<IReadOnlyList<SessionRecord>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            // 与侧栏列表同一口径：子代理会话不在搜索结果里单独出现（它只能从父会话进入）
            var source = PersistedLocked().Where(record => record.ParentSessionId is null).ToList();
            if (string.IsNullOrWhiteSpace(query)) return Task.FromResult<IReadOnlyList<SessionRecord>>(source);
            var result = source
                .Where(record =>
                    Contains(record.Title, query)
                    || Contains(record.LastUserText, query)
                    || Contains(record.WorkspacePath, query))
                .ToList();
            return Task.FromResult<IReadOnlyList<SessionRecord>>(result);
        }
    }

}
