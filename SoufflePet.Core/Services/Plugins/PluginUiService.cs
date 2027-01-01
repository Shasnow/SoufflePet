// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Serilog;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Core.Services.Plugins;

/// <summary>
/// 通用插件 UI 服务：接收插件提交的声明式界面，路由到发起调用的会话，
/// 等待前端渲染并回传用户操作结果。宿主只校验节点结构并转发，不理解界面语义。
/// </summary>
public sealed class PluginUiService
{
    private static readonly ILogger Logger = Log.ForContext<PluginUiService>();

    // 与插件工具超时上限（PluginService 将 Manifest.TimeoutSeconds 夹到 1–3600 秒）对齐，
    // 否则声明 3600 秒的插件（如 ask-user）其 UI 会在 10 分钟时被提前取消。
    private static readonly TimeSpan UiTimeout = TimeSpan.FromMinutes(60);

    private const int MaxDepth = 12;
    private const int MaxNodes = 200;
    private const int MaxTextLength = 8000;
    private const int MaxImageLength = 200_000;
    private const int MaxOptions = 50;
    private const int MaxSlotTitleLength = 80;

    private static readonly HashSet<string> NodeTypes = new(StringComparer.Ordinal)
    {
        "stack", "row", "text", "code", "image", "divider", "input", "textarea", "select", "checkbox", "button", "popover",
    };

    private static readonly string[] AllowedImagePrefixes =
    [
        "data:image/svg+xml;base64,",
        "data:image/png;base64,",
        "data:image/jpeg;base64,",
        "data:image/webp;base64,",
        "data:image/gif;base64,",
    ];

    private static readonly HashSet<string> SlotNames = new(StringComparer.Ordinal)
    {
        PluginUiSlots.ComposerLeading,
        PluginUiSlots.SidebarPage,
        PluginUiSlots.ComposerPanel,
    };

    /// <summary>允许按会话注册常驻项的插槽。</summary>
    private static readonly HashSet<string> SessionSlotNames = new(StringComparer.Ordinal)
    {
        PluginUiSlots.ComposerLeading,
        PluginUiSlots.ComposerPanel,
    };

    private readonly Lock _sync = new();
    private readonly Dictionary<string, PluginUiRequest> _pending = new(StringComparer.Ordinal);
    private readonly List<PluginUiSlotEntry> _slots = [];

    /// <summary>插件发起 UI 请求；可能在后台线程触发，界面需切回 UI 线程刷新。</summary>
    public event Action<PluginUiRequest>? UiRequested;

    /// <summary>UI 请求结束（提交/关闭/取消）时触发。</summary>
    public event Action<PluginUiRequest>? UiResolved;

    /// <summary>插槽插件 UI 注册、更新、注销时触发；界面据此刷新常驻插件 UI。</summary>
    public event Action? SlotsChanged;

    /// <summary>当前已注册的插槽插件 UI 快照（按注册顺序）。</summary>
    public IReadOnlyList<PluginUiSlotEntry> Slots
    {
        get { lock (_sync) return [.. _slots]; }
    }

    /// <summary>当前进行中的 UI 请求快照（按发起顺序）。</summary>
    public IReadOnlyList<PluginUiRequest> Pending
    {
        get { lock (_sync) return [.. _pending.Values]; }
    }

    /// <summary>
    /// 为当前工具调用展示插件界面并等待用户操作。
    /// 不在对话会话上下文内、界面没有订阅者、视图非法、用户关闭或取消时返回 null。
    /// </summary>
    public async Task<PluginUiResult?> ShowAsync(
        string pluginId,
        PluginUiView view,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return null;
        var sessionId = ToolInvocationContext.CurrentSessionId;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            Logger.Debug("plugin UI ignored: not inside a session plugin={Plugin}", pluginId);
            return null;
        }

        if (!TryValidate(view, out var error))
        {
            Logger.Warning("plugin UI rejected plugin={Plugin}: {Error}", pluginId, error);
            return null;
        }

