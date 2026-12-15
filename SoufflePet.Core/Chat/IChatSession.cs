// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Microsoft.Extensions.AI;

namespace SoufflePet.Core.Chat;

/// <summary>
/// 会话在 LLM 请求路径上暴露给 <see cref="Services.Llm.ILlmChatService" /> 的能力：
/// 工具循环中途的上下文守卫，以及排查用系统提示词快照的落盘位置。
/// 用会话接口而不是具体类型，LLM 服务不必认识整个会话。
/// </summary>
public interface IChatSession
{
    /// <summary>
    /// 需要时压缩上下文。水位优先用服务端实测，没有实测时用上一次组装请求的估算（带保守余量）。
    /// 返回 null 表示无需改动，请求按原样发出；返回历史表示已压缩，调用方要用它（配上系统提示词）
    /// 重建本次请求，否则工具循环会继续按压缩前那份超窗的消息发请求。
    /// </summary>
    Task<IReadOnlyList<ChatMessage>?> CompactIfNeededAsync(CancellationToken cancellationToken);

    /// <summary>
    /// 请求刚组装好（系统块 + 工具定义 + 历史都已确定、尚未发出）时回调：
    /// 会话据此记下这一版请求的分项估算，界面在响应回来之前就能显示「≈ 估算」，
    /// 响应回来后用实测值校准同一组分项。默认空实现，测试替身不必关心。
    /// </summary>
    void OnPromptComposed(IReadOnlyList<Services.Llm.PromptPart> parts, int estimate)
    {
    }


    /// <summary>
    /// 系统提示词快照的落盘目录：会话返回自己的目录，快照随会话删除一起清理；
    /// null 表示本次调用没有会话上下文，不落盘。
    /// </summary>
    string? PromptSnapshotDirectory => null;

    /// <summary>
    /// 该会话已落盘快照对应的提示词哈希，由 LLM 服务读写；会话各自持有，
    /// 多个会话交替请求时互不影响。
    /// </summary>
    string? PromptSnapshotHash { get; set; }
}
