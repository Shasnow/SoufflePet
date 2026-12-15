// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.ClientModel;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using Serilog;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

#pragma warning disable SCME0001 // JsonPatch 目前仍是 OpenAI SDK 的实验性 API

namespace SoufflePet.Core.Services.Llm;

/// <summary>流式回复中的一个事件。</summary>
public abstract record LlmStreamEvent;

/// <summary>一段助手文本增量。</summary>
public sealed record LlmTextDelta(string Text) : LlmStreamEvent;

/// <summary>一段思考过程增量（推理模型返回；只用于界面展示，不进入请求历史与长期记忆）。</summary>
public sealed record LlmReasoningDelta(string Text) : LlmStreamEvent;

/// <summary>模型发起一次工具调用：在真正执行前先产出，界面据此立即显示，避免耗时工具看起来没反应。</summary>
/// <param name="Label">气泡标题（如「运行命令 · npm test」）；为空时界面回退到工具名。</param>
public sealed record LlmToolCallStartedEvent(string CallId, string Name, string Arguments, string? Label = null)
    : LlmStreamEvent;

/// <summary>一次工具调用已执行结束（CallId 与 Started 事件对应），附带参数与结果。</summary>
/// <param name="Label">气泡标题；与 Started 事件一致。</param>
/// <param name="Reference">结果正文所在文件的引用（read_file）；非空时会话只保存预览，完整内容按引用重读。</param>
public sealed record LlmToolCallEvent(
    string CallId,
    string Name,
    string Arguments,
    string Result,
    string? Label = null,
    ChatToolRefState? Reference = null)
    : LlmStreamEvent;

/// <summary>
/// 本次回复为止累计的 token 用量（含多轮工具调用的总和）。每完成一轮就产出一份累计值，
/// 这样中途取消 / 出错时，已完成轮次已经花掉的用量不会因为拿不到「结束事件」而丢失。
/// </summary>
public sealed record LlmUsageEvent(
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    long LastInputTokens = 0) : LlmStreamEvent;

/// <summary>LLM 对话服务：通过 Microsoft.Extensions.AI 的 IChatClient 流式请求回复。</summary>
public interface ILlmChatService
{
    /// <summary>
    /// 以流式方式拉取助手回复：文本增量边到边产出，工具调用在执行后单独产出事件
    /// （调用方可用于界面展示）。请求会自动注入系统提示词。
    /// 接口/网络错误以异常抛出，取消通过 cancellationToken 传递。
    /// </summary>
    /// <param name="session">
    /// 发起本次请求的会话：工具循环每轮调用后的下一次请求前问一次「要不要压缩」——工具结果
    /// （大段文件内容、截图）会把上下文顶过窗口，而只有会话知道怎么压缩；会话也提供
    /// 系统提示词快照的落盘位置。参数可省略，省略时没有上下文守卫、不落盘快照。
    /// </param>
    IAsyncEnumerable<LlmStreamEvent> StreamAsync(
        ChatModelConfig model,
        IReadOnlyList<ChatMessage> history,
        CancellationToken cancellationToken,
        IChatSession? session = null);

    /// <summary>
    /// 上下文压缩专用：把完整对话历史原样带上，追加一条压缩指令；不注入工具、无工具循环，
    /// 只产出 <see cref="LlmTextDelta" />。与 <see cref="StreamAsync" /> 分开，避免压缩过程触发有副作用的工具。
    /// </summary>
    IAsyncEnumerable<LlmStreamEvent> SummarizeAsync(
        ChatModelConfig model,
        IReadOnlyList<ChatMessage> history,
        string instruction,
        CancellationToken cancellationToken);
}

