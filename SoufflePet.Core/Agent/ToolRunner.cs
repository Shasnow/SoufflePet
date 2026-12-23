// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Serilog;

namespace SoufflePet.Core.Agent;

/// <summary>
/// 单次工具调用的执行与结果规整：调用、异常/超时转文本、MCP 结果解析、媒体与文件引用提取，
/// 以及工具参数/结果的界面展示格式。不持有状态，供回合循环直接调用。
/// </summary>
internal static class ToolRunner
{
    private static readonly ILogger Logger = Log.ForContext(typeof(ToolRunner));

    /// <summary>工具参数/结果的序列化选项：保留中文原样，不转成 \\uXXXX。</summary>
    internal static readonly JsonSerializerOptions ToolJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<object?> InvokeAsync(
        FunctionCallContent call,
        IReadOnlyDictionary<string, AIFunction> functions,
        CancellationToken cancellationToken)
    {
        if (!functions.TryGetValue(call.Name, out var function))
        {
            Logger.Warning("Unknown tool {Tool}", call.Name);
            return $"未知工具：{call.Name}";
        }

        try
        {
            var arguments = call.Arguments is { } values ? new AIFunctionArguments(values) : new AIFunctionArguments();
            var result = await function.InvokeAsync(arguments, cancellationToken).ConfigureAwait(false);
            Logger.Debug("Tool {Tool} invoked", call.Name);
            return NormalizeToolResult(result);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 工具自身超时或内部取消：当作普通结果回给模型，不能连带取消本次 LLM 请求
            Logger.Warning("Tool {Tool} cancelled internally", call.Name);
            return $"工具 {call.Name} 执行超时或已中止。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "Tool {Tool} failed", call.Name);
            return $"工具执行失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 把工具结果规整成统一形态：单个内容块包装成集合；AIFunctionFactory 默认把返回值序列化成
    /// JsonElement，字符串先还原成纯文本；MCP 工具返回的 JsonElement（序列化的 CallToolResult）
    /// 解析成 AIContent 集合，其余类型原样返回。
    /// </summary>
    private static object? NormalizeToolResult(object? result) => result switch
    {
        null => null,
        AIContent content => new[] { content },
        IEnumerable<AIContent> contents => contents as IList<AIContent> ?? [.. contents],
        // 字符串不还原时，OpenAI 适配器按 JSON 原文写入 tool 消息，模型看到的是带引号、换行被转义的字符串
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
        JsonElement element => ResolveMcpJsonResult(element) ?? result,
        _ => result
    };

    /// <summary>解析 MCP 工具结果；不是 CallToolResult 结构时返回 null（调用方保持原样）。</summary>
    private static IReadOnlyList<AIContent>? ResolveMcpJsonResult(JsonElement element)
    {
        if (ConvertMcpResult(element) is not { } contents) return null;
        if (contents.Count > 0) return contents;

        // 结构匹配但没解析出可用内容（例如损坏的 base64）：给占位文本，绝不能把原始 JSON 塞进提示词
        return [new TextContent("工具返回的内容无法解析。")];
    }

    /// <summary>解析 MCP 工具结果：InvokeAsync 返回的是序列化的 CallToolResult。</summary>
    private static IReadOnlyList<AIContent>? ConvertMcpResult(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (!element.TryGetProperty("content", out var blocks) || blocks.ValueKind != JsonValueKind.Array) return null;

        var contents = new List<AIContent>(blocks.GetArrayLength());
        foreach (var block in blocks.EnumerateArray()) AppendMcpContent(block, contents);
        return contents;
    }

    private static void AppendMcpContent(JsonElement block, List<AIContent> contents)
    {
        if (block.ValueKind != JsonValueKind.Object) return;

        var type = GetString(block, "type");
        switch (type)
        {
            case "text":
                if (GetString(block, "text") is { } text) contents.Add(new TextContent(text));
                break;

            case "image":
            case "audio":
                if (DecodeBase64(GetString(block, "data")) is { } data)
                {
                    var mediaType = GetString(block, "mimeType")
                        ?? (type == "image" ? "image/png" : "audio/wav");
                    contents.Add(new DataContent(data, mediaType));
                }
                break;

            case "resource":
                if (block.TryGetProperty("resource", out var resource) && resource.ValueKind == JsonValueKind.Object)
                    AppendMcpResource(resource, contents);
                break;

            case "resource_link":
                var uri = GetString(block, "uri");
                var name = GetString(block, "name") ?? uri;
                if (name is not null) contents.Add(new TextContent($"资源链接：{name}（{uri}）"));
                break;
        }
    }

    /// <summary>内嵌资源：text 直接作为文本；blob 仅还原图片/音频，其余类型只提示链接，避免 base64 撑爆提示词。</summary>
    private static void AppendMcpResource(JsonElement resource, List<AIContent> contents)
    {
        if (GetString(resource, "text") is { } text)
        {
            contents.Add(new TextContent(text));
            return;
        }

        var mediaType = GetString(resource, "mimeType");
        var uri = GetString(resource, "uri");
        var blob = GetString(resource, "blob");

        if (blob is not null && mediaType is not null
            && (mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                || mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            && DecodeBase64(blob) is { } data)
        {
            contents.Add(new DataContent(data, mediaType));
            return;
        }

        if (uri is not null) contents.Add(new TextContent($"资源：{uri}（{mediaType ?? "未知类型"}，内容未展开）"));
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static byte[]? DecodeBase64(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64)) return null;

        try
        {
            return Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>把内容集合里的文本块拼成多行文本。</summary>
    public static string ExtractText(IEnumerable<AIContent> contents) =>
        string.Join("\n", contents.OfType<TextContent>()
            .Select(content => content.Text)
            .Where(line => !string.IsNullOrWhiteSpace(line)));

    /// <summary>工具参数序列化为界面可读的 JSON；无参数时返回空串。</summary>
    public static string FormatArguments(IDictionary<string, object?>? arguments) =>
        arguments is { Count: > 0 } ? JsonSerializer.Serialize(arguments, ToolJsonOptions) : string.Empty;

    /// <summary>工具结果转成界面展示文本（字符串原样返回，其余序列化为 JSON）。</summary>
    public static string FormatResult(object? result) => result switch
    {
        null => string.Empty,
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
        _ => JsonSerializer.Serialize(result, ToolJsonOptions)
    };

    /// <summary>
    /// 把本轮流式增量合并成一条助手消息：思考在前、正文居中、工具调用在最后。
    /// 正文与思考统一去首尾空白，与落盘 / 重建请求历史用的文本一致。
    /// </summary>
    public static ChatMessage BuildAssistantMessage(
        StringBuilder text,
        StringBuilder reasoning,
        List<FunctionCallContent> calls)
    {
        var thinking = reasoning.ToString().Trim();
        var body = text.ToString().Trim();
        var contents = new List<AIContent>(calls.Count + 2);
        if (thinking.Length > 0) contents.Add(new TextReasoningContent(thinking));
        // 有工具调用且没有正文时不再塞空 TextContent：落盘记录里也不会有独立正文行
        if (body.Length > 0 || calls.Count == 0) contents.Add(new TextContent(body));
        contents.AddRange(calls);
        return new ChatMessage(ChatRole.Assistant, contents);
    }
}
