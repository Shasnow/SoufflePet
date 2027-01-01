// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Chat;

/// <summary>事件汇聚、会话元数据持久化与释放。</summary>
public sealed partial class ChatSessionManager
{
    /// <summary>
    /// 内部打开：创建会话实例并订阅它的增量/摘要事件；调用方负责持久化。
    /// 构造会话会同步读历史文件，放到管理器锁外执行；并发打开同一 id 时由锁内复查丢弃后建出的实例。
    /// </summary>
    private ChatSession? OpenCore(string sessionId)
    {
        SessionRecord? record;
        lock (_gate)
        {
            if (_open.TryGetValue(sessionId, out var existing)) return existing;
            record = _records.FirstOrDefault(item => item.Id == sessionId);
            if (record is null) return null;
        }

        ChatSession created;
        try
        {
            created = _factory.Create(record, _store);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "open session failed id={Id}", sessionId);
            return null;
        }

        lock (_gate)
        {
            if (_open.TryGetValue(sessionId, out var existing))
            {
                // 并发打开了同一个会话：后建出的实例没有副作用，直接释放
                created.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return existing;
            }

            if (_disposed || _records.All(item => item.Id != sessionId))
            {
                created.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return null;
            }

            created.OpsProduced += OnSessionOps;
            created.SummaryChanged += summary => OnSessionSummary(sessionId, summary);
            created.Attach();
            _open[sessionId] = created;
            return created;
        }
    }

    private void OnSessionOps(ChatOpBatch batch) => OpsProduced?.Invoke(batch);

    private void OnSessionSummary(string sessionId, ChatSessionSummary summary)
    {
        SessionRecord record;
        bool promoted = false;
        lock (_gate)
        {
            var index = _records.FindIndex(item => item.Id == sessionId);
            if (index < 0) return;
            record = _records[index] with
            {
                Title = summary.Title,
                WorkspacePath = summary.WorkspacePath,
                UpdatedAt = summary.UpdatedAt,
                MessageCount = summary.MessageCount,
                LastUserText = summary.LastUserText,
                ModelKey = summary.ModelKey,
            };
            _records[index] = record;

            // 草稿的第一条消息已经进了对话记录：转正并写它自己的 meta.json，进入侧栏列表
            if (_drafts.Contains(sessionId) && summary.MessageCount > 0)
            {
                _drafts.Remove(sessionId);
                promoted = true;
            }
        }

        if (promoted)
        {
            PersistActive();
            Logger.Information("draft session persisted id={Id} title={Title}", sessionId, summary.Title);
        }

        // 只重写发生变化的那一个会话文件，不牵连其它会话（子会话也各写各的）
        PersistRecord(sessionId);
        RaiseSessionsChanged();
    }

    private void RaiseSessionsChanged()
    {
        ChatSessionListPayload payload;
        lock (_gate) payload = new ChatSessionListPayload(PersistedLocked(), _activeId);
        try
        {
            SessionsChanged?.Invoke(payload);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "session list subscriber failed");
        }
    }

    private void PersistActive()
    {
        string? active;
        lock (_gate) active = _activeId is not null && !_drafts.Contains(_activeId) ? _activeId : null;

        if (string.Equals(_settings.UiLastSessionId, active, StringComparison.Ordinal)) return;
        _settings.UiLastSessionId = active ?? string.Empty;
        _settings.Save();
    }

    /// <summary>
    /// 只把一个会话当前最新的 meta.json 写回磁盘（草稿不落盘）。
    /// 取代旧版「每次改动重写整份索引、并顺带回写全部子会话 state.json」：
    /// 写入量与其它会话数量无关，打开会话或一轮结束也不会触碰其它会话的任何文件。
    /// 锁顺序固定为 _saveGate → _gate：在 _saveGate 内再取最新记录，避免并发时旧快照覆盖新内容。
    /// </summary>
    private void PersistRecord(string sessionId)
    {
        lock (_saveGate)
        {
            SessionRecord record;
            lock (_gate)
            {
                if (_drafts.Contains(sessionId)) return;
                var index = _records.FindIndex(item => item.Id == sessionId);
                if (index < 0) return;
                record = _records[index];
            }

            _store.SaveMeta(record);
        }
    }

    private static bool Contains(string? value, string query) =>
        value is { Length: > 0 } && value.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeWorkspacePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var full = Path.GetFullPath(path);
            return Directory.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>后台投递只接受当前仍启用的模型；找不到时返回 null，沿用会话原模型。</summary>
    private string? NormalizeModelKey(string? modelKey)
    {
        if (string.IsNullOrWhiteSpace(modelKey)) return null;
        var key = modelKey.Trim();
        return _settings.ChatModels.Any(model => string.Equals(model.Key, key, StringComparison.Ordinal))
            ? key
            : null;
    }

    public async ValueTask DisposeAsync()
    {
        List<ChatSession> sessions;
        List<SessionRecord> draftRecords;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _idleTimer?.Dispose();
            sessions = [.. _open.Values];
            draftRecords = _records.Where(record => _drafts.Contains(record.Id)).ToList();
            _open.Clear();
            // 草稿记录不能进索引：清掉标记的同时把记录从内存表里移除
            if (_activeId is not null && _drafts.Contains(_activeId)) _activeId = null;
            _drafts.Clear();
            _records.RemoveAll(record => draftRecords.Any(draft => draft.Id == record.Id));
        }

        foreach (var session in sessions)
        {
            try
            {
                await session.StopAsync().ConfigureAwait(false);
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "dispose session failed id={Id}", session.Id);
            }
        }

        // 草稿没有写进磁盘：退出时把可能残留的目录一并清掉
        foreach (var record in draftRecords) _store.DeleteDraft(record.Id, record.WorkspacePath);
    }

    /// <summary>DI 容器在应用退出时只调用同步 Dispose；这里等待所有会话取消并落盘。</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