        var request = new PluginUiRequest(
            $"ui-{Guid.NewGuid():N}",
            pluginId,
            sessionId,
            ToolInvocationContext.CurrentCallId,
            view);

        lock (_sync) _pending[request.UiId] = request;

        try
        {
            var handler = UiRequested;
            if (handler is null)
            {
                request.Cancel();
                return null;
            }

            try
            {
                handler(request);
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "plugin UI request handler failed plugin={Plugin}", pluginId);
                request.Cancel();
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(UiTimeout);
            using var registration = timeoutCts.Token.Register(request.Cancel);
            return await request.Result.ConfigureAwait(false);
        }
        finally
        {
            lock (_sync) _pending.Remove(request.UiId);
            if (request.IsResolved) RaiseResolved(request);
        }
    }

    /// <summary>
    /// 提交一次插件 UI 操作。仅接受仍在等待中的请求；返回 false 表示界面已结束或参数无效。
    /// </summary>
    public bool Submit(
        string uiId,
        string pluginId,
        string actionId,
        IReadOnlyDictionary<string, string>? values)
    {
        if (string.IsNullOrWhiteSpace(uiId) || string.IsNullOrWhiteSpace(actionId)) return false;

        PluginUiRequest? request;
        lock (_sync)
        {
            if (!_pending.TryGetValue(uiId, out request)) return false;
            if (!string.Equals(request.PluginId, pluginId, StringComparison.OrdinalIgnoreCase)) return false;
        }
        if (request.IsResolved) return false;

        var result = new PluginUiResult(actionId, values ?? new Dictionary<string, string>());
        request.Submit(result);
        RaiseResolved(request);
        return true;
    }

    /// <summary>关闭/取消一次仍在等待中的插件 UI；返回 false 表示界面已结束或归属不匹配。</summary>
    public bool Cancel(string uiId, string pluginId)
    {
        if (string.IsNullOrWhiteSpace(uiId)) return false;

        PluginUiRequest? request;
        lock (_sync)
        {
            if (!_pending.TryGetValue(uiId, out request)) return false;
            if (!string.Equals(request.PluginId, pluginId, StringComparison.OrdinalIgnoreCase)) return false;
        }

        request.Cancel();
        RaiseResolved(request);
        return true;
    }

    /// <summary>在宿主插槽注册（或覆盖）一个常驻插件 UI；composer.panel 必须使用会话级注册。</summary>
    public void RegisterSlot(
        string pluginId,
        string slot,
        string id,
        PluginUiView view,
        Func<PluginUiResult, Task>? onAction)
    {
        if (!SlotNames.Contains(slot) || string.IsNullOrWhiteSpace(id) || slot == PluginUiSlots.ComposerPanel)
        {
            Logger.Warning("plugin slot UI rejected plugin={Plugin} slot={Slot} id={Id}", pluginId, slot, id);
            return;
        }

        if (!TryValidateSlotView(slot, view, out var error))
        {
            Logger.Warning("plugin slot UI rejected plugin={Plugin} slot={Slot}: {Error}", pluginId, slot, error);
            return;
        }

        var entryId = $"{pluginId}:{slot}:{id}";
        var entry = new PluginUiSlotEntry(entryId, pluginId, slot, id, view, onAction);
        ReplaceSlot(entry);
    }

    /// <summary>注册（或覆盖）一个只属于某个会话的常驻插件 UI（支持 composer.panel 与 composer.leading）。</summary>
    public void RegisterSessionSlot(
        string pluginId,
        string sessionId,
        string slot,
        string id,
        PluginUiView view,
        Func<PluginUiResult, Task>? onAction)
    {
        if (!SessionSlotNames.Contains(slot) || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(sessionId))
        {
            Logger.Warning("plugin session slot UI rejected plugin={Plugin} slot={Slot} id={Id} session={Session}",
                pluginId, slot, id, sessionId);
            return;
        }

        if (!TryValidateSlotView(slot, view, out var error))
        {
            Logger.Warning("plugin slot UI rejected plugin={Plugin} slot={Slot}: {Error}", pluginId, slot, error);
            return;
        }

        var entryId = SessionEntryId(pluginId, slot, sessionId, id);
        ReplaceSlot(new PluginUiSlotEntry(entryId, pluginId, slot, id, view, onAction, sessionId));
    }

    /// <summary>更新插槽项视图，保留已注册的操作回调。</summary>
    public bool UpdateSlot(string pluginId, string slot, string id, PluginUiView view)
    {
        if (!SlotNames.Contains(slot) || string.IsNullOrWhiteSpace(id) || slot == PluginUiSlots.ComposerPanel)
            return false;

        return UpdateEntry($"{pluginId}:{slot}:{id}", pluginId, slot, view);
    }

    /// <summary>更新会话级插槽项视图，保留已注册的操作回调。</summary>
    public bool UpdateSessionSlot(string pluginId, string sessionId, string slot, string id, PluginUiView view)
    {
        if (!SessionSlotNames.Contains(slot) || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(sessionId))
            return false;

        return UpdateEntry(SessionEntryId(pluginId, slot, sessionId, id), pluginId, slot, view);
    }

    private bool UpdateEntry(string entryId, string pluginId, string slot, PluginUiView view)
    {
        if (!TryValidateSlotView(slot, view, out var error))
        {
            Logger.Warning("plugin slot UI update rejected plugin={Plugin} slot={Slot}: {Error}", pluginId, slot, error);
            return false;
        }

        lock (_sync)
        {
            var index = _slots.FindIndex(item => string.Equals(item.EntryId, entryId, StringComparison.Ordinal));
            if (index < 0) return false;
            var old = _slots[index];
            _slots[index] = new PluginUiSlotEntry(
                old.EntryId, old.PluginId, old.Slot, old.Id, view, old.OnAction, old.SessionId);
        }

        RaiseSlotsChanged();
        return true;
    }

    /// <summary>注销一个插槽项。</summary>
    public bool UnregisterSlot(string pluginId, string slot, string id)
    {
        if (slot == PluginUiSlots.ComposerPanel) return false;
        return RemoveEntry($"{pluginId}:{slot}:{id}");
    }

    /// <summary>注销一个会话级插槽项。</summary>
    public bool UnregisterSessionSlot(string pluginId, string sessionId, string slot, string id)
    {
        if (!SessionSlotNames.Contains(slot) || string.IsNullOrWhiteSpace(sessionId)) return false;
        return RemoveEntry(SessionEntryId(pluginId, slot, sessionId, id));
    }

    private void ReplaceSlot(PluginUiSlotEntry entry)
    {
        lock (_sync)
        {
            var index = _slots.FindIndex(item => string.Equals(item.EntryId, entry.EntryId, StringComparison.Ordinal));
            if (index >= 0) _slots[index] = entry;
            else _slots.Add(entry);
        }

        RaiseSlotsChanged();
    }

    private bool RemoveEntry(string entryId)
    {
        lock (_sync)
        {
            var removed = _slots.RemoveAll(item => string.Equals(item.EntryId, entryId, StringComparison.Ordinal)) > 0;
            if (!removed) return false;
        }

        RaiseSlotsChanged();
        return true;
    }

    private static string SessionEntryId(string pluginId, string slot, string sessionId, string id) =>
        $"{pluginId}:{slot}:session:{sessionId}:{id}";

    /// <summary>移除某个插件的全部插槽项（插件停用/卸载/加载失败时调用）。</summary>
    public void UnregisterPlugin(string pluginId)
    {
        lock (_sync)
        {
            if (_slots.RemoveAll(item => string.Equals(item.PluginId, pluginId, StringComparison.OrdinalIgnoreCase)) == 0)
                return;
        }

        RaiseSlotsChanged();
    }

    /// <summary>移除某个已删除会话的全部会话级插槽项；全局插槽不受影响。</summary>
    public bool UnregisterSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;

        lock (_sync)
        {
            if (_slots.RemoveAll(item => string.Equals(item.SessionId, sessionId, StringComparison.Ordinal)) == 0)
                return false;
        }

        RaiseSlotsChanged();
        return true;
    }

    /// <summary>触发某个插槽项的操作回调；返回 false 表示插槽项不存在或回调失败。</summary>
    public async Task<bool> InvokeSlotActionAsync(
        string entryId,
        string actionId,
        IReadOnlyDictionary<string, string>? values)
    {
        if (string.IsNullOrWhiteSpace(entryId) || string.IsNullOrWhiteSpace(actionId)) return false;

        PluginUiSlotEntry? entry;
        lock (_sync)
        {
            entry = _slots.FirstOrDefault(item => string.Equals(item.EntryId, entryId, StringComparison.Ordinal));
        }

        if (entry?.OnAction is not { } handler) return false;

        try
        {
            await handler(new PluginUiResult(actionId, values ?? new Dictionary<string, string>()))
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "plugin slot action failed entry={EntryId} action={ActionId}", entryId, actionId);
            return false;
        }
    }

    private void RaiseSlotsChanged()
    {
        try
        {
            SlotsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "plugin slots changed handler failed");
        }
    }

    private void RaiseResolved(PluginUiRequest request)
    {
        if (!request.TryBeginResolutionRaise()) return;
        try
        {
            UiResolved?.Invoke(request);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "plugin UI resolved handler failed ui={UiId}", request.UiId);
        }
    }

    private static bool IsValidImageDataUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        foreach (var prefix in AllowedImagePrefixes)
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

            var payload = text[prefix.Length..];
            return payload.Length > 0
                && Convert.TryFromBase64String(payload, new byte[payload.Length], out _);
        }

        return false;
    }

    private static bool TryValidateSlotView(string slot, PluginUiView view, out string error)
    {
        if (!TryValidate(view, out error)) return false;

        if (slot == PluginUiSlots.SidebarPage)
        {
            if (string.IsNullOrWhiteSpace(view.Title))
            {
                error = "sidebar.page 插槽需要 title 作为导航文案";
                return false;
            }

            if (view.Title.Length > MaxSlotTitleLength)
            {
                error = "导航文案过长";
                return false;
            }
        }

        error = string.Empty;
        return true;
    }

    private static bool TryValidate(PluginUiView view, out string error)
    {
        if (view.Content is null)
        {
            error = "content 不能为空";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(view.Slot)
            && !string.Equals(view.Slot, PluginUiSlots.ComposerPanel, StringComparison.Ordinal))
        {
            error = $"不支持的界面插槽：{view.Slot}";
            return false;
        }

        var nodes = 0;
        return ValidateNode(view.Content, 0, ref nodes, out error);
    }

    private static bool ValidateNode(PluginUiNode node, int depth, ref int nodes, out string error)
    {
        if (depth > MaxDepth)
        {
            error = "节点嵌套过深";
            return false;
        }

        if (++nodes > MaxNodes)
        {
            error = "节点数量过多";
            return false;
        }

        if (!NodeTypes.Contains(node.Type))
        {
            error = $"不支持的节点类型：{node.Type}";
            return false;
        }

        var textLimit = node.Type == "image" ? MaxImageLength : MaxTextLength;
        if ((node.Text?.Length ?? 0) > textLimit)
        {
            error = node.Type == "image" ? "图片过大" : "文本过长";
            return false;
        }

        if (node.Type == "button" && string.IsNullOrWhiteSpace(node.ActionId))
        {
            error = "button 缺少 actionId";
            return false;
        }

        if (node.Type == "image" && !IsValidImageDataUrl(node.Text))
        {
            error = "image 需要 data:image/...;base64 内联图片";
            return false;
        }

        if (node.Options is { Count: > MaxOptions })
        {
            error = "选项数量过多";
            return false;
        }

        if (node.Children is { } children)
        {
            foreach (var child in children)
            {
                if (child is null)
                {
                    error = "子节点不能为空";
                    return false;
                }

                if (!ValidateNode(child, depth + 1, ref nodes, out error)) return false;
            }
        }

        error = string.Empty;
        return true;
    }
}
