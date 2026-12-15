// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;
using Microsoft.Extensions.AI;

namespace SoufflePet.Core.Services.Llm;

/// <summary>
/// 上下文分项的来源常量（与契约里的 <c>part.kind</c> 一一对应）：
/// 一次请求花掉的 token 按来源拆开，界面据此显示明细。
/// </summary>
public static class ContextPartKinds
{
    /// <summary>人设、子代理说明、消息平台、工作区路径等固定说明。</summary>
    public const string System = "system";

    /// <summary>工具定义（名称 + 说明 + 参数 schema）。</summary>
    public const string Tools = "tools";

    /// <summary>技能清单。</summary>
    public const string Skills = "skills";

    /// <summary>长期记忆与工作区的 AGENTS.md / SOUFFLE.md。</summary>
    public const string Memory = "memory";

    /// <summary>read_file 这类工具读回的文件正文。</summary>
    public const string Files = "files";

    /// <summary>其它工具调用与结果（命令输出、网页抓取等）。</summary>
    public const string Results = "results";

    /// <summary>用户与模型之间的对话轮（含思考内容与图片）。</summary>
    public const string Chat = "chat";

    /// <summary>服务端实测比本地估算多出来的部分（分词器差异、服务端注入等）。</summary>
    public const string Upstream = "upstream";
}

/// <summary>
/// 系统提示词的一个块：拼接起来就是完整的系统提示词。
/// 分块只为在组装点保留来源边界（人设 / 记忆 / 技能 / 工作区文件），
/// 顺序与拼接结果必须与原先拼单串时逐字节一致——前缀缓存依赖它。
/// </summary>
/// <param name="Kind">来源（<see cref="ContextPartKinds" />）。</param>
/// <param name="Name">块名（界面上的条目名，如 <c>AGENTS.md</c>）。</param>
/// <param name="Text">块正文，含原有的换行与空行。</param>
public sealed record PromptBlock(string Kind, string Name, string Text);

/// <summary>分项下的一条明细（工具名、文件名、轮次等）。</summary>
/// <param name="Name">条目名。</param>
/// <param name="Tag">可选分组标记（同前缀的工具聚合时给出前缀）。</param>
/// <param name="Tokens">估算或校准后的 token 数。</param>
/// <param name="Count">这一条合并了多少个同类项（聚合条目才有意义）。</param>
public sealed record PromptPartItem(string Name, string? Tag, int Tokens, int Count = 1);

/// <summary>一个来源分项：该来源的总 token 与 Top-N 明细。</summary>
public sealed record PromptPart(string Kind, int Tokens, IReadOnlyList<PromptPartItem> Items);

/// <summary>分项计量的输入：系统块、工具定义与将要发出的历史。</summary>
public sealed record PromptCompositionInput(
    IReadOnlyList<PromptBlock> SystemBlocks,
    IReadOnlyList<AITool> Tools,
    IReadOnlyList<ChatMessage> History);

/// <summary>分项计量的结果：各来源分项与它们的估算总量。</summary>
public sealed record PromptCompositionResult(IReadOnlyList<PromptPart> Parts, int Estimate);

/// <summary>
/// 把一次请求拆成按来源计量的分项（纯逻辑，便于单测）：
/// 系统块按块自带的来源归类，工具按名称聚合，历史按「文件 / 工具结果 / 对话轮」拆开。
/// 只做估算，真正的校准由 <see cref="Chat.ContextMeter" /> 用服务端实测值完成。
/// </summary>
public static class PromptComposition
{
    /// <summary>每个分项最多保留的明细条数，其余并成一条 <c>other</c>。</summary>
    private const int MaxItemsPerPart = 24;

    /// <summary>结果正文来自文件的工具：它们的结果算作 <see cref="ContextPartKinds.Files" />。</summary>
    private const string ReadFileTool = "read_file";

    /// <summary>分项的固定输出顺序：先系统侧、再对话与工具，界面按这个顺序展开。</summary>
    private static readonly string[] KindOrder =
    [
        ContextPartKinds.System,
        ContextPartKinds.Tools,
        ContextPartKinds.Skills,
        ContextPartKinds.Memory,
        ContextPartKinds.Chat,
        ContextPartKinds.Files,
        ContextPartKinds.Results,
        ContextPartKinds.Upstream,
    ];

    /// <summary>计量一次请求：返回各来源分项与估算总量。</summary>
    public static PromptCompositionResult Build(PromptCompositionInput input)
    {
        var builders = new Dictionary<string, PartBuilder>(StringComparer.Ordinal);

        foreach (var block in input.SystemBlocks)
        {
            if (block.Text.Length == 0) continue;
            Builder(builders, block.Kind).Add(block.Name, TokenEstimator.Estimate(block.Text));
        }

        AddTools(builders, input.Tools);
        AddHistory(builders, input.History);

        var parts = new List<PromptPart>(builders.Count);
        foreach (var kind in KindOrder)
        {
            if (!builders.TryGetValue(kind, out var builder)) continue;
            if (builder.ToPart(kind) is { } part) parts.Add(part);
        }

        return new PromptCompositionResult(parts, parts.Sum(part => part.Tokens));
    }

