// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SoufflePet.Plugin.Sdk;

/// <summary>
/// 插件 UI 的声明式组件树节点：宿主按 <see cref="Type" /> 白名单渲染组件，只负责样式与把用户操作回传给插件。
/// 使用 <see cref="PluginUi" /> 提供的工厂方法构造，不需要手写 <see cref="Type" />。
/// </summary>
/// <param name="Type">组件类型：stack / row / text / code / image / divider / input / textarea / select / checkbox / button。</param>
/// <param name="Text">文本内容（text 正文、code 内容、checkbox 标签、button 文案）。</param>
/// <param name="Tone">语义色调：text 与 button 支持 default / muted / warning / danger / primary 中的适用值。</param>
/// <param name="Weight">文本字重：normal / semibold / bold。</param>
/// <param name="Field">表单字段名：input / textarea / select / checkbox 的值会按它回传。</param>
/// <param name="Value">表单初始值（input / textarea / select）。</param>
/// <param name="Placeholder">input / textarea 占位文本。</param>
/// <param name="Checked">checkbox 初始选中状态。</param>
/// <param name="Options">select 的可选项。</param>
/// <param name="ActionId">button 被点击时回传给插件的动作 id。</param>
/// <param name="Disabled">button 是否禁用。</param>
/// <param name="Gap">stack / row 子节点间距（像素，可选）。</param>
/// <param name="Children">stack / row / popover 的子节点。</param>
/// <param name="Description">button 的补充说明；设置后按菜单项样式渲染。</param>
/// <param name="Selected">button 是否处于选中态（选中时右侧显示勾选标记）。</param>
/// <param name="Icon">可选的图标名（如 shield-check / shield-alert / settings / sliders / lock / zap / check）；未知图标名忽略。</param>
public sealed record PluginUiNode(
    string Type,
    string? Text = null,
    string? Tone = null,
    string? Weight = null,
    string? Field = null,
    string? Value = null,
    string? Placeholder = null,
    bool? Checked = null,
    IReadOnlyList<string>? Options = null,
    string? ActionId = null,
    bool? Disabled = null,
    int? Gap = null,
    IReadOnlyList<PluginUiNode>? Children = null,
    string? Description = null,
    bool? Selected = null,
    string? Icon = null);

/// <summary>插件提交给宿主渲染的界面：标题、可选说明与组件树。</summary>
/// <param name="Title">卡片标题；null 时不显示标题栏文字。注册到 <see cref="PluginUiSlots.SidebarPage" /> 时作为左侧导航文案。</param>
/// <param name="Description">标题下的补充说明；null 时不显示。</param>
/// <param name="Content">主体组件树。</param>
/// <param name="Dismissible">是否允许用户关闭卡片（关闭或取消时 <see cref="IPluginUi.ShowAsync" /> 返回 null）。</param>
public sealed record PluginUiView(
    string? Title,
    string? Description,
    PluginUiNode Content,
    bool Dismissible = true)
{
    /// <summary>可选图标名（如 shield-check / shield-alert / settings / sliders / lock / zap / check / blocks）；目前用于左侧导航栏页面插槽。</summary>
    public string? Icon { get; init; }

    /// <summary>
    /// 可选宿主插槽：设置后界面按插槽位置渲染（如 <see cref="PluginUiSlots.ComposerPanel" /> 内联在输入卡上方），
    /// 不再插入消息流；null 时作为消息流卡片展示。
    /// </summary>
    public string? Slot { get; init; }
}

/// <summary>用户在插件 UI 上提交的操作结果：被点击按钮的动作 id 与当前表单字段值。</summary>
/// <param name="ActionId">被点击按钮的 <see cref="PluginUiNode.ActionId" />。</param>
/// <param name="Values">表单字段名到字符串值的映射（checkbox 为 "true" / "false"）。</param>
public sealed record PluginUiResult(string ActionId, IReadOnlyDictionary<string, string> Values);

