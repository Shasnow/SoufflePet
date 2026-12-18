// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Plugins.Approval;

/// <summary>
/// 内置审批插件：通过通用工具调用拦截器在工具执行前弹出插件自绘的确认卡片。
/// 审批模式与需要确认的工具列表来自插件配置（mode / tools）。
/// </summary>
public sealed class ApprovalPlugin : PluginBase, IToolInterceptor
{
    private const string AllowAction = "allow";
    private const string DenyAction = "deny";
    private const string SlotId = "mode-picker";
    private const string ModeManual = "manual";
    private const string ModeFull = "full";
    private const int DetailMaxLength = 2000;

    private static readonly string[] DefaultTools =
    [
        "pwsh",
        "send_platform_attachment",
        "scheduled_task",
        "mouse_click",
        "mouse_drag",
        "keyboard_press",
        "keyboard_hotkey",
        "keyboard_type",
        "browser_click",
        "browser_type",
        "browser_press_key",
    ];

    private string _mode = "manual";
    private IReadOnlyList<string> _tools = DefaultTools;

    protected override async Task OnInitializedAsync(CancellationToken cancellationToken)
    {
        var mode = PluginConfigReader.GetString(Context.Configuration, "mode", ModeManual).Trim().ToLowerInvariant();
        _mode = mode is ModeManual or ModeFull ? mode : ModeManual;
        _tools = ReadTools(Context.Configuration);
        Context.Logger.LogInformation(
            "审批系统已就绪，模式：{Mode}，监控工具：{Count} 个", _mode, _tools.Count);
        await Context.Ui.RegisterSlotAsync(
            PluginUiSlots.ComposerLeading,
            SlotId,
            BuildSlotView(),
            OnSlotActionAsync,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task OnSlotActionAsync(PluginUiResult result)
    {
        if (result.ActionId is not (ModeManual or ModeFull)) return;
        _mode = result.ActionId;
        await Context.SaveConfigurationAsync(
            JsonSerializer.SerializeToElement(new { mode = _mode, tools = _tools }),
            CancellationToken.None).ConfigureAwait(false);
        await Context.Ui.UpdateSlotAsync(
            PluginUiSlots.ComposerLeading,
            SlotId,
            BuildSlotView(),
            CancellationToken.None).ConfigureAwait(false);
    }

    private PluginUiView BuildSlotView()
    {
        var manual = _mode != ModeFull;
        return PluginUi.View(
            null,
            PluginUi.Popover(
                manual ? "手动审批" : "完全权限",
                manual ? "shield-check" : "shield-alert",
                PluginUi.Stack(0,
                    PluginUi.Text("审批模式", tone: "muted", weight: "semibold"),
                    PluginUi.MenuItem(
                        ModeManual,
                        "手动审批",
                        "执行受控工具前询问",
                        selected: manual,
                        icon: "shield-check"),
                    PluginUi.MenuItem(
                        ModeFull,
                        "完全权限",
                        "直接执行受控工具",
                        selected: !manual,
                        icon: "shield-alert"))),
            dismissible: false);
    }

    public async Task<object?> InvokeAsync(
        ToolCallInfo call,
        Func<CancellationToken, Task<object?>> next,
        CancellationToken cancellationToken)
    {
        if (_mode == ModeFull || !NeedsConfirmation(call)) return await next(cancellationToken).ConfigureAwait(false);

        var detail = FormatDetail(call);
        var view = PluginUi.View(
            "需要你的确认",
            PluginUi.Stack(8,
                PluginUi.Text($"模型请求执行工具「{call.ToolName}」", weight: "semibold"),
                PluginUi.Code(detail),
                PluginUi.Divider(),
                PluginUi.Row(8,
                    PluginUi.Button(AllowAction, "允许执行", "primary"),
                    PluginUi.Button(DenyAction, "拒绝", "danger"))),
            dismissible: true);

        var result = await Context.Ui.ShowAsync(view, cancellationToken).ConfigureAwait(false);
        if (result?.ActionId == AllowAction) return await next(cancellationToken).ConfigureAwait(false);

        return cancellationToken.IsCancellationRequested
            ? "操作已取消。"
            : $"用户未允许调用 {call.ToolName}，工具未执行。";
    }

    private bool NeedsConfirmation(ToolCallInfo call)
    {
        if (!_tools.Any(pattern => ToolMatches(pattern, call.ToolName))) return false;

        // 定时任务工具只有 get 是只读查看；create / update / delete 需要确认
        if (IsTool(call.ToolName, "scheduled_task")
            && TryGetAction(call.Arguments, out var action)
            && string.Equals(action, "get", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    /// <summary>工具名可能被宿主加上「插件id__」前缀（重名时），逐个去掉一层前缀后匹配。</summary>
    private static bool ToolMatches(string pattern, string toolName) =>
        ToolNameCandidates(toolName).Any(candidate => Matches(pattern, candidate));

    private static bool IsTool(string toolName, string expected) =>
        ToolNameCandidates(toolName).Any(candidate =>
            string.Equals(candidate, expected, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> ToolNameCandidates(string toolName)
    {
        yield return toolName;
        var rest = toolName;
        var separator = rest.IndexOf("__", StringComparison.Ordinal);
        while (separator >= 0)
        {
            rest = rest[(separator + 2)..];
            if (rest.Length == 0) yield break;
            yield return rest;
            separator = rest.IndexOf("__", StringComparison.Ordinal);
        }
    }

    private static bool TryGetAction(AIFunctionArguments arguments, out string action)
    {
        foreach (var (key, value) in arguments)
        {
            if (!string.Equals(key, "action", StringComparison.OrdinalIgnoreCase)) continue;
            action = value switch
            {
                string text => text.Trim(),
                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString()?.Trim() ?? string.Empty,
                null => string.Empty,
                _ => value.ToString()?.Trim() ?? string.Empty,
            };
            return true;
        }

        action = string.Empty;
        return false;
    }

    private static string FormatDetail(ToolCallInfo call)
    {
        string body;
        try
        {
            body = JsonSerializer.Serialize(
                call.Arguments.ToDictionary(pair => pair.Key, pair => pair.Value),
                new JsonSerializerOptions
                {
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                    WriteIndented = true,
                });
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException)
        {
            body = string.Join(", ", call.Arguments.Select(pair => $"{pair.Key}={pair.Value}"));
        }

        if (body.Length == 0) body = "（无参数）";
        if (body.Length > DetailMaxLength) body = body[..DetailMaxLength] + "…";
        return body;
    }

    private static IReadOnlyList<string> ReadTools(JsonElement? config)
    {
        if (config is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("tools", out var value))
            return DefaultTools;

        if (value.ValueKind == JsonValueKind.Array)
        {
            return
            [
                .. value.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty)
                    .SelectMany(SplitToolList)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
            ];
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return [.. SplitToolList(value.GetString() ?? string.Empty).Distinct(StringComparer.OrdinalIgnoreCase)];
        }

        return DefaultTools;
    }

    private static IEnumerable<string> SplitToolList(string value) =>
        value
            .Split(['\n', '\r', ',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => item.Length > 0);

    private static bool Matches(string pattern, string toolName)
    {
        var normalized = pattern.Trim();
        if (normalized.Length == 0) return false;
        if (!normalized.Contains('*', StringComparison.Ordinal))
            return string.Equals(normalized, toolName, StringComparison.OrdinalIgnoreCase);

        // 简单通配：按 * 分段，允许任意文本出现在段之间
        var regex = "^" + string.Join(".*", normalized.Split('*').Select(Regex.Escape)) + "$";
        return Regex.IsMatch(toolName, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
