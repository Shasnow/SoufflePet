// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.ComponentModel;
using System.Text;

namespace SoufflePet.Core.Services.Tools;

/// <summary>
/// 统计、表情/记忆/技能、插件管理与消息平台等查询与转发型工具。
/// </summary>
public sealed partial class ChatTools
{
    /// <summary>统计查询：不传 item 返回全部统计项，传名称/标识返回匹配的单项。</summary>
    private string GetStatistics(string? item = null)
    {
        var items = _statistics.Snapshot();
        if (string.IsNullOrWhiteSpace(item))
            return "桌宠统计信息：\n" + string.Join("\n", items.Select(x => $"- {x.Label}：{x.Value}"));

        var hit = items.FirstOrDefault(x =>
            x.Key.Contains(item, StringComparison.OrdinalIgnoreCase) ||
            x.Label.Contains(item, StringComparison.OrdinalIgnoreCase));
        return hit is null
            ? $"没有名为「{item}」的统计项，可查询：{string.Join("、", items.Select(x => x.Label))}。"
            : $"{hit.Label}：{hit.Value}";
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private string GetExpressions()
    {
        var names = _expressions.GetExpressionNames();
        var model = _settings.ActiveLive2DModel?.Name ?? "当前模型";
        var available = names.Count == 0
            ? $"当前模型 {model} 没有配置表情。"
            : $"当前模型 {model} 的可用表情：{string.Join("、", names)}。";
        var current = _expressions.GetCurrentExpression() is { Length: > 0 } name
            ? $"当前表情：「{name}」。"
            : "当前没有显示表情（默认状态）。";
        return available + current;
    }

    private Task<string> SetExpression(
        [Description("Expression name (from get_expressions); an empty string restores the default")]
        string? name)
        => _expressions.SetExpressionAsync(name);

    private string Remember(
        [Description("Memory key, a short word, e.g. 'nickname'")]
        string key,
        [Description("Memory content, one sentence")] string value)
        => _profile.Remember(key, value);

    private string Forget(
        [Description("Memory key to delete")] string key)
        => _profile.Forget(key);

    private string ReadSkill(
        [Description("Skill name")] string name)
    {
        if (_skills.DiscoverEnabled().FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) is not { } skill)
            return $"没有名为「{name}」的可用技能，请从系统提示词的技能清单中选择。";

        var content = _skills.ReadContent(skill);
        if (content.Length == 0) return $"技能「{skill.Name}」没有正文内容。";

        var builder = new StringBuilder($"技能「{skill.Name}」（{skill.Source}）：\n");
        return builder.Append(content).ToString();
    }

    /// <summary>列出全部已发现插件（数据取自插件服务，这里只负责转成可读文本）。</summary>
    private string ListPlugins()
    {
        var plugins = _plugins.Plugins;
        if (plugins.Count == 0) return "当前没有发现任何插件。";

        var builder = new StringBuilder($"共 {plugins.Count} 个插件：");
        foreach (var plugin in plugins)
        {
            var manifest = plugin.Manifest;
            builder.Append("\n- id=").Append(manifest.Id)
                .Append(" 名称「").Append(manifest.DisplayName).Append('」')
                .Append(" 版本=").Append(manifest.Version)
                .Append(" 来源=").Append(plugin.IsBuiltIn ? "内置" : "用户")
                .Append(" 启用=").Append(plugin.Enabled ? "是" : "否")
                .Append(" 运行=").Append(StateText(plugin.State));
            if (plugin.ToolNames.Count > 0)
                builder.Append(" 工具=").Append(string.Join('、', plugin.ToolNames));
            if (plugin.FailureCount > 0)
                builder.Append(" 失败次数=").Append(plugin.FailureCount);
            if (!string.IsNullOrWhiteSpace(plugin.Error))
                builder.Append(" 错误=").Append(plugin.Error);
        }
        return builder.ToString();
    }