/// <summary>
/// 插件 UI 能力：由宿主注入到 <see cref="PluginContext.Ui" />。
/// 插件展示自己的声明式界面并等待用户操作；界面不可用、用户关闭或对话被取消时返回 null。
/// 也可以把插件 UI 注册到宿主界面的固定插槽（例如输入框左下角操作区），在插槽中常驻并由操作回调更新。
/// </summary>
public interface IPluginUi
{
    /// <summary>展示一个插件界面并等待用户点击某个操作按钮；返回 null 表示关闭/取消/无界面。</summary>
    Task<PluginUiResult?> ShowAsync(PluginUiView view, CancellationToken cancellationToken = default);

    /// <summary>
    /// 在宿主界面的指定插槽注册（或覆盖）一个常驻插件 UI。同一插件同一 <paramref name="id" /> 会更新原插槽项；
    /// 用户触发操作时调用 <paramref name="onAction" />，回调内可调用 <see cref="UpdateSlotAsync" /> 刷新界面。
    /// 插件停用或卸载时宿主自动清理该插件的所有插槽项。
    /// </summary>
    /// <param name="slot">目标插槽，取值见 <see cref="PluginUiSlots" />。</param>
    /// <param name="id">插件内稳定的插槽项 id；用于后续更新与注销。</param>
    /// <param name="view">插槽界面：单个组件树，常用 popover 等节点。</param>
    /// <param name="onAction">用户点击按钮时的回调；宿主传入动作 id 与表单值。</param>
    Task RegisterSlotAsync(
        string slot,
        string id,
        PluginUiView view,
        Func<PluginUiResult, Task> onAction,
        CancellationToken cancellationToken = default);

    /// <summary>更新已注册插槽项的视图（保留原操作回调）；插槽项不存在时为无操作。</summary>
    Task UpdateSlotAsync(
        string slot,
        string id,
        PluginUiView view,
        CancellationToken cancellationToken = default);

    /// <summary>注销已注册的插槽项；不存在时为无操作。</summary>
    Task UnregisterSlotAsync(string slot, string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// 在宿主界面的指定插槽注册（或覆盖）一个只属于某个会话的常驻插件 UI。
    /// 支持会话作用域的插槽为 <see cref="PluginUiSlots.ComposerPanel" /> 与 <see cref="PluginUiSlots.ComposerLeading" />；
    /// 会话级 <see cref="PluginUiSlots.ComposerPanel" /> 会与一次性面板一起显示在该会话输入卡上方。
    /// </summary>
    Task RegisterSessionSlotAsync(
        string sessionId,
        string slot,
        string id,
        PluginUiView view,
        Func<PluginUiResult, Task> onAction,
        CancellationToken cancellationToken = default);

    /// <summary>更新已注册的会话级插槽项视图（保留原操作回调）；插槽项不存在时为无操作。</summary>
    Task UpdateSessionSlotAsync(
        string sessionId,
        string slot,
        string id,
        PluginUiView view,
        CancellationToken cancellationToken = default);

    /// <summary>注销已注册的会话级插槽项；不存在时为无操作。</summary>
    Task UnregisterSessionSlotAsync(
        string sessionId,
        string slot,
        string id,
        CancellationToken cancellationToken = default);
}

/// <summary>宿主界面中可供插件 UI 注册的插槽名称。</summary>
public static class PluginUiSlots
{
    /// <summary>对话输入框左下角操作区（附件按钮右侧）。</summary>
    public const string ComposerLeading = "composer.leading";

    /// <summary>左侧导航栏页面插槽：插槽项的 Title 作为导航文案、Icon 作为导航图标、Content 作为页面主体。</summary>
    public const string SidebarPage = "sidebar.page";

