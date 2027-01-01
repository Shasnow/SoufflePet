// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Core.Services.Plugins;

/// <summary>
/// 一次插件 UI 请求：插件展示声明式界面并等待用户点击某个操作按钮；
/// 界面提交、关闭、对话停止或超时后结果为 null/操作结果。
/// </summary>
public sealed class PluginUiRequest
{
    private readonly TaskCompletionSource<PluginUiResult?> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _resolved;
    private int _resolutionRaised;

    public PluginUiRequest(
        string uiId,
        string pluginId,
        string? sessionId,
        string? callId,
        PluginUiView view)
    {
        UiId = uiId;
        PluginId = pluginId;
        SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        CallId = string.IsNullOrWhiteSpace(callId) ? null : callId;
        View = view;
    }

    public string UiId { get; }

    public string PluginId { get; }

    /// <summary>请求所属会话；非对话轮次内调用时为 null。</summary>
    public string? SessionId { get; }

    /// <summary>触发本次请求的工具调用 id；不在工具调用内时为 null。</summary>
    public string? CallId { get; }

    public PluginUiView View { get; }

    public Task<PluginUiResult?> Result => _completion.Task;

    public bool IsResolved => Volatile.Read(ref _resolved) != 0;

    /// <summary>确保一次请求只广播一次结束事件（提交与超时收尾可能同时触发）。</summary>
    internal bool TryBeginResolutionRaise() => Interlocked.Exchange(ref _resolutionRaised, 1) == 0;

    /// <summary>请求结束（提交或取消）时触发，界面据此移除插件 UI 卡片。</summary>
    public event Action? Resolved;

    public void Submit(PluginUiResult result) => Complete(result);

    public void Cancel() => Complete(null);

    private void Complete(PluginUiResult? result)
    {
        if (Interlocked.Exchange(ref _resolved, 1) != 0) return;

        _completion.TrySetResult(result);
        Resolved?.Invoke();
    }
}

/// <summary>注册在宿主界面插槽里的常驻插件 UI 项。</summary>
public sealed class PluginUiSlotEntry(
    string entryId,
    string pluginId,
    string slot,
    string id,
    PluginUiView view,
    Func<PluginUiResult, Task>? onAction,
    string? sessionId = null)
{
    /// <summary>宿主生成的唯一 id（pluginId:slot:id，会话级包含 sessionId），前端按它回传操作。</summary>
    public string EntryId { get; } = entryId;

    public string PluginId { get; } = pluginId;

    /// <summary>插槽名，例如 <see cref="PluginUiSlots.ComposerLeading" />。</summary>
    public string Slot { get; } = slot;

    /// <summary>插件内稳定的插槽项 id。</summary>
    public string Id { get; } = id;

    public PluginUiView View { get; } = view;

    /// <summary>会话级插槽所属的会话 id；全局插槽为 null。</summary>
    public string? SessionId { get; } = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;

    internal Func<PluginUiResult, Task>? OnAction { get; } = onAction;
}
