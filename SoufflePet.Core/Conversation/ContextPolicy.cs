// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Conversation;

/// <summary>
/// 模型上下文的派生策略：对话记录本身永远完整保留，这里只决定「从第几轮开始进入上下文」以及「摘要覆盖到第几轮」。
/// 与具体存储、消息类型无关，是可单测的纯领域对象；所有上下文派生都从它出发，不再有 -1/0/N 之类的哨兵编码。
/// </summary>
/// <param name="StartTurn">跳过的最早用户轮数：0 表示从第一轮开始，N 表示从第 N 轮之后开始（/clear 或裁剪推进它）。</param>
/// <param name="SummaryCoversThroughTurn">摘要覆盖到的用户轮序号（从会话开头数起）：0 表示没有摘要。</param>
public sealed record ContextPolicy(int StartTurn = 0, int SummaryCoversThroughTurn = 0)
{
    /// <summary>默认策略：不跳过任何轮次、没有摘要。</summary>
    public static readonly ContextPolicy Default = new();

    /// <summary>原始上下文从第几轮之后开始：清空/裁剪的 StartTurn 与摘要覆盖位置取较后者。</summary>
    public int RawStartTurn => Math.Max(Math.Max(0, StartTurn), Math.Max(0, SummaryCoversThroughTurn));

    /// <summary>清空上下文：从当前用户轮数之后重新开始，摘要不再覆盖任何轮次。</summary>
    public ContextPolicy Clear(int currentUserTurns) => new(Math.Max(0, currentUserTurns), 0);

    /// <summary>
    /// 回滚/裁剪后把策略限制在剩余轮次内：StartTurn 不超过剩余轮数；
    /// 摘要覆盖到已被删除的轮次时视为失效（置 0，由调用方清除摘要正文）。
    /// </summary>
    public ContextPolicy Clamp(int remainingUserTurns)
    {
        var remaining = Math.Max(0, remainingUserTurns);
        var start = Math.Clamp(StartTurn, 0, remaining);
        var covers = SummaryCoversThroughTurn is > 0 && SummaryCoversThroughTurn <= remaining
            ? SummaryCoversThroughTurn
            : 0;
        return new ContextPolicy(start, covers);
    }
}