    /// <summary>启用或停用插件：插件服务负责加载/卸载，这里校验 id 并转述结果。</summary>
    private async Task<string> SetPluginEnabled(
        [Description("Plugin id, from list_plugins")] string pluginId,
        [Description("Enable/disable")] bool enabled,
        CancellationToken cancellationToken = default)
    {
        var id = pluginId.Trim();
        if (id.Length == 0) return "请提供插件 id，可先用 list_plugins 查看。";

        if (_plugins.Plugins.FirstOrDefault(p => string.Equals(p.Manifest.Id, id, StringComparison.OrdinalIgnoreCase))
            is not { } plugin)
            return $"没有找到插件「{id}」，请先用 list_plugins 确认 id。";

        await _plugins.SetEnabledAsync(plugin.Manifest.Id, enabled, cancellationToken).ConfigureAwait(false);

        var updated = _plugins.Plugins.FirstOrDefault(
            p => string.Equals(p.Manifest.Id, plugin.Manifest.Id, StringComparison.OrdinalIgnoreCase));
        var name = updated?.Manifest.DisplayName ?? plugin.Manifest.DisplayName;

        if (enabled && updated?.State is PluginState.Failed)
            return $"插件「{name}」启用失败：{updated.Error ?? "未知原因"}";

        return enabled
            ? $"已启用插件「{name}」（{plugin.Manifest.Id}），其工具会从下一轮对话开始可用。"
            : $"已停用插件「{name}」（{plugin.Manifest.Id}），其工具已从下一轮对话移除。";
    }

    /// <summary>重新扫描插件目录：只发现新增/移除，不重载已加载插件。</summary>
    private string ReloadPlugins()
    {
        _plugins.Discover();
        var plugins = _plugins.Plugins;
        return $"已重新扫描插件目录：共发现 {plugins.Count} 个插件，其中 {plugins.Count(p => p.Enabled)} 个已启用。"
            + "已加载插件保持原状态；新增插件的工具会在下一轮对话加载。";
    }

    private static string StateText(PluginState state) => state switch
    {
        PluginState.Enabled => "已加载",
        PluginState.Loading => "加载中",
        PluginState.Failed => "加载失败",
        PluginState.Disabled => "已停用",
        _ => "未加载",
    };

    /// <summary>列出所有消息平台当前已知的会话（群聊 / 私聊）及其会话 id。</summary>
    private Task<string> ListPlatformConversations()
        => _platforms.ListConversationsAsync();

    /// <summary>
    /// 读取指定会话的最近消息。会话 id 取自平台消息的
    /// <c>&lt;platform_message conversation="…"&gt;</c> 属性（正文本身不带会话前缀），
    /// 不确定时先用 <c>list_platform_conversations</c> 查询。
    /// </summary>
    private Task<string> GetPlatformMessages(
        [Description("Message platform id, e.g. napcat")]
        string platform,
        [Description(PlatformPromptHints.ConversationParameter)]
        string conversation,
        [Description("Maximum number of recent messages to read, default 20")]
        int limit = 20)
        => _platforms.GetMessagesAsync(platform, conversation, limit);

    /// <summary>向指定会话发送消息；会话 id 取自 <c>&lt;platform_message conversation="…"&gt;</c> 属性。</summary>
    private Task<string> SendPlatformMessage(
        [Description("Message platform id, e.g. napcat")]
        string platform,
        [Description(PlatformPromptHints.ConversationParameter)]
        string conversation,
        [Description("Message content to send")]
        string message)
        => _platforms.SendMessageAsync(platform, conversation, message);

    /// <summary>向指定会话发送图片或文件。</summary>
    private async Task<string> SendPlatformAttachment(
        [Description("Message platform id, e.g. napcat")]
        string platform,
        [Description(PlatformPromptHints.ConversationParameter)]
        string conversation,
        [Description("Absolute path of the local file")]
        string path,
        [Description("Display file name")]
        string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveLocalFile(path, out var fullPath, out var info, out var error)) return error;

        return await _platforms
            .SendAttachmentAsync(platform, conversation, fullPath, displayName)
            .ConfigureAwait(false);
    }
}
