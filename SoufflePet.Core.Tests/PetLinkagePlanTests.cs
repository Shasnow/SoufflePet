// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using SoufflePet.Services;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>
/// 桌宠联动判定表：桌宠隐藏/关屏时手柄与口型必须全停，恢复后按当前表情重新拉起。
/// </summary>
public sealed class PetLinkagePlanTests
{
    [Fact]
    public void InactivePetStopsBothLinkages()
    {
        var plan = PetLinkagePlan.DecideLinkage(
            active: false,
            gamepadEnabled: true,
            hasGameExpression: true,
            effectiveExpression: "手柄",
            gameExpression: "手柄",
            musicExpression: "麦克风");

        Assert.Equal(new PetLinkagePlan.Linkage(false, false), plan);
    }

    [Fact]
    public void GameHitStartsGamepadOnly()
    {
        var plan = PetLinkagePlan.DecideLinkage(true, true, true, "手柄", "手柄", "麦克风");

        Assert.True(plan.Gamepad);
        Assert.False(plan.LipSync); // 游戏优先，口型不能同时跑
    }

    [Fact]
    public void MusicHitStartsLipSyncOnly()
    {
        var plan = PetLinkagePlan.DecideLinkage(true, true, true, "麦克风", "手柄", "麦克风");

        Assert.False(plan.Gamepad);
        Assert.True(plan.LipSync);
    }

    [Fact]
    public void GamepadSwitchOffKeepsEverythingOff()
    {
        var plan = PetLinkagePlan.DecideLinkage(true, false, true, "手柄", "手柄", "麦克风");

        Assert.False(plan.Gamepad);
        Assert.False(plan.LipSync);
    }

    [Fact]
    public void MissingGameExpressionSkipsGamepad()
    {
        // 模型没登记游戏表情：模型不会显示手柄，轮询没有意义
        var missing = PetLinkagePlan.DecideLinkage(true, true, false, "手柄", "手柄", "麦克风");
        Assert.False(missing.Gamepad);
        Assert.False(missing.LipSync);

        // 口型不受「有无游戏表情」限制
        var music = PetLinkagePlan.DecideLinkage(true, true, false, "麦克风", "手柄", "麦克风");
        Assert.True(music.LipSync);
    }

    [Fact]
    public void SameNameForGameAndMusicIsWonByGamepad()
    {
        // 游戏优先：同名时手柄独占
        var plan = PetLinkagePlan.DecideLinkage(true, true, true, "手柄", "手柄", "手柄");
        Assert.True(plan.Gamepad);
        Assert.False(plan.LipSync);

        // 手柄开关关闭时同名会让口型跟着开：已知的极端配置，这里只做记录
        var fallback = PetLinkagePlan.DecideLinkage(true, false, true, "手柄", "手柄", "手柄");
        Assert.False(fallback.Gamepad);
        Assert.True(fallback.LipSync);
    }

    [Fact]
    public void NullExpressionMatchesNothing()
    {
        var plan = PetLinkagePlan.DecideLinkage(true, true, true, null, "手柄", "麦克风");

        Assert.Equal(new PetLinkagePlan.Linkage(false, false), plan);
    }
}