    /// <summary>
    /// 对话输入卡上方的请求面板插槽：设置在 <see cref="PluginUiView.Slot" /> 上，
    /// 由 <see cref="IPluginUi.ShowAsync" /> 发起的一次性界面内联在输入卡上方（原提问面板位置），不插入消息流。
    /// 也可以通过 <see cref="IPluginUi.RegisterSessionSlotAsync" /> 注册会话级常驻项，显示在输入卡上方。
    /// </summary>
    public const string ComposerPanel = "composer.panel";
}

/// <summary>构造 <see cref="PluginUiNode" /> 的便捷工厂，避免手写组件类型字符串。</summary>
public static class PluginUi
{
    public static PluginUiNode Stack(params PluginUiNode[] children) =>
        new("stack", Children: children);

    public static PluginUiNode Stack(int gap, params PluginUiNode[] children) =>
        new("stack", Gap: gap, Children: children);

    public static PluginUiNode Row(params PluginUiNode[] children) =>
        new("row", Children: children);

    public static PluginUiNode Row(int gap, params PluginUiNode[] children) =>
        new("row", Gap: gap, Children: children);

    public static PluginUiNode Text(string text, string? tone = null, string? weight = null) =>
        new("text", Text: text, Tone: tone, Weight: weight);

    public static PluginUiNode Code(string text) => new("code", Text: text);

    /// <summary>图片节点：<paramref name="dataUrl" /> 为 data:image/...;base64,... 形式的内联图片（SVG/PNG/JPEG/WebP/GIF），<paramref name="alt" /> 作为替代文本。</summary>
    public static PluginUiNode Image(string dataUrl, string? alt = null) =>
        new("image", Text: dataUrl, Description: alt);

    public static PluginUiNode Divider() => new("divider");

    public static PluginUiNode Button(string actionId, string label, string? tone = null, bool disabled = false) =>
        new("button", Text: label, ActionId: actionId, Tone: tone, Disabled: disabled ? true : null);

    /// <summary>菜单项样式的按钮：左侧可选图标，中间标题与说明，选中时右侧显示勾选标记。</summary>
    public static PluginUiNode MenuItem(
        string actionId,
        string label,
        string? description = null,
        bool selected = false,
        string? icon = null) =>
        new(
            "button",
            Text: label,
            ActionId: actionId,
            Description: description,
            Selected: selected,
            Icon: icon);

    /// <summary>弹出层节点：<paramref name="label" /> 是触发按钮文案，子节点在点击后弹出显示。</summary>
    public static PluginUiNode Popover(string label, params PluginUiNode[] children) =>
        new("popover", Text: label, Children: children);

    /// <summary>带图标的弹出层节点：<paramref name="icon" /> 是触发按钮图标名。</summary>
    public static PluginUiNode Popover(string label, string? icon, params PluginUiNode[] children) =>
        new("popover", Text: label, Icon: icon, Children: children);

    public static PluginUiNode Input(string field, string? placeholder = null, string? value = null) =>
        new("input", Field: field, Placeholder: placeholder, Value: value);

    public static PluginUiNode Textarea(string field, string? placeholder = null, string? value = null) =>
        new("textarea", Field: field, Placeholder: placeholder, Value: value);

    public static PluginUiNode Select(string field, IEnumerable<string> options, string? value = null) =>
        new("select", Field: field, Options: [.. options], Value: value);

    public static PluginUiNode Checkbox(string field, string label, bool isChecked = false) =>
        new("checkbox", Field: field, Text: label, Checked: isChecked);

    public static PluginUiView View(
        string? title,
        PluginUiNode content,
        string? description = null,
        bool dismissible = true) =>
        new(title, description, content, dismissible);

    /// <summary>页面视图：<paramref name="label" /> 作为左侧导航文案，<paramref name="icon" /> 作为导航图标，<paramref name="content" /> 作为页面主体。</summary>
    public static PluginUiView Page(
        string label,
        PluginUiNode content,
        string? icon = null,
        string? description = null) =>
        new(label, description, content, Dismissible: false) { Icon = icon };
}
