// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Services;

/// <summary>
/// 桌宠联动判定表（纯函数，无 Avalonia 依赖）：组合根用它决定手柄/口型服务的启停。
/// 抽到 Core 是为了能被单元测试覆盖——判定写错只会表现为「隐藏后仍在轮询」「恢复后手柄不响应」
/// 这类只在真机上偶发暴露的现象，运行时很难发现。
/// </summary>
public static class PetLinkagePlan
{
    /// <summary>手柄轮询与口型采集的目标状态。</summary>
    public readonly record struct Linkage(bool Gamepad, bool LipSync);

    /// <summary>
    /// 手柄与口型的目标状态：同一时刻只有一个联动在跑（game 优先于 music），且都要求桌宠活跃。
    /// 手柄联动还要求模型确实登记了游戏表情——表情不存在时模型不会显示手柄，继续轮询只是白耗 CPU；
    /// 口型不受此限制（模型总有嘴）。
    /// 判定沿用组合根原有的写法：手柄被占用（或未启用）时口型才接管，所以「游戏与音乐表情同名」
    /// 这种极端配置下手柄命中会独占、手柄开关关闭时口型会跟着开。
    /// </summary>
    public static Linkage DecideLinkage(
        bool active,
        bool gamepadEnabled,
        bool hasGameExpression,
        string? effectiveExpression,
        string gameExpression,
        string musicExpression)
    {
        var gamepad = active
            && gamepadEnabled
            && hasGameExpression
            && effectiveExpression == gameExpression;
        var lipSync = active
            && !gamepad
            && effectiveExpression == musicExpression;
        return new Linkage(gamepad, lipSync);
    }
}
