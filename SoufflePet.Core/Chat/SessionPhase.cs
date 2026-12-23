// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Chat;

/// <summary>会话当前正在进行的独占操作；同一时刻只有一种，互斥判断都只看它。</summary>
public enum SessionPhase
{
    /// <summary>空闲：可发送、压缩、回滚或清空。</summary>
    Idle,

    /// <summary>正在执行一轮对话（含工具循环）。</summary>
    Turn,

    /// <summary>正在手动压缩上下文。</summary>
    Compacting,

    /// <summary>正在回滚/重建历史。</summary>
    Rollback,
}

public sealed partial class ChatSession
{
    private volatile SessionPhase _phase = SessionPhase.Idle;

    /// <summary>待处理队列消费循环是否正在运行（任务生命周期标志，不是互斥状态）。</summary>
    private bool _drainingPending;

    /// <summary>当前是否处于不忙碌的可改写状态：无独占操作、无排队/消费中的后台轮次。</summary>
    private bool IsIdleForEditLocked =>
        _phase == SessionPhase.Idle && !_drainingPending && _pendingTurns.Count == 0;

    private static string BusyText(
        SessionPhase phase,
        string? turn = null,
        string? compacting = null,
        string? rollback = null) => phase switch
    {
        SessionPhase.Turn => turn ?? "正在生成回复，请先停止当前回复",
        SessionPhase.Compacting => compacting ?? "正在压缩上下文，请稍候。",
        SessionPhase.Rollback => rollback ?? "正在回滚会话，请稍候。",
        _ => "会话正忙。",
    };

    /// <summary>发送前校验：要求 Idle；忙碌时抛 ChatSessionException。调用方须持锁。</summary>
    private void EnsureIdleForSendLocked()
    {
        if (_disposed) throw new ChatSessionException("conflict", "会话已关闭。");
        if (_phase != SessionPhase.Idle)
            throw new ChatSessionException("conflict",
                BusyText(_phase,
                    turn: "正在生成回复，请先停止当前回复",
                    compacting: "正在压缩上下文，请稍候再发送",
                    rollback: "正在回滚会话，请稍候再发送"));
    }

    /// <summary>历史类同步操作（/clear 等）的校验：不能与回合/压缩/回滚/排队并发。调用方须持锁。</summary>
    private void EnsureIdleForHistoryEditLocked(string conflict)
    {
        if (_disposed) throw new ChatSessionException("conflict", "会话已关闭。");
        if (!IsIdleForEditLocked) throw new ChatSessionException("conflict", conflict);
    }

    /// <summary>结束某独占操作（只在仍处于该阶段时回到 Idle）。调用方须持锁。</summary>
    private void EndPhaseLocked(SessionPhase phase)
    {
        if (_phase == phase) _phase = SessionPhase.Idle;
    }
}
