// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Chat;

/// <summary>创建/解析/打开/关闭会话与闲置卸载。</summary>
public sealed partial class ChatSessionManager
{
    /// <summary>
    /// 新建会话：只在内存里开一个草稿，不写会话元数据、不建会话目录。
    /// 草稿在第一条消息发出后由 <see cref="OnSessionSummary" /> 转正并进入侧栏列表。
    /// 已经停在空白草稿上时直接复用它；其它遗留草稿会被丢弃，避免堆出多个隐形会话。
    /// </summary>
    public async Task<SessionRecord> CreateAsync(string? workspacePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? full = null;
        if (!string.IsNullOrWhiteSpace(workspacePath))
        {
            try
            {
                full = Path.GetFullPath(workspacePath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new ChatSessionException("invalid_argument", "工作区路径无效");
            }

            if (!Directory.Exists(full)) throw new ChatSessionException("invalid_argument", "工作区目录不存在");
        }

        if (full is not null)
        {
            if (!_settings.WorkspacePaths.Any(path =>
                    string.Equals(path, full, StringComparison.OrdinalIgnoreCase)))
                _settings.WorkspacePaths = [.. _settings.WorkspacePaths, full];
            _settings.ActiveWorkspacePath = full;
            _settings.Save();
        }

        // 已经停在空白草稿上：直接复用它（连点「新会话」不会丢正在输入的内容，也不会堆出多个草稿）
        SessionRecord? activeDraft;
        lock (_gate)
        {
            activeDraft = _activeId is not null && _drafts.Contains(_activeId)
                ? _records.FirstOrDefault(record => record.Id == _activeId)
                : null;
        }

        if (activeDraft is not null)
        {
            var session = await OpenAsync(activeDraft.Id, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(activeDraft.WorkspacePath, full, StringComparison.OrdinalIgnoreCase))
            {
                await session.SwitchWorkspaceAsync(full ?? string.Empty).ConfigureAwait(false);
                lock (_gate)
                {
                    var index = _records.FindIndex(record => record.Id == activeDraft.Id);
                    if (index >= 0) _records[index] = _records[index] with { WorkspacePath = full };
                }

                activeDraft = activeDraft with { WorkspacePath = full };
            }

            return activeDraft;
        }

        var discarded = RemoveDraftsLocked();

        var record = _store.NewDraftRecord(full);
        lock (_gate)
        {
            _records.Add(record);
            _drafts.Add(record.Id);
            _activeId = record.Id;
        }

        var created = OpenCore(record.Id);
        created?.Activate();

        foreach (var (discardedRecord, draft) in discarded)
        {
            await draft.DisposeAsync().ConfigureAwait(false);
            _store.DeleteDraft(discardedRecord.Id, discardedRecord.WorkspacePath);
            if (_plugins is not null)
            {
                await _plugins.NotifySessionDeletedAsync(discardedRecord.Id, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }

        Logger.Information("draft session created id={Id} workspace={Workspace}", record.Id, full);
        return record;
    }

    /// <summary>
    /// 清掉所有还没发过消息的草稿（含当前正在看的那个），返回需要释放的会话实例与其记录。
    /// 草稿没有内容可丢，连点「新会话」不会堆出多个隐形会话。
    /// </summary>
    private List<(SessionRecord Record, ChatSession Session)> RemoveDraftsLocked()
    {
        List<(SessionRecord, ChatSession)> removed = [];
        lock (_gate)
        {
            foreach (var id in _drafts.ToList())
            {
                var record = _records.FirstOrDefault(item => item.Id == id);
                if (record is null) continue;
                if (_open.Remove(id, out var session)) removed.Add((record, session));
                _records.RemoveAll(item => item.Id == id);
                _drafts.Remove(id);
                if (string.Equals(_activeId, id, StringComparison.Ordinal)) _activeId = null;
            }
        }

        return removed;
    }

    /// <summary>
    /// 按 id 取（必要时打开）会话，但不改变活动会话；<c>chat.*</c> 显式指定 sessionId 时用它。
    /// 已打开的会话直接复用内存实例，不会重新读取对话文件。
    /// </summary>
    public async Task<ChatSession> ResolveAsync(string sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ChatSession? session;
        lock (_gate) _open.TryGetValue(sessionId, out session);
        if (session is not null) return session;

        return await Task.Run(() => OpenCore(sessionId), cancellationToken).ConfigureAwait(false)
               ?? throw new ChatSessionException("not_found", "会话不存在");
    }

    /// <summary>当前已打开的会话快照（拷贝，调用方可在管理器锁外使用）。</summary>
    public IReadOnlyList<ChatSession> OpenSessions
    {
        get
        {
            lock (_gate) return [.. _open.Values];
        }
    }

    /// <summary>
    /// 取平台消息专用会话：按标题「平台消息」识别；不存在时创建并立即写入它自己的元数据。
    /// 它不会切换当前活动会话，平台提醒固定进入同一个会话，避免打断用户正在看的对话，也让请求前缀保持稳定。
    /// </summary>
    public Task<ChatSession> GetOrCreatePlatformInboxAsync(CancellationToken cancellationToken)
        => GetOrCreateDedicatedSessionAsync(PlatformInboxTitle, null, null, cancellationToken);

    /// <summary>
    /// 是否平台消息专用会话：固定标题即身份；定时任务会话与子代理会话即使同名也不算。
    /// 界面据此在会话列表里显示平台图标。
    /// </summary>
    public static bool IsPlatformInbox(SessionRecord record) =>
        record.ScheduledTaskId is null
        && record.ParentSessionId is null
        && DedicatedSessionTitles.IsReserved(record.Title);

    /// <summary>
    /// 按「标题 + 工作区」取后台专用会话：同名会话只保留一个；独立定时任务会话（有任务归属）
    /// 与子代理会话不参与匹配，避免被误当成后台收件箱。
    /// </summary>
    private async Task<ChatSession> GetOrCreateDedicatedSessionAsync(
        string title,
        string? workspacePath,
        string? modelKey,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var workspace = NormalizeWorkspacePath(workspacePath);
        if (workspace is null && !string.IsNullOrWhiteSpace(workspacePath))
            Logger.Warning("dedicated session workspace missing, fallback to default title={Title} path={Path}", title, workspacePath);

        var model = NormalizeModelKey(modelKey);
        if (model is null && !string.IsNullOrWhiteSpace(modelKey))
            Logger.Warning("dedicated session model unavailable, keep session model title={Title} model={Model}", title, modelKey);

        SessionRecord record;
        bool created = false;
        bool changed = false;
        lock (_gate)
        {
            var existing = _records.FirstOrDefault(item =>
                item.ScheduledTaskId is null &&
                item.ParentSessionId is null &&
                string.Equals(item.Title, title, StringComparison.Ordinal) &&
                string.Equals(item.WorkspacePath, workspace, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                record = existing;
                if (model is not null && !string.Equals(existing.ModelKey, model, StringComparison.Ordinal))
                {
                    record = existing with { ModelKey = model };
                    var index = _records.FindIndex(item => item.Id == existing.Id);
                    if (index >= 0) _records[index] = record;
                    changed = true;
                }
            }
            else
            {
                record = _store.NewDraftRecord(workspace) with
                {
                    Title = title,
                    ModelKey = model,
                };
                _records.Add(record);
                created = true;
            }
        }

        if (created || changed)
        {
            PersistRecord(record.Id);
            RaiseSessionsChanged();
            Logger.Information(
                "dedicated session {Action} title={Title} id={Id} workspace={Workspace} model={Model}",
                created ? "created" : "updated", title, record.Id, workspace, model);
        }

        var session = await ResolveAsync(record.Id, cancellationToken).ConfigureAwait(false);
        if (model is not null) session.ApplyModelForBackgroundTurn(model);
        return session;
    }

    /// <summary>
    /// 创建一个子代理会话：立即写入它自己的 meta.json 与会话列表（侧栏按 ParentSessionId 隐藏），
    /// 不切换当前活动会话，也不占用草稿名额。子会话沿用父会话的工作区与模型。
    /// 父会话尚未转正（首轮进行中仍是草稿）时先按已有对话把父会话落盘，保证父 id 在磁盘上有效。
    /// </summary>
    public async Task<SessionRecord> CreateChildAsync(
        string parentSessionId,
        string title,
        string? modelKey,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        SessionRecord parent;
        ChatSession? parentSession;
        bool parentIsDraft;
        lock (_gate)
        {
            parent = _records.FirstOrDefault(record => record.Id == parentSessionId)
                     ?? throw new ChatSessionException("not_found", "父会话不存在");
            parentIsDraft = _drafts.Contains(parent.Id);
            _open.TryGetValue(parent.Id, out parentSession);
        }

        // 深度闸门放这里：任何调用方都绕不过去，不再只依靠子代理服务自己先查
        if (DepthOf(parent.Id) >= Math.Max(1, _settings.MaxSubagentDepth))
            throw new ChatSessionException("conflict", "已达到子代理最大嵌套深度，未创建新子代理。");

        // 父会话还是草稿（首轮进行中）：先同步一次摘要让它带着已有对话转正；
        // 仍无消息的草稿（例如刚建好就派生子代理）也强制落盘——
        // 否则子会话的父 id 指向磁盘上不存在的会话，重启加载时会被归一化成普通会话而出现在侧栏
        if (parentIsDraft)
        {
            parentSession?.RaiseSummary();
            SessionRecord? promotedParent = null;
            lock (_gate)
            {
                var index = _records.FindIndex(record => record.Id == parent.Id);
                if (index >= 0) parent = _records[index];
                if (_drafts.Remove(parent.Id) && index >= 0) promotedParent = parent;
            }

            if (promotedParent is not null)
            {
                PersistRecord(promotedParent.Id);
                PersistActive();
            }
        }

        var model = NormalizeModelKey(modelKey) ?? NormalizeModelKey(parent.ModelKey);
        var record = _store.NewDraftRecord(parent.WorkspacePath) with
        {
            Title = string.IsNullOrWhiteSpace(title) ? "子代理" : title.Trim(),
            ParentSessionId = parent.Id,
            ModelKey = model,
        };

        lock (_gate)
        {
            _records.Add(record);
        }

        // 子会话不是草稿：只写它自己的 meta.json，不触碰其它会话的文件
        PersistRecord(record.Id);
        RaiseSessionsChanged();
        Logger.Information("child session created id={Id} parent={Parent} title={Title}", record.Id, parentSessionId, record.Title);
        return record;
    }

    /// <summary>某个会话直接派生的子代理会话（按创建时间排序）。</summary>
    public IReadOnlyList<SessionRecord> ChildSessions(string parentSessionId)
    {
        lock (_gate)
        {
            return [.. _records
                .Where(record => string.Equals(record.ParentSessionId, parentSessionId, StringComparison.Ordinal))
                .OrderBy(record => record.CreatedAt)];
        }
    }

    /// <summary>会话层级深度：普通会话为 0，子代理为 1，子代理再派生的为 2，以此类推。</summary>
    public int DepthOf(string sessionId)
    {
        lock (_gate)
        {
            var depth = 0;
            var current = _records.FirstOrDefault(record => record.Id == sessionId);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (current?.ParentSessionId is { Length: > 0 } parentId && seen.Add(current.Id))
            {
                depth++;
                current = _records.FirstOrDefault(record => record.Id == parentId);
            }

            return depth;
        }
    }

    public async Task<ChatSession> OpenAsync(string sessionId, CancellationToken cancellationToken)
    {
        var session = await ResolveAsync(sessionId, cancellationToken).ConfigureAwait(false);

        bool changed;
        lock (_gate)
        {
            changed = !string.Equals(_activeId, sessionId, StringComparison.Ordinal);
            _activeId = sessionId;
        }

        session.Activate();
        if (changed) RaiseSessionsChanged();
        PersistActive();
        return session;
    }

    /// <summary>
    /// 关闭一个空闲会话实例，释放它占用的消息/历史内存；会话记录与对话文件保留在磁盘，
    /// 下次 <c>session.open</c> / 显式 sessionId 的命令会按需重新加载。
    /// 活动会话、正在生成或还有未发送草稿/附件的会话不允许关闭。
    /// </summary>
    public async Task CloseAsync(string sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ChatSession? session;
        lock (_gate)
        {
            _open.TryGetValue(sessionId, out session);
            if (session is null) return;
            if (string.Equals(_activeId, sessionId, StringComparison.Ordinal))
                throw new ChatSessionException("conflict", "不能关闭当前活动会话");
            if (session.IsBusy)
                throw new ChatSessionException("conflict", "会话正在生成回复，暂时不能关闭");
            if (session.HasUnsavedInput)
                throw new ChatSessionException("conflict", "会话还有未发送的草稿或附件");
            _open.Remove(sessionId);
        }

        await session.DisposeAsync().ConfigureAwait(false);
        Logger.Information("session closed id={Id}", sessionId);
    }

    private void OnIdleTimerTick(object? state) => _ = SweepIdleSessionsAsync();

    /// <summary>扫描并卸载闲置的非活动会话；定时器定期调用，测试也可直接调用。</summary>
    private async Task SweepIdleSessionsAsync()
    {
        List<ChatSession> idle;
        lock (_gate)
        {
            if (_disposed) return;
            var now = Environment.TickCount64;
            var limit = _idleUnloadTimeout.TotalMilliseconds;
            idle = [.. _open
                .Where(pair => !string.Equals(_activeId, pair.Key, StringComparison.Ordinal))
                .Where(pair => !_drafts.Contains(pair.Key))
                .Where(pair => !pair.Value.IsBusy && !pair.Value.HasUnsavedInput)
                .Where(pair => now - pair.Value.LastActivityMilliseconds >= limit)
                .Select(pair => pair.Value)];

            foreach (var session in idle) _open.Remove(session.Id);
        }

        foreach (var session in idle)
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
                Logger.Information("session unloaded idle={Timeout} id={Id}", _idleUnloadTimeout, session.Id);
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "unload session failed id={Id}", session.Id);
            }
        }
    }
}
