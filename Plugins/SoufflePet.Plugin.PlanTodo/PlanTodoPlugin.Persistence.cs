// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Plugins.PlanTodo;

/// <summary>按会话保存计划模式与任务清单，并维护输入卡上方的状态面板。</summary>
public sealed partial class PlanTodoPlugin
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private string? SessionsDirectory => string.IsNullOrWhiteSpace(Context.DataDirectory)
        ? null
        : Path.Combine(Context.DataDirectory, "sessions");

    private async Task RestoreStatesAsync(CancellationToken cancellationToken)
    {
        var directory = SessionsDirectory;
        if (directory is null || !Directory.Exists(directory)) return;

        var restored = new List<string>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await using var stream = File.OpenRead(path);
                    var persisted = await JsonSerializer.DeserializeAsync<PersistedState>(stream, JsonOptions, cancellationToken)
                        .ConfigureAwait(false);
                    if (persisted is null || string.IsNullOrWhiteSpace(persisted.SessionId)) continue;

                    var sessionId = persisted.SessionId.Trim();
                    var todos = NormalizeSavedTodos(persisted.Todos);
                    if (!persisted.PlanMode && todos.Count == 0) continue;

                    lock (_gate)
                    {
                        _states[sessionId] = new SessionState { PlanMode = persisted.PlanMode, Todos = todos };
                    }

                    restored.Add(sessionId);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    Context.Logger.LogWarning(ex, "读取计划/任务状态失败：{Path}", path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Context.Logger.LogWarning(ex, "枚举计划/任务状态目录失败：{Directory}", directory);
        }

        foreach (var sessionId in restored)
            await RefreshSlotAsync(sessionId, cancellationToken).ConfigureAwait(false);
    }

    private static List<TodoEntry> NormalizeSavedTodos(IEnumerable<TodoEntry>? source)
    {
        var result = new List<TodoEntry>();
        foreach (var item in source ?? [])
        {
            if (item is null) continue;
            var content = (item.Content ?? string.Empty).Trim();
            if (content.Length == 0) continue;
            if (content.Length > MaxTodoLength) content = content[..MaxTodoLength];
            result.Add(new TodoEntry { Content = content, Status = NormalizeStatus(item.Status) ?? StatusPending });
            if (result.Count >= MaxTodos) break;
        }

        return result;
    }

    /// <summary>把某会话的最新状态写入磁盘；状态为空（非计划模式且无任务）时删除文件。</summary>
    private async Task SaveAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (_disposed) return;

        var directory = SessionsDirectory;
        if (directory is null) return;

        await _persistGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            PersistedState? snapshot;
            lock (_gate)
            {
                if (_states.TryGetValue(sessionId, out var state) && (state.PlanMode || state.Todos.Count > 0))
                {
                    snapshot = new PersistedState
                    {
                        SessionId = sessionId,
                        PlanMode = state.PlanMode,
                        Todos = [.. state.Todos.Select(item => new TodoEntry { Content = item.Content, Status = item.Status })],
                    };
                }
                else
                {
                    snapshot = null;
                }
            }

            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId))).ToLowerInvariant();
            var path = Path.Combine(directory, hash + ".json");
            if (snapshot is null)
            {
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Context.Logger.LogWarning(ex, "删除计划/任务状态失败：{Path}", path);
                }

                return;
            }

            try
            {
                Directory.CreateDirectory(directory);
                var temp = path + ".tmp";
                await using (var stream = File.Create(temp))
                {
                    await JsonSerializer.SerializeAsync(stream, snapshot, JsonOptions, cancellationToken).ConfigureAwait(false);
                }

                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                Context.Logger.LogWarning(ex, "写入计划/任务状态失败：{Path}", path);
            }
        }
        finally
        {
            _persistGate.Release();
        }
    }

    private async Task RefreshSlotAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (_disposed) return;

        PluginUiView? view;
        lock (_gate)
        {
            view = _states.TryGetValue(sessionId, out var state) ? BuildSlotView(state) : null;
        }

        try
        {
            if (view is null)
            {
                await Context.Ui.UnregisterSessionSlotAsync(
                    sessionId, PluginUiSlots.ComposerPanel, SlotId, cancellationToken).ConfigureAwait(false);
                return;
            }

            await Context.Ui.RegisterSessionSlotAsync(
                sessionId,
                PluginUiSlots.ComposerPanel,
                SlotId,
                view,
                result => OnSlotActionAsync(sessionId, result),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消只影响这次界面刷新，不影响已保存的状态
        }
        catch (Exception ex)
        {
            Context.Logger.LogWarning(ex, "刷新计划/任务面板失败");
        }
    }

    private static PluginUiView? BuildSlotView(SessionState state)
    {
        if (!state.PlanMode && state.Todos.Count == 0) return null;

        var children = new List<PluginUiNode>();
        if (state.PlanMode)
        {
            children.Add(PluginUi.Row(
                8,
                PluginUi.Text(state.AwaitingApproval ? "计划模式 · 等待批准" : "计划模式", weight: "semibold"),
                PluginUi.Button(ExitPlanAction, "退出计划模式")));
        }

        if (state.Todos.Count > 0)
        {
            var done = state.Todos.Count(item => item.Status == StatusCompleted);
            if (children.Count > 0) children.Add(PluginUi.Divider());
            children.Add(PluginUi.Row(
                8,
                PluginUi.Text($"任务进度 {done}/{state.Todos.Count}", tone: "muted", weight: "semibold"),
                PluginUi.Button(CloseTodosAction, "关闭")));
            foreach (var item in state.Todos)
            {
                var marker = item.Status switch
                {
                    StatusCompleted => "✓",
                    StatusInProgress => "▸",
                    _ => "○",
                };
                children.Add(PluginUi.Text(
                    $"{marker} {item.Content}",
                    tone: item.Status == StatusInProgress ? null : "muted",
                    weight: item.Status == StatusInProgress ? "semibold" : null));
            }
        }

        return new PluginUiView(null, null, PluginUi.Stack(6, [.. children]), Dismissible: false)
        {
            Slot = PluginUiSlots.ComposerPanel,
        };
    }

    private async Task OnSlotActionAsync(string sessionId, PluginUiResult result)
    {
        var changed = false;
        CancellationTokenSource? pendingApproval = null;
        lock (_gate)
        {
            if (_states.TryGetValue(sessionId, out var state))
            {
                if (string.Equals(result.ActionId, ExitPlanAction, StringComparison.Ordinal) && state.PlanMode)
                {
                    LeavePlanModeLocked(state);
                    changed = true;
                    pendingApproval = TakePendingApprovalLocked(sessionId);
                }
                else if (string.Equals(result.ActionId, CloseTodosAction, StringComparison.Ordinal)
                    && state.Todos.Count > 0)
                {
                    state.Todos = [];
                    changed = true;
                }
            }
        }

        if (!changed) return;
        CancelSafely(pendingApproval);
        await SaveAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        await RefreshSlotAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>退出计划模式时的共同状态变更。</summary>
    private static void LeavePlanModeLocked(SessionState state)
    {
        state.PlanMode = false;
        state.AwaitingApproval = false;
    }

    private CancellationTokenSource? TakePendingApprovalLocked(string sessionId)
    {
        if (_pendingApprovals.Remove(sessionId, out var cts)) return cts;
        return null;
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 审批请求已经自行结束，无需取消
        }
    }

    /// <summary>宿主删除会话时清理该会话的状态、待审批请求与持久化文件。</summary>
    public async Task OnSessionDeletedAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(sessionId)) return;

        CancellationTokenSource? pendingApproval;
        lock (_gate)
        {
            _states.Remove(sessionId);
            pendingApproval = TakePendingApprovalLocked(sessionId);
        }

        CancelSafely(pendingApproval);
        await Context.Ui.UnregisterSessionSlotAsync(
            sessionId, PluginUiSlots.ComposerPanel, SlotId, cancellationToken).ConfigureAwait(false);
        await DeleteStateFileAsync(sessionId, cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteStateFileAsync(string sessionId, CancellationToken cancellationToken)
    {
        var directory = SessionsDirectory;
        if (directory is null) return;

        await _persistGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId))).ToLowerInvariant();
            var path = Path.Combine(directory, hash + ".json");
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Context.Logger.LogWarning(ex, "删除会话的计划/任务状态失败 session={Session}", sessionId);
        }
        finally
        {
            _persistGate.Release();
        }
    }
}