/// <summary>
/// 基于 Microsoft.Extensions.AI（OpenAI 兼容实现）的流式聊天客户端：
/// 负责系统提示词注入、工具调用循环与错误提示，调用方只消费文本增量。
/// </summary>
public sealed partial class LlmChatService(
    SouffleSettings settings,
    ChatTools chatTools,
    ChatMemory memory,
    ISkillService skills,
    IPluginService plugins,
    PlatformService platforms)
    : ILlmChatService
{
    private static readonly ILogger Logger = Log.ForContext<LlmChatService>();

    /// <summary>工具参数/结果的序列化选项：保留中文原样，不转成 \\uXXXX。</summary>
    private static readonly JsonSerializerOptions ToolJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>LLM 请求/响应存档的序列化选项：缩进、中文原样、省略空字段，方便直接阅读。</summary>
    private static readonly JsonSerializerOptions TraceJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>工作目录下的项目说明文件名：每轮对话完整注入系统提示词。</summary>
    private const string AgentsFileName = "AGENTS.md";

    /// <summary>工作目录下的项目记忆文件名：每轮对话完整注入系统提示词。</summary>
    private const string SouffleFileName = "SOUFFLE.md";

    public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
        ChatModelConfig model,
        IReadOnlyList<ChatMessage> history,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        IChatSession? session = null)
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
    /// 拼装系统提示词。缓存友好：系统提示词处在整个请求的最前面，任何一处变化都会让服务端的
    /// 前缀缓存从变化处起全部失效。因此各块按「变化频率从低到高、跨会话共享程度从高到低」排列：
    /// 全局块 人设（仅设置里改）→ 子代理（代码常量，恒定）→ 消息平台（插件加载/卸载）
    /// → 记忆系统（remember/forget，且按更新时间重排）；
    /// 会话块 技能清单（会扫描当前工作区 .agents/skills、.souffle/skills，跨工作区不同）
    /// → 工作区（路径与 AGENTS.md / SOUFFLE.md，跨会话不同）。
    /// 只有前四个全局块同一时刻对所有会话逐字节相同；技能清单与工作区都随工作区变化，
    /// 必须排在全局块之后，且工作区体量最大、变化最多，放在最后。
    /// 随每轮提问变化的「当前时间」不写进系统提示词，改由 ChatSession 追加到本轮用户消息末尾
    /// 并随消息进入历史，让「系统提示词 + 历史对话」这段前缀逐字节稳定，后续提问可以持续命中缓存。
    /// 调整顺序前请先读这段注释。
    /// </summary>
    private string BuildSystemPrompt() => string.Concat(BuildSystemBlocks().Select(block => block.Text));

    /// <summary>
    /// 系统提示词的分块形式：拼接结果与 <see cref="BuildSystemPrompt" /> 逐字节一致，
    /// 只是把每块的来源（人设 / 记忆 / 技能 / 工作区说明文件）保留下来，供上下文分项计量使用。
    /// 分块顺序必须与上面注释里的顺序一致，否则前缀缓存会整段失效。
    /// </summary>
    private IReadOnlyList<PromptBlock> BuildSystemBlocks()
    {
        var blocks = new List<PromptBlock>(8);

        // 人设：仅在设置里修改，极低变化；通常体量较大，放最前让稳定前缀尽量长
        var persona = new StringBuilder("You are an AI agent powered by SoufflePet.\n\n");
        persona.AppendLine("## 人设\n");
        persona.AppendLine(settings.ChatSystemPrompt);
        blocks.Add(new PromptBlock(ContextPartKinds.System, "人设", persona.ToString()));

        // 子代理：代码里的静态说明，恒定不变，紧跟人设
        var subagent = new StringBuilder();
        BuildSubagentBlock(subagent);
        blocks.Add(new PromptBlock(ContextPartKinds.System, "子代理", subagent.ToString()));

        // 消息平台：由插件注册的 IMessagePlatform 生成，随插件加载/卸载变化；全局共享，体量小
        var platform = new StringBuilder();
        BuildPlatformBlock(platform);
        if (platform.Length > 0) blocks.Add(new PromptBlock(ContextPartKinds.System, "消息平台", platform.ToString()));

        // 记忆系统：全局记忆档案，remember/forget 变化且按 UpdatedAt 重排；全局共享
        var memoryBlock = new StringBuilder();
        memory.BuildMemoryBlock(memoryBlock);
        if (memoryBlock.Length > 0)
            blocks.Add(new PromptBlock(ContextPartKinds.Memory, "长期记忆", memoryBlock.ToString()));

        // 技能清单：扫描用户级与「当前工作区」的 skills/，随工作区切换变化，属会话级内容，放在全局块之后
        var skillBlock = new StringBuilder();
        skills.BuildCatalog(skillBlock);
        if (skillBlock.Length > 0)
            blocks.Add(new PromptBlock(ContextPartKinds.Skills, "技能清单", skillBlock.ToString()));

        // 工作区：当前工作区路径 + AGENTS.md / SOUFFLE.md 全文，随会话切换与文件编辑变化，放最后
        blocks.AddRange(BuildWorkspaceBlocks());

        return blocks;
    }

    /// <summary>
    /// 上下文压缩：把完整对话历史原样发给模型，再追加一条压缩指令；不注入任何工具，也不跑工具循环。
    /// 只转发文本增量，调用方自行累积成摘要。
    /// </summary>
    public async IAsyncEnumerable<LlmStreamEvent> SummarizeAsync(
        ChatModelConfig model,
        IReadOnlyList<ChatMessage> history,
        string instruction,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var endpoint = OpenAiEndpoint.BaseUrl(model.BaseUrl);
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri(endpoint),
            NetworkTimeout = TimeSpan.FromMinutes(10),
            // 请求头里带上桌宠标识，便于服务端区分调用方（不影响消息体与提示词缓存）
            UserAgentApplicationId = OpenAiEndpoint.ApplicationId
        };
        var openAiClient = new ChatClient(
            model.ModelId,
            new ApiKeyCredential(OpenAiEndpoint.ApiKey(model.ApiKey)),
            options);
        using var chatClient = openAiClient.AsIChatClient();

        // 系统提示 + 原样历史 + 压缩指令：不在客户端做转录，模型直接读真实对话
        var messages = new List<ChatMessage>(history.Count + 2)
        {
            new(ChatRole.System, "你是对话摘要助手。请阅读完整对话，按用户给出的结构输出 Markdown 摘要，不要调用任何工具。"),
        };
        messages.AddRange(history);
        messages.Add(new ChatMessage(ChatRole.User, instruction));
        var chatOptions = new ChatOptions { ModelId = model.ModelId };

        await foreach (var update in chatClient
                           .GetStreamingResponseAsync(messages, chatOptions, cancellationToken)
                           .ConfigureAwait(false))
        {
            if (update.Text is not { Length: > 0 } text) continue;
            yield return new LlmTextDelta(text);
        }
    }

    private async IAsyncEnumerable<LlmStreamEvent> StreamCoreAsync(
        ChatModelConfig model,
        IReadOnlyList<ChatMessage> history,
        IChatSession? session,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var endpoint = OpenAiEndpoint.BaseUrl(model.BaseUrl);
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri(endpoint),
            // 流式回复可能持续很久，放宽默认的 100 秒网络超时
            NetworkTimeout = TimeSpan.FromMinutes(10),
            UserAgentApplicationId = OpenAiEndpoint.ApplicationId
        };
        var openAiClient = new ChatClient(
            model.ModelId,
            new ApiKeyCredential(OpenAiEndpoint.ApiKey(model.ApiKey)),
            options);
        using var chatClient = openAiClient.AsIChatClient();

        // 系统提示词只作为本次请求的首条消息，不进入界面历史。
        // 全部系统块合并成一条，避免多段 System 消息分散模型注意力。
        //
        // 缓存友好：系统提示词处在整个请求的最前面，任何一处变化都会让服务端的前缀缓存
        // 从变化处起全部失效。因此各块按「变化频率从低到高」排列——
        // 人设 → 工作区（AGENTS.md / SOUFFLE.md）→ 技能清单 → 消息平台 → 记忆系统；
        // 随每轮提问变化的「当前时间」不写进系统提示词，改由 ChatSession
        // 追加到本轮用户消息末尾并随消息进入历史，让「系统提示词 + 历史对话」这段前缀
        // 逐字节稳定，后续提问可以持续命中缓存。调整顺序前请先读这段注释。
        var messages = new List<ChatMessage>(history.Count + 3);
        var systemBlocks = BuildSystemBlocks();
        var stringSystemPrompt = string.Concat(systemBlocks.Select(block => block.Text));
        var systemPromptHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stringSystemPrompt)));
        // 记录哈希：两次请求的哈希相同，说明系统提示词这段前缀没变、缓存仍有效，
        // 排查「命中率突然掉到 0」时先看这里有没有每轮都变。
        Logger.Debug("System prompt hash={Hash} chars={Length}",
            systemPromptHash[..16],
            stringSystemPrompt.Length);
        // 快照写进会话目录供排查：提示词大多轮次不变，按哈希只在变化时覆盖，避免每轮重写磁盘。
        await SaveSystemPromptSnapshotAsync(session, stringSystemPrompt, systemPromptHash, cancellationToken)
            .ConfigureAwait(false);
        messages.Add(new ChatMessage(ChatRole.System, stringSystemPrompt));

        // 历史里已经包含本轮用户消息（以及附加的当前时间，由 ChatSession 组装并写入历史）：
        // 附加内容随消息进入请求历史，下一轮请求的前缀才能与上一轮逐字节一致。
        messages.AddRange(history);

        // 本地工具 + MCP 工具：MCP 服务器在首次对话时连接，失败只记日志、不影响本地工具
        var tools = await chatTools.GetToolsAsync(cancellationToken).ConfigureAwait(false);
        var functions = new Dictionary<string, AIFunction>(StringComparer.Ordinal);
        foreach (var function in tools.OfType<AIFunction>()) functions.TryAdd(function.Name, function);

        // 不按字符预算裁剪提示词：图片等媒体走 DataContent 多模态通道、不占字符预算，
        // 单条工具输出也已由各工具自己限长。此前的 TrimToBudget 是图片曾被误塞进正文
        // （而不是多模态内容）时的遗留兜底——那时 base64 进正文会把字符数直接撑爆。

        // 发送前把请求摘要写入运行日志，便于排查提示词/记忆/技能/历史是否符合预期；
        // 完整内容另存 JSON（固定文件，每次对话覆盖，只保留最新一次）。
        LogRequest(endpoint, model, messages, tools);
        var trace = new LlmTraceDocument
        {
            Timestamp = DateTimeOffset.Now,
            Endpoint = endpoint,
            Model = model.ModelId
        };
        var tracePath = BuildTracePath();

        var chatOptions = new ChatOptions
        {
            ModelId = model.ModelId,
            Tools = [.. tools]
        };

        // 带工具调用时一轮回复会发出多次请求，每次都单独计费：逐轮累加，最后统一上报
        var inputTokens = 0L;
        var outputTokens = 0L;
        var cachedInputTokens = 0L;

        for (var round = 0;; round++)
        {
            // 工具循环会把工具结果（整段文件内容、截图）接进请求，水位可能在中途越过窗口：
            // 每轮请求前问一次守卫，压缩后用它重建请求（系统提示词 + 摘要 + 最近原文）。
            // 首轮由会话在进入本轮对话前就检查过，这里只管中途增长的部分。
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
            // 每轮重新计量：工具结果会撑大历史，压缩还会整段换掉历史。交给会话后，
            // 界面在响应回来之前显示「≈ 估算」，响应回来后由会话用实测值校准。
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
                // 命中率是 prompt 结构是否稳定的直接指标：缓存命中的部分按缓存价计费。
                // LastInputTokens 是最后一段请求的实际输入量，供上下文水位判断使用（累计值会跨多轮工具调用重复计数）。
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
            var assistantMessage = BuildAssistantMessage(replyText, replyReasoning, calls);

            // 达到最大轮次：新调用不再执行，但每次都要作为工具结果回给模型，
            // 由模型自行决定基于已有信息作答还是继续请求（继续请求同样只会拿到这条提示）。
            if (round >= settings.MaxToolRounds)
            {
                Logger.Warning("Tool calls exceeded {MaxRounds} rounds, reject further calls", settings.MaxToolRounds);

                messages.Add(assistantMessage);
                foreach (var call in calls)
                {
                    var arguments = FormatArguments(call.Arguments);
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
                var arguments = FormatArguments(call.Arguments);
                var label = ToolDisplay.Describe(functions.GetValueOrDefault(call.Name), call.Name, arguments);
                // 先通知界面「开始调用」，长耗时工具（MCP、命令执行）也能立刻看到反馈
                yield return new LlmToolCallStartedEvent(call.CallId, call.Name, arguments, label);

                object? result;
                using (ToolInvocationContext.Enter(call.CallId))
                {
                    result = await InvokeToolAsync(call, functions, cancellationToken).ConfigureAwait(false);
                }

                // 工具返回 AIContent 集合（截图、read_file 的图片/音频、MCP 返回的媒体等）：
                // 文本作为工具结果，媒体内容作为独立用户消息附加，让支持多模态的模型真正看到画面、听到声音。
                ChatToolRefState? reference = null;
                if (result is IEnumerable<AIContent> contents)
                {
                    var list = contents as IList<AIContent> ?? [.. contents];
                    var text = ExtractText(list);
                    // 结果来自文件内容（read_file）时带上引用：会话只保存预览，展开时按引用重读
                    reference = ToolFileReference.Find(list);
                    var media = list.OfType<DataContent>().ToList();
                    if (media.Count > 0)
                    {
                        var summary = text.Length > 0 ? text : "工具返回了媒体内容。";
                        messages.Add(new ChatMessage(ChatRole.Tool,
                            [new FunctionResultContent(call.CallId, summary)]));
                        messages.Add(new ChatMessage(ChatRole.User, [.. media]));
                        yield return new LlmToolCallEvent(call.CallId, call.Name, arguments, summary, label, reference);
                        continue;
                    }

                    // 纯文本内容集合：拼成字符串回传，避免被序列化成 JSON
                    if (text.Length > 0) result = text;
                }

                messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, result)]));
                yield return new LlmToolCallEvent(call.CallId, call.Name, arguments, FormatResult(result), label,
                    reference);
            }
        }
    }

    private async Task<object?> InvokeToolAsync(
        FunctionCallContent call,
        Dictionary<string, AIFunction> functions,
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

    /// <summary>
    /// 解析 MCP 工具结果：InvokeAsync 返回的是序列化的 CallToolResult，
    /// 形如 {"content":[{"type":"text","text":"…"},{"type":"image","data":"base64","mimeType":"image/png"}]}。
    /// 不解析就会被当普通文本塞进提示词——模型看不到图，还白烧几十万字符的 base64 token。
    /// 不是这种结构时返回 null，调用方保持原样。
    /// </summary>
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
    private static string ExtractText(IEnumerable<AIContent> contents) =>
        string.Join("\n", contents.OfType<TextContent>()
            .Select(content => content.Text)
            .Where(line => !string.IsNullOrWhiteSpace(line)));

    /// <summary>工具参数序列化为界面可读的 JSON；无参数时返回空串。</summary>
    private static string FormatArguments(IDictionary<string, object?>? arguments) =>
        arguments is { Count: > 0 } ? JsonSerializer.Serialize(arguments, ToolJsonOptions) : string.Empty;

    /// <summary>工具结果转成界面展示文本（字符串原样返回，其余序列化为 JSON）。</summary>
    private static string FormatResult(object? result) => result switch
    {
        null => string.Empty,
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
        _ => JsonSerializer.Serialize(result, ToolJsonOptions)
    };

    /// <summary>
    /// 把本轮流式增量合并成一条助手消息：思考在前、正文居中、工具调用在最后。
    /// 上游可能把回复拆成大量碎片甚至空分片，直接 AddMessages(response) 会让历史迅速膨胀。
    /// 正文与思考统一去首尾空白，与落盘 / 重建请求历史用的文本一致，下一轮请求才能接上前缀缓存。
    /// </summary>
    private static ChatMessage BuildAssistantMessage(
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

    /// <summary>
    /// 把助手消息里的思考内容补回请求体：OpenAI 适配器序列化时会忽略 TextReasoningContent，
    /// 而 DeepSeek 等推理模型要求工具循环中回传 reasoning_content。
    /// 做法是构造 SDK 的原始助手消息并打 JsonPatch，适配器会优先使用 RawRepresentation。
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
                    var arguments = FormatArguments(call.Arguments);
                    return ChatToolCall.CreateFunctionToolCall(
                        call.CallId,
                        call.Name,
                        BinaryData.FromString(arguments.Length > 0 ? arguments : "{}"));
                }));

                if (message.Text.Length > 0)
                    raw.Patch.Set("$.content"u8,
                        BinaryData.FromString(JsonSerializer.Serialize(message.Text, ToolJsonOptions)));
            }
            else
            {
                raw = new AssistantChatMessage(message.Text);
            }

            raw.Patch.Set("$.reasoning_content"u8,
                BinaryData.FromString(JsonSerializer.Serialize(reasoning, ToolJsonOptions)));
            message.RawRepresentation = raw;
        }
    }

}