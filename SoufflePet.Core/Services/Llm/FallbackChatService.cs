// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Serilog;
using SoufflePet.Core.Models;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SoufflePet.Core.Services.Llm;

/// <summary>
/// 在主模型外叠加辅助模型回退：一次请求若在产出任何内容之前失败，就按配置顺序改用下一个辅助模型；
/// 一旦已经产出内容（正文/思考/工具调用）就固定用它，避免重复输出与重复执行工具副作用。
/// 回退链 = 传入的主模型 + <see cref="SouffleSettings.AuxiliaryModelKeys" />（去重、保持顺序）。
/// </summary>
public sealed class FallbackChatService(ILlmChatService inner, SouffleSettings settings) : ILlmChatService
{
    private static readonly ILogger Logger = Log.ForContext<FallbackChatService>();

    public IAsyncEnumerable<LlmStreamEvent> StreamAsync(
        ChatModelConfig model,
        IReadOnlyList<ChatMessage> history,
        CancellationToken cancellationToken,
        IChatSession? session = null) =>
        WithFallback(model, (candidate, token) => inner.StreamAsync(candidate, history, token, session),
            cancellationToken);

    public IAsyncEnumerable<LlmStreamEvent> SummarizeAsync(
        ChatModelConfig model,
        IReadOnlyList<ChatMessage> history,
        string instruction,
        CancellationToken cancellationToken) =>
        WithFallback(model, (candidate, token) => inner.SummarizeAsync(candidate, history, instruction, token),
            cancellationToken);

    private async IAsyncEnumerable<LlmStreamEvent> WithFallback(
        ChatModelConfig model,
        Func<ChatModelConfig, CancellationToken, IAsyncEnumerable<LlmStreamEvent>> run,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var chain = BuildChain(model);
        for (var index = 0; index < chain.Count; index++)
        {
            var candidate = chain[index];
            var isLast = index == chain.Count - 1;
            var produced = false;
            var failed = false;
            var enumerator = run(candidate, cancellationToken).GetAsyncEnumerator(cancellationToken);
            try
            {
                while (true)
                {
                    LlmStreamEvent current;
                    try
                    {
                        if (!await enumerator.MoveNextAsync().ConfigureAwait(false)) break;
                        current = enumerator.Current;
                    }
                    catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && !isLast && !produced)
                    {
                        // 调用方没有取消，说明是请求自身超时/内部取消；还没产出内容就换下一个模型
                        Logger.Warning(ex, "模型 {Model} 请求超时，回退到下一个辅助模型", candidate.ModelId);
                        failed = true;
                        break;
                    }
                    catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        // 调用方没有取消却是取消型异常：属于请求超时，包装成普通失败，
                        // 避免上层（按 token 判断）误以为用户点了停止
                        throw new TimeoutException("模型请求超时", ex);
                    }
                    catch (Exception ex) when (!isLast && !produced
                                               && !cancellationToken.IsCancellationRequested)
                    {
                        // 还没产出任何内容就失败：换下一个模型再试一次
                        Logger.Warning(ex, "模型 {Model} 请求失败，回退到下一个辅助模型", candidate.ModelId);
                        failed = true;
                        break;
                    }

                    produced = true;
                    yield return current;
                }
            }
            finally
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }

            if (failed) continue;
            // 这个模型已经正常跑完，不再尝试后面的辅助模型
            yield break;
        }
    }

    /// <summary>回退链 = 主模型 + 已配置且仍可用的辅助模型（去重、保持配置顺序）。</summary>
    private IReadOnlyList<ChatModelConfig> BuildChain(ChatModelConfig primary)
    {
        var chain = new List<ChatModelConfig> { primary };
        foreach (var key in settings.AuxiliaryModelKeys)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            var aux = settings.ChatModels.FirstOrDefault(item =>
                string.Equals(item.Key, key, StringComparison.Ordinal));
            if (aux is null || !IsUsable(aux)) continue;
            if (chain.Any(item => string.Equals(item.Key, aux.Key, StringComparison.Ordinal))) continue;
            chain.Add(aux);
        }

        return chain;
    }

    private static bool IsUsable(ChatModelConfig model) =>
        !string.IsNullOrWhiteSpace(model.ModelId)
        && Uri.TryCreate(model.BaseUrl.Trim(), UriKind.Absolute, out _);
}
