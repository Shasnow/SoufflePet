// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;

namespace SoufflePet.Core.Chat;

/// <summary>草稿、附件、模型、插件 UI 与工作区切换。</summary>
public sealed partial class ChatSession
{
    public Task SetDraftAsync(string text)
    {
        lock (_gate) _draft = text;
        TouchActivity();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ChatAttachmentState>> AddAttachmentsAsync(IReadOnlyList<string> paths)
    {
        var failed = new List<string>();
        var added = 0;
        lock (_gate)
        {
            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                string full;
                try
                {
                    full = WorkspaceContext.Resolve(path, _workspacePath);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    failed.Add(Path.GetFileName(path));
                    continue;
                }

                var isDirectory = Directory.Exists(full);
                if (!isDirectory && !File.Exists(full))
                {
                    failed.Add(Path.GetFileName(full));
                    continue;
                }

                if (_attachments.Any(a => string.Equals(a.Path, full, StringComparison.OrdinalIgnoreCase))) continue;

                long? size = null;
                try
                {
                    if (!isDirectory) size = new FileInfo(full).Length;
                }
                catch (IOException)
                {
                    // 文件刚被移走：仍然允许添加，发送时模型自己会看到路径不存在
                }

                _attachments.Add(new AttachmentEntry(
                    NewMessageId("a"),
                    isDirectory ? Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) : Path.GetFileName(full),
                    full,
                    IsImagePath(full),
                    null,
                    size));
                added += 1;
            }

            if (failed.Count > 0) Logger.Warning("attachments rejected names={Names}", string.Join(",", failed));
            // 按「本批新增数」判断：草稿里已有附件时，整批被拒不能被静默吞掉
            if (added == 0 && failed.Count > 0)
                throw new ChatSessionException("invalid_argument", $"未能添加附件：{string.Join("、", failed)}");

            var state = SnapshotAttachmentsLocked();
            EmitLocked(new ChatOpAttachments(state));
            return Task.FromResult(state);
        }
    }

    /// <summary>粘贴的剪贴板图片：先留在内存，发送时才落盘成 PNG。</summary>
    public Task<ChatAttachmentState> AddPastedImageAsync(byte[] data, string fileName)
    {
        if (data.Length == 0) throw new ChatSessionException("invalid_argument", "剪贴板里没有图片");
        fileName = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? "粘贴图片.png" : fileName);
        if (Path.GetExtension(fileName).Length == 0) fileName += ".png";

        lock (_gate)
        {
            _attachments.Add(new AttachmentEntry(NewMessageId("a"), fileName, string.Empty, true, data, data.Length));
            var state = SnapshotAttachmentsLocked();
            EmitLocked(new ChatOpAttachments(state));
            return Task.FromResult(state[^1]);
        }
    }

    public Task<IReadOnlyList<ChatAttachmentState>> RemoveAttachmentAsync(string id)
    {
        lock (_gate)
        {
            _attachments.RemoveAll(a => string.Equals(a.Id, id, StringComparison.Ordinal));
            var state = SnapshotAttachmentsLocked();
            EmitLocked(new ChatOpAttachments(state));
            return Task.FromResult(state);
        }
    }

    public Task SelectModelAsync(string key)
    {
        lock (_gate)
        {
            if (_settings.ChatModels.All(model => model.Key != key))
                throw new ChatSessionException("not_found", "模型不存在或已被停用");
            _selectedModelKey = key;
            _settings.ChatModelKey = key;
            _settings.Save();
            EmitLocked(new ChatOpModels(SnapshotModelsLocked(), _selectedModelKey));
            EmitContextUsageLocked();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 仅切换本会话使用的模型（定时任务等后台投递使用），不改动全局默认模型；
    /// 模型已停用或不存在时保持原选择。
    /// </summary>
    internal void ApplyModelForBackgroundTurn(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        lock (_gate)
        {
            if (_settings.ChatModels.All(model => model.Key != key)) return;
            if (string.Equals(_selectedModelKey, key, StringComparison.Ordinal)) return;
            _selectedModelKey = key;
            EmitLocked(new ChatOpModels(SnapshotModelsLocked(), _selectedModelKey));
            EmitContextUsageLocked();
        }
    }

    /// <summary>设置页改了提供商/模型后，把新清单推给对话页；选中项失效时回落到默认模型。</summary>
    public void RefreshModels()
    {
        lock (_gate)
        {
            var models = SnapshotModelsLocked();
            if (models.All(model => model.Key != _selectedModelKey))
            {
                _selectedModelKey = models.Any(model => model.Key == _settings.ChatModelKey)
                    ? _settings.ChatModelKey
                    : null;
            }

            EmitLocked(new ChatOpModels(models, _selectedModelKey));
            EmitContextUsageLocked();
        }
    }

    /// <summary>
    /// 切换工作区：只有还没有消息的草稿会话可以选，目录必须存在；
    /// 只记录为该会话的逻辑工作目录，不改变进程 cwd，也不搬动已落盘的会话文件。
    /// </summary>
    public Task<ChatWorkspaceState?> SwitchWorkspaceAsync(string path)
    {
        var full = NormalizeDirectory(path);
        if (!string.IsNullOrWhiteSpace(path) && full is null)
            throw new ChatSessionException("invalid_argument", "工作区目录不存在");

        ChatWorkspaceState? workspace;
        lock (_gate)
        {
            if (_transcript.GetSummary().MessageCount > 0)
                throw new ChatSessionException("forbidden", "只有还没有消息的草稿会话可以切换工作区");

            _workspacePath = full;
            if (full is not null && !_settings.WorkspacePaths.Any(p =>
                    string.Equals(p, full, StringComparison.OrdinalIgnoreCase)))
                _settings.WorkspacePaths = [.. _settings.WorkspacePaths, full];
            _settings.ActiveWorkspacePath = full ?? string.Empty;
            _settings.Save();
            workspace = ToWorkspace(full);
            var workspaces = SnapshotWorkspacesLocked();
            EmitLocked(new ChatOpWorkspace(workspace, workspaces));
        }

        // 草稿还没有落盘内容：只把之后的写入指向新分组的会话目录
        if (_directoryResolver is not null)
        {
            var directory = _directoryResolver(full);
            _transcript.Repoint(directory);
            _state.Repoint(directory);
        }
        RaiseSummary();
        return Task.FromResult(workspace);
    }

    /// <summary>从工作区历史里移除一项；删的是当前工作区时回落到应用目录。</summary>
    public Task<IReadOnlyList<ChatWorkspaceState>> DeleteWorkspaceAsync(string path)
    {
        var full = NormalizeDirectory(path);
        IReadOnlyList<ChatWorkspaceState> workspaces;
        lock (_gate)
        {
            var key = full ?? path;
            _settings.WorkspacePaths = _settings.WorkspacePaths
                .Where(item => !string.Equals(item, key, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (full is not null)
            {
                var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in _settings.WorkspaceNames)
                {
                    if (string.Equals(entry.Key, full, StringComparison.OrdinalIgnoreCase)) continue;
                    names[entry.Key] = entry.Value;
                }

                _settings.WorkspaceNames = names;
            }

            var cleared = full is null
                ? string.Equals(_workspacePath, path, StringComparison.OrdinalIgnoreCase)
                : string.Equals(_workspacePath, full, StringComparison.OrdinalIgnoreCase);
            if (cleared)
            {
                _workspacePath = null;
                _settings.ActiveWorkspacePath = string.Empty;
            }

            _settings.Save();
            workspaces = SnapshotWorkspacesLocked();
            var active = ToWorkspace(_workspacePath);
            EmitLocked(new ChatOpWorkspace(active, workspaces));
        }

        // 工作区被移除后会话回到默认分组；已落盘的历史文件留在原分组，不搬动
        RaiseSummary();
        return Task.FromResult(workspaces);
    }

    /// <summary>重命名工作区：只改展示名称，磁盘目录与会话分组不变。</summary>
    public Task<IReadOnlyList<ChatWorkspaceState>> RenameWorkspaceAsync(string path, string? name)
    {
        var full = NormalizeDirectory(path);
        if (full is null) throw new ChatSessionException("invalid_argument", "工作区目录不存在");

        IReadOnlyList<ChatWorkspaceState> workspaces;
        lock (_gate)
        {
            var known = _settings.WorkspacePaths.Any(item =>
                            string.Equals(item, full, StringComparison.OrdinalIgnoreCase))
                        || string.Equals(_workspacePath, full, StringComparison.OrdinalIgnoreCase);
            if (!known) throw new ChatSessionException("invalid_argument", "工作区不在历史列表中");

            var label = (name ?? string.Empty).Trim();
            if (label.Length > WorkspaceNameLength) label = label[..WorkspaceNameLength];

            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in _settings.WorkspaceNames)
            {
                if (string.Equals(entry.Key, full, StringComparison.OrdinalIgnoreCase)) continue;
                names[entry.Key] = entry.Value;
            }

            if (label.Length > 0) names[full] = label;
            _settings.WorkspaceNames = names;
            _settings.Save();

            workspaces = SnapshotWorkspacesLocked();
            var active = ToWorkspace(_workspacePath);
            EmitLocked(new ChatOpWorkspace(active, workspaces));
        }

        return Task.FromResult(workspaces);
    }

    /// <summary>处理提问面板的提交/取消；其余导航动作由页面本地完成。</summary>
    public Task SubmitAskAsync(string requestId, string action, JsonElement payload)
    {
        UserQuestionRequest? request;
        lock (_gate)
        {
            if (_askRequest is null || !string.Equals(_ask?.RequestId, requestId, StringComparison.Ordinal))
                throw new ChatSessionException("not_found", "这次提问已经结束");
            request = _askRequest;
        }

        switch (action)
        {
            case "cancel":
                request.Cancel();
                break;
            case "submit":
                var answers = ParseAnswers(payload);
                if (answers.Count == 0)
                    throw new ChatSessionException("invalid_argument", "请先回答全部问题");
                request.Submit(answers);
                break;
        }

        return Task.CompletedTask;
    }

    /// <summary>提交一张插件 UI 卡片上的操作结果；uiId 必须对应本会话仍在等待的插件 UI。</summary>
    public Task SubmitPluginUiAsync(string uiId, string actionId, IReadOnlyDictionary<string, string>? values)
    {
        string? pluginId;
        lock (_gate)
        {
            if (!_pluginUiMessages.ContainsKey(uiId))
                throw new ChatSessionException("not_found", "这个插件界面已经结束");
            pluginId = _projection.Messages.FirstOrDefault(message =>
                message.PluginUi is { } state && string.Equals(state.UiId, uiId, StringComparison.Ordinal))
                ?.PluginUi?.PluginId;
        }

        if (string.IsNullOrWhiteSpace(actionId))
            throw new ChatSessionException("invalid_argument", "缺少 actionId");
        if (pluginId is null || !_pluginUi.Submit(uiId, pluginId, actionId, values))
            throw new ChatSessionException("not_found", "这个插件界面已经结束");
        return Task.CompletedTask;
    }

    /// <summary>关闭本会话一张仍等待操作的插件 UI 卡片（结果按取消处理）。</summary>
    public Task CancelPluginUiAsync(string uiId)
    {
        string? pluginId;
        lock (_gate)
        {
            if (!_pluginUiMessages.ContainsKey(uiId))
                throw new ChatSessionException("not_found", "这个插件界面已经结束");
            pluginId = _projection.Messages.FirstOrDefault(message =>
                message.PluginUi is { } state && string.Equals(state.UiId, uiId, StringComparison.Ordinal))
                ?.PluginUi?.PluginId;
        }

        if (pluginId is null || !_pluginUi.Cancel(uiId, pluginId))
            throw new ChatSessionException("not_found", "这个插件界面已经结束");
        return Task.CompletedTask;
    }

    public Task ExpandMessageAsync(string messageId, bool expanded)
    {
        lock (_gate)
        {
            var message = _projection.FindById(messageId);
            if (message is null) throw new ChatSessionException("not_found", "消息不存在");
            _projection.Patch(message, new ChatMessagePatch(Expanded: expanded));
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 等待当前轮次和排队中的系统对话全部结束（测试与子代理等待用）。
    /// 等待期间若又开了新一轮（例如用户直接给子会话发消息），会继续等到再次空闲。
    /// </summary>
    public async Task WaitForIdleAsync()
    {
        while (true)
        {
            Task idle;
            lock (_gate) idle = _idle?.Task ?? Task.CompletedTask;
            await idle.ConfigureAwait(false);
            if (!IsBusy) return;
        }
    }

    /// <summary>是否卡在需要用户处理的提问或插件 UI 上；子代理会话里的这类提示在父会话看不到，界面据此提醒。</summary>
    public bool IsWaitingForUser
    {
        get
        {
            lock (_gate) return _askRequest is not null || _pluginUiMessages.Count > 0;
        }
    }

    /// <summary>最近一条有正文的助手消息，供子代理等待结束后回传结论。</summary>
    public string? LastAssistantText
    {
        get
        {
            lock (_gate)
            {
                return _projection.Messages
                    .LastOrDefault(message => message.Kind == ChatMessageKinds.Assistant
                                              && !string.IsNullOrWhiteSpace(message.Text))
                    ?.Text;
            }
        }
    }

    /// <summary>
    /// 最后一轮提问的回答：最近一条用户消息之后、最后一条有正文的助手消息。
    /// 与 <see cref="LastAssistantText" /> 不同，它不会把上一轮的结论当成本轮的回答。
    /// </summary>
    public string? LastAnswerText
    {
        get
        {
            lock (_gate)
            {
                var lastUserIndex = -1;
                for (var index = _projection.Count - 1; index >= 0; index--)
                {
                    if (_projection.Messages[index].Kind != ChatMessageKinds.User) continue;
                    lastUserIndex = index;
                    break;
                }

                for (var index = _projection.Count - 1; index > lastUserIndex; index--)
                {
                    var message = _projection.Messages[index];
                    if (message.Kind == ChatMessageKinds.Assistant && !string.IsNullOrWhiteSpace(message.Text))
                        return message.Text;
                }

                return null;
            }
        }
    }
}
