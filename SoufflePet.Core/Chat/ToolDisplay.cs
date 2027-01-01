// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace SoufflePet.Core.Chat;

/// <summary>
/// 工具调用的展示标题：把工具名与参数 JSON 转成「运行命令 · npm test」「读取 · a.txt」这类文案。
/// 内置工具由这里的规则生成；插件工具可通过 <see cref="DisplayPropertyKey" /> 元数据提供模板
/// （例如 <c>翻译 · {text}</c>，参数可写成 <c>questions[0].question</c> 这样的路径）；MCP 工具使用服务端声明的 title。未知工具返回 null，
/// 由界面回退到「调用工具：名称」。
/// </summary>
public static class ToolDisplay
{
    /// <summary>自定义标题的元数据键（<c>AIFunction.AdditionalProperties</c>）：值为模板字符串，<c>{参数名}</c> 会被替换。</summary>
    public const string DisplayPropertyKey = "display";

    /// <summary>标题里参数摘要的最大长度（字符）。</summary>
    private const int MaxSubjectLength = 60;

    /// <summary>
    /// 按工具对象与调用参数生成标题：插件自定义模板优先，其次内置规则，最后使用 MCP 服务端 title。
    /// 都没有时返回 null，由界面回退到「调用工具：名称」。
    /// </summary>
    public static string? Describe(AIFunction? function, string name, string? argumentsJson)
    {
        if (function is not null
            && function.AdditionalProperties.TryGetValue(DisplayPropertyKey, out var display)
            && display is string template
            && Expand(template, argumentsJson) is { Length: > 0 } custom)
            return custom;

        if (Describe(name, argumentsJson) is { } builtin) return builtin;

        if (function is McpClientTool { Title: { Length: > 0 } title }) return title.Trim();

        return null;
    }

    /// <summary>
    /// 按工具名与参数生成标题；工具不在规则表里、或参数无法解析出主体时返回 null。
    /// </summary>
    public static string? Describe(string? name, string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var root = Parse(argumentsJson);

        return name switch
        {
            "web_fetch" => Compose("抓取网页", ReadString(root, "url")),
            ToolNames.GetExpressions => "查看表情",
            ToolNames.SetExpression => ReadString(root, "name") is { Length: > 0 } expression
                ? Compose("切换表情", expression)
                : "恢复默认表情",
            ToolNames.ReadFile => ReadFileTitle(root),
            ToolNames.Pwsh => Compose("运行命令", ReadString(root, "command")),
            "list_windows" => "列出窗口",
            "take_screenshot" => Compose("截图", Clip(ReadString(root, "window")) ?? "当前显示器"),
            ToolNames.Remember => Compose("记住", ReadString(root, "key")),
            ToolNames.Forget => Compose("忘记", ReadString(root, "key")),
            ToolNames.ReadSkill => Compose("读取技能", ReadString(root, "name")),
            ToolNames.ListPlugins => "列出插件",
            ToolNames.SetPluginEnabled => Compose(
                ReadString(root, "enabled") == "false" ? "停用插件" : "启用插件",
                ReadString(root, "pluginId")),
            ToolNames.ReloadPlugins => "重新扫描插件",
            ToolNames.ListPlatformConversations => "列出平台会话",
            ToolNames.GetPlatformMessages => Compose("读取消息", ReadString(root, "conversation")),
            ToolNames.GetSessionHistory => Compose("读取会话", ReadString(root, "sessionId")),
            ToolNames.ListSessions => "列出会话",
            ToolNames.SendPlatformMessage => Compose("发送消息", ReadString(root, "conversation")),
            ToolNames.SendPlatformAttachment => Compose("发送文件",
                Clip(ReadString(root, "displayName")) ?? FileName(ReadString(root, "path"))),
            ToolNames.ShowFile => Compose("展示文件",
                Clip(ReadString(root, "displayName")) ?? FileName(ReadString(root, "path"))),
            ToolNames.WriteFile => Compose("写入", FileName(ReadString(root, "path"))),
            ToolNames.EditFile => Compose("编辑", FileName(ReadString(root, "path"))),
            ToolNames.Grep => Compose("搜索内容", ReadString(root, "pattern")),
            ToolNames.Glob => Compose("查找文件", ReadString(root, "pattern")),
            ToolNames.Subagent => Compose("子代理", ReadString(root, "description")),
            ToolNames.WaitAgent => Compose("等待子代理", ReadString(root, "agent")),
            ToolNames.SendMessage => Compose("给子代理发消息", ReadString(root, "agent")),
            ToolNames.ListScheduledTasks => "列出定时任务",
            "scheduled_task" => ScheduledTaskTitle(root),
            ToolNames.GetStatistics => Compose("查询统计", ReadString(root, "item")),
            _ => null,
        };
    }

    /// <summary>
    /// 展开插件提供的标题模板：<c>{参数路径}</c> 替换成调用参数里对应的字符串（点分对象属性、<c>[i]</c> 取数组元素，截断后）。
    /// 模板为空或展开后没有内容时返回 null。
    /// </summary>
    public static string? Expand(string? template, string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(template)) return null;

