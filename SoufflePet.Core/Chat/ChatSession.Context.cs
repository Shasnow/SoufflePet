// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SoufflePet.Core.Chat;

/// <summary>上下文预算守卫：回合开始前与工具循环中途共用同一套检查/压缩逻辑。</summary>
public sealed partial class ChatSession
{
    /// <summary>
    /// 检查上下文水位，超过触发线时压缩。返回重建后的历史（供工具循环重建请求），没压缩返回 null。
    /// <paramref name="allowDropOnFailure" /> 为 true（回合开始前）时压缩失败退回按轮数丢弃；
    /// 工具循环中途不允许丢弃——已执行的工具结果会与调用消息脱节，兜底留给下一轮对话。
    /// </summary>
    private async Task<IReadOnlyList<ChatMessage>?> GuardContextBudgetAsync(
        bool allowDropOnFailure,
        CancellationToken cancellationToken)
    {
        ChatModelConfig? model;
        ChatContextUsageState? usage;
        lock (_gate)
        {
            if (_disposed || _phase != SessionPhase.Turn) return null;
            model = SelectedModelLocked();
            usage = ContextUsageLocked();
        }

        if (model is null || usage is not { Tokens: { } tokens }) return null;

        // 触发线由 ContextUsageLocked 统一按可配置水位算好（实测 / 估算口径已包含在内），这里直接比水位
        if (tokens < usage.TriggerTokens) return null;

        var outcome = await CompactCoreAsync(model, announceResult: true, inTurn: true, cancellationToken)
            .ConfigureAwait(false);
        if (outcome.Status == CompactionStatus.Compacted)
        {
            lock (_gate)
            {
                // 压缩替换了历史，等下一次响应再更新水位
                return [.. _history];
            }
        }

        if (allowDropOnFailure && outcome.Status == CompactionStatus.NothingToCompact)
        {
            // 超窗的部分不在可丢弃的历史里（系统提示词/工具定义本身体积就很大，或历史只有一轮），
            // 按轮数丢弃也腾不出空间，直接记日志，不做无谓的历史破坏
            Logger.Warning("context over window but nothing to compact: history already within keep budget");
        }
        else if (allowDropOnFailure && outcome.Status == CompactionStatus.Failed)
        {
            // 压缩失败时退回按轮数丢弃：否则这次请求仍按超窗的全量历史发出，只会换来上游
            // 「上下文超长」错误，用户也看不出问题出在哪一步
            await DropOldestTurnsAfterFailureAsync().ConfigureAwait(false);
        }
        else
        {
            Logger.Warning("mid-turn compaction skipped reason={Reason}", outcome.Message);
        }

        return null;
    }

    /// <summary>
    /// 工具循环的上下文守卫：每轮工具调用之后、下一次请求之前问一次窗口水位。超了就压缩，
    /// 并把重建后的历史交回给 <c>AgentTurn</c> 替换本次请求的消息列表。
    /// </summary>
    async Task<IReadOnlyList<ChatMessage>?> IChatSession.CompactIfNeededAsync(CancellationToken cancellationToken) =>
        await GuardContextBudgetAsync(allowDropOnFailure: false, cancellationToken).ConfigureAwait(false);
}
