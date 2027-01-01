// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using SoufflePet.Core.Agent;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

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

/// <summary>一次工具调用已执行结束（CallId 与 Started 事件对应），附带参数、结果与编辑差异。</summary>
/// <param name="Label">气泡标题；与 Started 事件一致。</param>
/// <param name="Reference">结果正文所在文件的引用（read_file）；非空时会话只保存预览，完整内容按引用重读。</param>
/// <param name="Diffs">本次调用产生的文件差异（写入/编辑类工具）；没有时为 null。</param>
public sealed record LlmToolCallEvent(
    string CallId,
    string Name,
    string Arguments,
    string Result,
    string? Label = null,
    ChatToolRefState? Reference = null,
    IReadOnlyList<ChatFileDiffState>? Diffs = null)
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

/// <summary>LLM 对话服务：请求、工具循环与流式事件；实现见 <see cref="AgentTurn" />。</summary>
public interface ILlmChatService
{
    /// <summary>
    /// 以流式方式拉取助手回复：文本增量边到边产出，工具调用在执行后单独产出事件。
    /// 请求会自动注入系统提示词；出错以异常抛出，取消通过 cancellationToken 传递。
    /// </summary>
    /// <param name="session">
    /// 发起本次请求的会话：工具循环每轮调用后的下一次请求前问一次「要不要压缩」——
    /// 工具结果（大段文件内容、截图）会把上下文顶过窗口；会话也提供系统提示词快照的落盘位置。
    /// 参数可省略，省略时没有上下文守卫、不落盘快照。
    /// </param>
    IAsyncEnumerable<LlmStreamEvent> StreamAsync(
        ChatModelConfig model,
        IReadOnlyList<ChatMessage> history,
        CancellationToken cancellationToken,
        IChatSession? session = null);

    /// <summary>
    /// 文本生成专用（上下文压缩摘要 / 会话标题）：把完整对话历史原样带上，追加一条指令；
    /// 不注入工具、无工具循环，只产出文本增量（以及服务端回报的用量）。
    /// </summary>
    IAsyncEnumerable<LlmStreamEvent> SummarizeAsync(
        ChatModelConfig model,
        IReadOnlyList<ChatMessage> history,
        string instruction,
        CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="ILlmChatService" /> 的薄入口：回合循环、提示词与工具执行分别在
/// <see cref="AgentTurn" /> / <see cref="SystemPromptBuilder" /> / <see cref="ToolRunner" />。
/// </summary>
public sealed class LlmChatService(AgentTurn turn) : ILlmChatService
{
    public IAsyncEnumerable<LlmStreamEvent> StreamAsync(
        ChatModelConfig model,
        IReadOnlyList<ChatMessage> history,
        CancellationToken cancellationToken,
        IChatSession? session = null) =>
        turn.RunAsync(model, history, session, cancellationToken);

    public IAsyncEnumerable<LlmStreamEvent> SummarizeAsync(
        ChatModelConfig model,
        IReadOnlyList<ChatMessage> history,
        string instruction,
        CancellationToken cancellationToken) =>
        turn.SummarizeAsync(model, history, instruction, cancellationToken);
}