        var root = Parse(argumentsJson);
        var builder = new StringBuilder(template.Length);
        for (var i = 0; i < template.Length; i++)
        {
            if (template[i] != '{')
            {
                builder.Append(template[i]);
                continue;
            }

            var close = template.IndexOf('}', i + 1);
            if (close < 0)
            {
                builder.Append(template[i]);
                continue;
            }

            var key = template[(i + 1)..close];
            if (Clip(ReadPath(root, key)) is { } value) builder.Append(value);
            i = close;
        }

        var result = builder.ToString().Trim().TrimEnd('·', ' ', '\t');
        return result.Length == 0 ? null : result;
    }

    /// <summary>把动词与参数摘要拼成标题；摘要为空时只保留动词。</summary>
    private static string Compose(string verb, string? subject) =>
        Clip(subject) is { } value ? $"{verb} · {value}" : verb;

    /// <summary>
    /// scheduled_task 的标题：按 action 选动词，create 取任务名，get / update / delete 取任务 id；
    /// 列出由独立的 list_scheduled_tasks 规则负责。动作名是模型自由填写的参数、不受规则表覆盖，
    /// 因此即使参数为空或 action 未识别，也返回「定时任务」占位标题，
    /// 保证「每个内置工具都能生成标题」的约定成立。
    /// </summary>
    private static string ScheduledTaskTitle(JsonElement? root)
    {
        var action = ReadString(root, "action")?.Trim().ToLowerInvariant();
        return action switch
        {
            "get" => Compose("查看任务", ReadString(root, "id")),
            "create" => Compose("新建任务", ReadString(root, "name")),
            "update" => Compose("修改任务", ReadString(root, "id")),
            "delete" => Compose("删除任务", ReadString(root, "id")),
            _ => "定时任务",
        };
    }

    /// <summary>
    /// read_file 的标题：文件名后附上请求的行范围（<c>第 11–60 行</c>）。只在模型显式传了 offset / limit
    /// 时才加，整文件读取保持「读取 · a.txt」；只给 offset 时右界未知，写成「第 11 行起」。
    /// </summary>
    private static string? ReadFileTitle(JsonElement? root)
    {
        var name = FileName(ReadString(root, "path"));
        var offsetArg = ReadInt(root, "offset");
        var limitArg = ReadInt(root, "limit");
        if (offsetArg is null && limitArg is null) return Compose("读取", name);

        var (offset, limit) = ChatTools.NormalizeReadFileRange(
            offsetArg ?? 1, limitArg ?? ChatTools.ReadFileDefaultLines);
        var range = limitArg is null ? $"第 {offset} 行起" : $"第 {offset}–{offset + limit - 1} 行";
        return Compose("读取", name is null ? range : $"{name} · {range}");
    }

    /// <summary>把参数值压成单行、折叠连续空白并按需截断。</summary>
    private static string? Clip(string? text, int max = MaxSubjectLength)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var single = text.ReplaceLineEndings(" ").Trim();
        var builder = new StringBuilder(single.Length);
        var lastWasSpace = false;
        foreach (var ch in single)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace) builder.Append(' ');
                lastWasSpace = true;
                continue;
            }

            builder.Append(ch);
            lastWasSpace = false;
        }

        var value = builder.ToString();
        return value.Length <= max ? value : value[..max] + "…";
    }

    /// <summary>只取文件名：绝对路径在标题里没有信息量，也容易撑满一行。</summary>
    private static string? FileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        var value = path.Trim();
        if (value.StartsWith('@')) value = value[1..].Trim().Trim('"');
        var index = value.LastIndexOfAny(['\\', '/']);
        return Clip(index >= 0 ? value[(index + 1)..] : value);
    }

    /// <summary>按 <c>a.b[0].c</c> 这样的路径取值：点分对象属性，<c>[i]</c> 取数组元素；返回字符串化标量。</summary>
    private static string? ReadPath(JsonElement? root, string path)
    {
        if (root is not { } current) return null;

        var node = current;
        foreach (var rawSegment in path.Split('.'))
        {
            var segment = rawSegment.Trim();
            if (segment.Length == 0) return null;

            var bracket = segment.IndexOf('[');
            var name = bracket >= 0 ? segment[..bracket] : segment;
            if (name.Length > 0)
            {
                if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out node)) return null;
            }

            if (bracket < 0) continue;

            var close = segment.IndexOf(']', bracket + 1);
            if (close < 0
                || !int.TryParse(segment[(bracket + 1)..close], out var index)
                || index < 0
                || node.ValueKind != JsonValueKind.Array
                || index >= node.GetArrayLength())
                return null;

            node = node[index];
        }

        return node.ValueKind switch
        {
            JsonValueKind.String => node.GetString(),
            JsonValueKind.Number => node.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    private static JsonElement? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>读整数参数：数字或数字字符串都接受，其他（缺失、非数字、小数）返回 null。</summary>
    private static int? ReadInt(JsonElement? root, string property)
    {
        var text = ReadString(root, property)?.Trim();
        return int.TryParse(text, out var value) ? value : null;
    }

    private static string? ReadString(JsonElement? root, string property)
    {
        if (root is not { ValueKind: JsonValueKind.Object } element
            || !element.TryGetProperty(property, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }
}