    /// <summary>工具定义：名称 + 说明 + 参数 schema；同一前缀（MCP 服务器 / 插件）的工具聚成一条。</summary>
    private static void AddTools(Dictionary<string, PartBuilder> builders, IReadOnlyList<AITool> tools)
    {
        if (tools.Count == 0) return;

        var builder = Builder(builders, ContextPartKinds.Tools);
        foreach (var tool in tools)
        {
            var tokens = TokenEstimator.Estimate(tool.Name) + TokenEstimator.Estimate(tool.Description);
            if (tool is AIFunction function && function.JsonSchema.ValueKind != JsonValueKind.Undefined)
                tokens += TokenEstimator.Estimate(function.JsonSchema.GetRawText());

            // 插件与 MCP 工具名形如「来源__工具名」：同一来源的几十个工具聚成一条，明细才看得下去
            if (ToolSource(tool.Name) is { } source) builder.Add(source, tokens, tag: source);
            else builder.Add(tool.Name, tokens);
        }
    }

    /// <summary>工具名里的来源前缀（<c>server__tool</c> 取 <c>server</c>）；没有前缀时返回 null。</summary>
    private static string? ToolSource(string name)
    {
        var separator = name.IndexOf("__", StringComparison.Ordinal);
        return separator > 0 ? name[..separator] : null;
    }

    /// <summary>
    /// 历史：文件读取结果归 <see cref="ContextPartKinds.Files" />（条目是文件路径），
    /// 其它工具调用与结果归 <see cref="ContextPartKinds.Results" />，正文与思考内容按用户轮归
    /// <see cref="ContextPartKinds.Chat" />。
    /// </summary>
    private static void AddHistory(Dictionary<string, PartBuilder> builders, IReadOnlyList<ChatMessage> history)
    {
        if (history.Count == 0) return;

        // 先扫一遍调用：结果消息只带 callId，文件名要回到调用参数里取
        var calls = new Dictionary<string, (string Tool, string? Path)>(StringComparer.Ordinal);
        foreach (var message in history)
        {
            foreach (var call in message.Contents.OfType<FunctionCallContent>())
                calls[call.CallId] = (call.Name, ReadPath(call));
        }

        var chat = Builder(builders, ContextPartKinds.Chat);
        var files = Builder(builders, ContextPartKinds.Files);
        var results = Builder(builders, ContextPartKinds.Results);

        var turn = 0;
        foreach (var message in history)
        {
            if (message.Role == ChatRole.User) turn++;
            var no = Math.Max(1, turn);

            // 正文与思考内容都随请求发出：思考内容每轮以 reasoning_content 重发，必须计入
            var text = TokenEstimator.MessageOverhead + TokenEstimator.Estimate(message.Text);
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextReasoningContent reasoning:
                        text += TokenEstimator.Estimate(reasoning.Text);
                        break;
                    case DataContent:
                    case UriContent:
                        text += TokenEstimator.MediaTokens;
                        break;
                    case FunctionCallContent call:
                        // 调用参数同样要发出去：读文件的调用算进 files（按路径），其余算进 results
                        var callTokens = TokenEstimator.Estimate(call.Name)
                                         + EstimateArguments(call.Arguments);
                        if (ReadPath(call) is { } callPath) files.Add(callPath, callTokens);
                        else results.Add(call.Name, callTokens);
                        break;
                    case FunctionResultContent result:
                        var tokens = TokenEstimator.Estimate(result.Result?.ToString());
                        if (calls.TryGetValue(result.CallId, out var called) && called.Path is { } path)
                            files.Add(path, tokens);
                        else
                            results.Add(called.Tool ?? "tool", tokens);
                        break;
                }
            }

            if (text > 0) chat.Add($"turn {no}", text);
        }
    }

    /// <summary>read_file 调用参数里的文件路径；参数不是路径时返回 null。</summary>
    private static string? ReadPath(FunctionCallContent call)
    {
        if (!string.Equals(call.Name, ReadFileTool, StringComparison.Ordinal)) return null;
        if (call.Arguments is not { } arguments) return null;
        if (!arguments.TryGetValue("path", out var value) || value is null) return null;

        return value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => value.ToString(),
        };
    }

    private static int EstimateArguments(IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0) return 0;

        var total = 0;
        foreach (var (key, value) in arguments)
            total += TokenEstimator.Estimate(key) + TokenEstimator.Estimate(value?.ToString());
        return total;
    }

    private static PartBuilder Builder(Dictionary<string, PartBuilder> builders, string kind)
    {
        if (!builders.TryGetValue(kind, out var builder)) builders[kind] = builder = new PartBuilder();
        return builder;
    }

    /// <summary>一个来源分项的累加器：同名条目合并，输出时按 token 降序。</summary>
    private sealed class PartBuilder
    {
        private readonly Dictionary<string, Item> _items = new(StringComparer.Ordinal);

        private sealed class Item
        {
            public int Tokens;
            public int Count;
            public string? Tag;
        }

        public void Add(string name, int tokens, string? tag = null)
        {
            if (!_items.TryGetValue(name, out var item)) _items[name] = item = new Item { Tag = tag };
            item.Tokens += tokens;
            item.Count++;
        }

        public PromptPart? ToPart(string kind)
        {
            if (_items.Count == 0) return null;

            var items = _items
                .Select(pair => new PromptPartItem(pair.Key, pair.Value.Tag, pair.Value.Tokens, pair.Value.Count))
                .OrderByDescending(item => item.Tokens)
                .ThenBy(item => item.Name, StringComparer.Ordinal)
                .ToList();

            // 明细只保留最大的若干条，其余并成一条 other（避免一个几百条的分项把界面撑爆）
            if (items.Count > MaxItemsPerPart)
            {
                var rest = items.Skip(MaxItemsPerPart).ToList();
                items =
                [
                    .. items.Take(MaxItemsPerPart),
                    new PromptPartItem("other", null, rest.Sum(item => item.Tokens), rest.Sum(item => item.Count)),
                ];
            }

            return new PromptPart(kind, items.Sum(item => item.Tokens), items);
        }
    }
}
