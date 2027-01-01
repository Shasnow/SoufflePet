// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.ClientModel;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using Serilog;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

#pragma warning disable SCME0001 // JsonPatch 目前仍是 OpenAI SDK 的实验性 API

namespace SoufflePet.Core.Agent;

/// <summary>
/// 一次回合的运行时循环：每轮请求前检查上下文守卫、组装系统提示词 + 工具 + 历史、
/// 流式消费模型响应、执行工具调用并把结果接回历史，产出 <see cref="LlmStreamEvent" />。
/// 不接触会话存储、界面投影或 ChatOp；会话只通过 <see cref="IChatSession" /> 回调守卫与计量。
/// </summary>
public sealed partial class AgentTurn(
    SouffleSettings settings,
    ToolsetBuilder toolsets,
    IPluginService plugins,
    SystemPromptBuilder prompts)
{
    private static readonly ILogger Logger = Log.ForContext<AgentTurn>();

    public async IAsyncEnumerable<LlmStreamEvent> RunAsync(
        ChatModelConfig model,
        IReadOnlyList<ChatMessage> history,
        IChatSession? session,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var chars = 0;
        var events = StreamCoreAsync(model, history, session, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                LlmStreamEvent current;
                try
                {
                    if (!await events.MoveNextAsync().ConfigureAwait(false)) break;
                    current = events.Current;
                }
                catch (OperationCanceledException)
                {
                    Logger.Debug("LLM request cancelled model={Model} chars={Length}", model.ModelId, chars);
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.Warning(ex, "LLM request failed model={Model}", model.ModelId);
                    throw;
                }

                if (current is LlmTextDelta delta) chars += delta.Text.Length;
                yield return current;
            }

            Logger.Debug("LLM reply finished model={Model} chars={Length}", model.ModelId, chars);
        }
        finally
        {
            await events.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 把系统提示词快照写进会话目录（<c>system-prompt.md</c>）供排查：
    /// 按该会话记录的哈希只在提示词变化时覆盖写；没有会话上下文时不落盘。
    /// </summary>
    private async Task SaveSystemPromptSnapshotAsync(
        IChatSession? session,
        string prompt,
        string hash,
        CancellationToken cancellationToken)
    {
        if (session?.PromptSnapshotDirectory is not { } directory) return;
        if (string.Equals(session.PromptSnapshotHash, hash, StringComparison.Ordinal)) return;

        var path = Path.Combine(directory, "system-prompt.md");
        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(path, prompt, cancellationToken).ConfigureAwait(false);
            session.PromptSnapshotHash = hash;
        }
        catch (Exception ex)
        {
            // 快照只是排查辅助，写失败不影响本轮对话
            Logger.Warning(ex, "write system prompt snapshot failed path={Path}", path);
        }
    }

    /// <summary>
    /// 组装一次对话请求的选项：只有模型显式勾选支持推理强度时才设置 <see cref="ChatOptions.Reasoning" />，
    /// 避免对不支持 <c>reasoning_effort</c> 的模型强制发送字段导致请求失败。
    /// </summary>
    /// <param name="appliedEffort">实际发送的推理强度；未发送时为 null。</param>
    internal static ChatOptions BuildChatOptions(
        ChatModelConfig model,
        IReadOnlyList<AITool> tools,
        string? configuredEffort,
        out string? appliedEffort)
    {
        var options = new ChatOptions
        {
            ModelId = model.ModelId,
            Tools = [.. tools]
        };
        if (!model.SupportsReasoning)
        {
            appliedEffort = null;
            return options;
        }

        appliedEffort = ReasoningEffortLevels.Normalize(configuredEffort);
        options.Reasoning = new ReasoningOptions { Effort = ReasoningEffortLevels.ToSdk(appliedEffort) };
        return options;
    }

    /// <summary>
    /// 文本生成（上下文压缩摘要 / 会话标题）：把完整对话历史原样发给模型，再追加一条指令；
    /// 不注入任何工具，也不跑工具循环。只转发文本增量与（可用时的）用量事件，调用方自行累积成结果。
    /// </summary>
    public async IAsyncEnumerable<LlmStreamEvent> SummarizeAsync(
        ChatModelConfig model,
        IReadOnlyList<ChatMessage> history,
        string instruction,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var endpoint = OpenAiEndpoint.BaseUrl(model.BaseUrl);
        var options = OpenAiTransport.CreateOptions(endpoint);
        var openAiClient = new ChatClient(
            model.ModelId,
            new ApiKeyCredential(OpenAiEndpoint.ApiKey(model.ApiKey)),
            options);
        using var chatClient = openAiClient.AsIChatClient();

        // 系统提示 + 原样历史 + 压缩指令：不在客户端做转录，模型直接读真实对话
        var messages = new List<ChatMessage>(history.Count + 2)
        {
            new(ChatRole.System, "你是对话处理助手。请阅读完整对话，严格按用户给出的指令输出所需内容（结构化摘要或简短标题），不要调用任何工具，也不要输出指令以外的内容。"),
        };
        messages.AddRange(history);
        messages.Add(new ChatMessage(ChatRole.User, instruction));
        var chatOptions = new ChatOptions { ModelId = model.ModelId };

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in chatClient
                           .GetStreamingResponseAsync(messages, chatOptions, cancellationToken)
                           .ConfigureAwait(false))
        {
            updates.Add(update);
            if (update.Text is not { Length: > 0 } text) continue;
            yield return new LlmTextDelta(text);
        }

        // 摘要请求同样计入会话用量与统计：只有服务端回报了 usage 才产出事件
        if (updates.Count > 0 && updates.ToChatResponse().Usage is { } summaryUsage)
        {
            yield return new LlmUsageEvent(
                summaryUsage.InputTokenCount ?? 0,
                summaryUsage.OutputTokenCount ?? 0,
                summaryUsage.CachedInputTokenCount ?? 0,
                summaryUsage.InputTokenCount ?? 0);
        }
    }

    private async IAsyncEnumerable<LlmStreamEvent> StreamCoreAsync(
        ChatModelConfig model,
        IReadOnlyList<ChatMessage> history,
        IChatSession? session,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var endpoint = OpenAiEndpoint.BaseUrl(model.BaseUrl);
        var options = OpenAiTransport.CreateOptions(endpoint);
        var openAiClient = new ChatClient(
            model.ModelId,
            new ApiKeyCredential(OpenAiEndpoint.ApiKey(model.ApiKey)),
            options);
        using var chatClient = openAiClient.AsIChatClient();

        // 系统提示词只作为本次请求的首条消息，不进入界面历史；全部系统块合并成一条。
        var messages = new List<ChatMessage>(history.Count + 3);
        var systemBlocks = prompts.BuildBlocks();
        var stringSystemPrompt = string.Concat(systemBlocks.Select(block => block.Text));
        var systemPromptHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stringSystemPrompt)));
        Logger.Debug("System prompt hash={Hash} chars={Length}",
            systemPromptHash[..16],
            stringSystemPrompt.Length);
        await SaveSystemPromptSnapshotAsync(session, stringSystemPrompt, systemPromptHash, cancellationToken)
            .ConfigureAwait(false);
        messages.Add(new ChatMessage(ChatRole.System, stringSystemPrompt));
        messages.AddRange(history);

        // 本地工具 + 插件工具 + MCP 工具：MCP 服务器在首次对话时连接，失败只记日志、不影响本地工具
        var tools = await toolsets.GetToolsAsync(cancellationToken).ConfigureAwait(false);
        var functions = new Dictionary<string, AIFunction>(StringComparer.Ordinal);
        foreach (var function in tools.OfType<AIFunction>()) functions.TryAdd(function.Name, function);

        // 发送前把请求摘要写入运行日志；完整内容另存 JSON（按会话隔离，见 Trace 分部）。
        LogRequest(endpoint, model, messages, tools);
        var chatOptions = BuildChatOptions(model, tools, settings.ChatReasoningEffort, out var reasoningEffort);
        var trace = new LlmTraceDocument
        {
            Timestamp = DateTimeOffset.Now,
            Endpoint = endpoint,
            Model = model.ModelId,
            ReasoningEffort = reasoningEffort
        };
        var tracePath = BuildTracePath(session);

        // 带工具调用时一轮回复会发出多次请求，每次都单独计费：逐轮累加，最后统一上报
        var inputTokens = 0L;
        var outputTokens = 0L;
        var cachedInputTokens = 0L;

        for (var round = 0;; round++)
        {
            // 工具循环会把工具结果接进请求，水位可能在中途越过窗口：
            // 每轮请求前问一次守卫，压缩后用它重建请求（系统提示词 + 摘要 + 最近原文）。
            if (round > 0 && session is not null
                && await session
                        .CompactIfNeededAsync(cancellationToken)
                        .ConfigureAwait(false)
                    is { } compactedHistory)
            {
                messages.Clear();
                messages.Add(new ChatMessage(ChatRole.System, stringSystemPrompt));
                messages.AddRange(compactedHistory);
                Logger.Warning("request rebuilt after mid-turn compaction round={Round} messages={Count}",
                    round, messages.Count);
            }

            // 分项计量：系统块 + 工具定义 + 历史（系统消息之后的部分）就是这一版请求的全部内容。
            if (session is not null)
            {
                var composed = PromptComposition.Build(
                    new PromptCompositionInput(systemBlocks, tools, [.. messages.Skip(1)]));
                session.OnPromptComposed(composed.Parts, composed.Estimate);
            }

            // OpenAI 适配器不会序列化 TextReasoningContent，这里把思考内容补成 reasoning_content
            AttachReasoning(messages);

            // 每轮请求先落盘：即使本次请求失败，也能看到实际发出去的内容
            var roundTrace = new LlmTraceRound { Round = round, Request = CaptureRequest(messages, tools) };
            trace.Rounds.Add(roundTrace);
            WriteTrace(tracePath, trace);

            // 文本增量即时产出，同时留存完整流以便汇总工具调用。
            // 插件响应钩子每轮重新开始，状态不跨轮；处理失败由管线原样放行。
            var pipeline = plugins.CreateResponsePipeline(model.ModelId);
            var updates = new List<ChatResponseUpdate>();
            // 上游可能把回复拆成大量碎片甚至空分片：这里自行合并成一条助手消息，
            // 正文只保留响应钩子输出的可见文本（DSML 等已在插件里剔除），思考原样保留。
            var replyText = new StringBuilder();
            var replyReasoning = new StringBuilder();
            await using (var enumerator = chatClient
                             .GetStreamingResponseAsync(messages, chatOptions, cancellationToken)
                             .GetAsyncEnumerator(cancellationToken))
            {
                while (true)
                {
                    ChatResponseUpdate update;
                    try
                    {
                        if (!await enumerator.MoveNextAsync().ConfigureAwait(false)) break;
                        update = enumerator.Current;
                    }
                    catch (ClientResultException ex)
                    {
                        throw new InvalidOperationException($"接口返回 {ex.Status}：{Truncate(ex.Message, 300)}", ex);
                    }

                    updates.Add(update);
                    // 思考内容与正文分开产出，界面上各自展示
                    foreach (var content in update.Contents)
                    {
                        if (content is TextReasoningContent { Text: { Length: > 0 } reasoning })
                        {
                            replyReasoning.Append(reasoning);
                            yield return new LlmReasoningDelta(reasoning);
                        }
                    }

                    if (update.Text is { Length: > 0 } text)
                    {
                        var visible = pipeline.Process(text);
                        if (visible.Length > 0)
                        {
                            replyText.Append(visible);
                            yield return new LlmTextDelta(visible);
                        }
                    }
                }
            }

            var tail = pipeline.Flush();
            if (tail.Length > 0)
            {
                replyText.Append(tail);
                yield return new LlmTextDelta(tail);
            }

            if (updates.Count == 0) break;

            var response = updates.ToChatResponse();
            roundTrace.Response = CaptureResponse(response);
            WriteTrace(tracePath, trace);

            if (response.Usage is { } usage)
            {
                inputTokens += usage.InputTokenCount ?? 0;
                outputTokens += usage.OutputTokenCount ?? 0;
                cachedInputTokens += usage.CachedInputTokenCount ?? 0;

                // 每完成一轮就产出一次累计用量：后续轮次可能被取消或抛错，届时已经花掉的 token 就再也报不出去了。
                Logger.Debug("LLM usage input={Input} output={Output} cached={Cached} hit={Hit:P0}",
                    inputTokens, outputTokens, cachedInputTokens,
                    inputTokens > 0 ? (double)cachedInputTokens / inputTokens : 0d);
                yield return new LlmUsageEvent(
                    inputTokens, outputTokens, cachedInputTokens, usage.InputTokenCount ?? 0);
            }

            var calls = response.Messages
                .SelectMany(message => message.Contents)
                .OfType<FunctionCallContent>()
                .ToList();

            if (calls.Count == 0) break;

            // 只追加一条合并后的助手消息：上游碎片与空消息不进历史，正文已过响应钩子
            var assistantMessage = ToolRunner.BuildAssistantMessage(replyText, replyReasoning, calls);

            // 达到最大轮次：新调用不再执行，但每次都要作为工具结果回给模型，
            // 由模型自行决定基于已有信息作答还是继续请求（继续请求同样只会拿到这条提示）。
            if (round >= settings.MaxToolRounds)
            {
                Logger.Warning("Tool calls exceeded {MaxRounds} rounds, reject further calls", settings.MaxToolRounds);

                messages.Add(assistantMessage);
                foreach (var call in calls)
                {
                    var arguments = ToolRunner.FormatArguments(call.Arguments);
                    var label = ToolDisplay.Describe(functions.GetValueOrDefault(call.Name), call.Name, arguments);
                    var limitText = $"未执行：本次对话已达到最大工具调用轮次（{settings.MaxToolRounds} 轮）。";

                    yield return new LlmToolCallStartedEvent(call.CallId, call.Name, arguments, label);
                    messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, limitText)]));
                    yield return new LlmToolCallEvent(call.CallId, call.Name, arguments, limitText, label);
                }

                continue;
            }

            // 把模型的工具调用消息与本地执行结果接回历史，再请求下一轮
            messages.Add(assistantMessage);
            foreach (var call in calls)
            {
                var arguments = ToolRunner.FormatArguments(call.Arguments);
                var label = ToolDisplay.Describe(functions.GetValueOrDefault(call.Name), call.Name, arguments);
                // 先通知界面「开始调用」，长耗时工具（MCP、命令执行）也能立刻看到反馈
                yield return new LlmToolCallStartedEvent(call.CallId, call.Name, arguments, label);

                object? result;
                IReadOnlyList<ChatFileDiffState>? toolDiffs;
                using (ToolInvocationContext.Enter(call.CallId))
                using (ToolInvocationContext.BeginDiffCapture())
                {
                    result = await ToolRunner.InvokeAsync(call, functions, cancellationToken).ConfigureAwait(false);
                    toolDiffs = ToolInvocationContext.TakeDiffs();
                }

                // 工具返回 AIContent 集合（截图、read_file 的图片/音频、MCP 返回的媒体等）：
                // 文本作为工具结果，媒体内容作为独立用户消息附加，让支持多模态的模型真正看到画面、听到声音。
                ChatToolRefState? reference = null;
                if (result is IEnumerable<AIContent> contents)
                {
                    var list = contents as IList<AIContent> ?? [.. contents];
                    var text = ToolRunner.ExtractText(list);
                    // 结果来自文件内容（read_file）时带上引用：会话只保存预览，展开时按引用重读
                    reference = ToolFileReference.Find(list);
                    var media = list.OfType<DataContent>().ToList();
                    if (media.Count > 0)
                    {
                        var summary = text.Length > 0 ? text : "工具返回了媒体内容。";
                        messages.Add(new ChatMessage(ChatRole.Tool,
                            [new FunctionResultContent(call.CallId, summary)]));
                        messages.Add(new ChatMessage(ChatRole.User, [.. media]));
                        yield return new LlmToolCallEvent(call.CallId, call.Name, arguments, summary, label, reference, toolDiffs);
                        continue;
                    }

                    // 纯文本内容集合：拼成字符串回传，避免被序列化成 JSON
                    if (text.Length > 0) result = text;
                }

                messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, result)]));
                yield return new LlmToolCallEvent(call.CallId, call.Name, arguments, ToolRunner.FormatResult(result),
                    label, reference, toolDiffs);
            }
        }
    }

    /// <summary>
    /// 把助手消息里的思考内容补回请求体：OpenAI 适配器序列化时会忽略 TextReasoningContent，
    /// 而 DeepSeek 等推理模型要求工具循环中回传 reasoning_content。
    /// </summary>
    private static void AttachReasoning(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message.Role != ChatRole.Assistant) continue;

            var reasoning = string.Concat(message.Contents
                .OfType<TextReasoningContent>()
                .Select(content => content.Text));
            if (reasoning.Length == 0) continue;

            var calls = message.Contents.OfType<FunctionCallContent>().ToList();
            AssistantChatMessage raw;
            if (calls.Count > 0)
            {
                raw = new AssistantChatMessage(calls.Select(call =>
                {
                    var arguments = ToolRunner.FormatArguments(call.Arguments);
                    return ChatToolCall.CreateFunctionToolCall(
                        call.CallId,
                        call.Name,
                        BinaryData.FromString(arguments.Length > 0 ? arguments : "{}"));
                }));

                if (message.Text.Length > 0)
                    raw.Patch.Set("$.content"u8,
                        BinaryData.FromString(JsonSerializer.Serialize(message.Text, ToolRunner.ToolJsonOptions)));
            }
            else
            {
                raw = new AssistantChatMessage(message.Text);
            }

            raw.Patch.Set("$.reasoning_content"u8,
                BinaryData.FromString(JsonSerializer.Serialize(reasoning, ToolRunner.ToolJsonOptions)));
            message.RawRepresentation = raw;
        }
    }

    /// <summary>截断过长的展示文本。</summary>
    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
