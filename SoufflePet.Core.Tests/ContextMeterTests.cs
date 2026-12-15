// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>上下文水位的校准（缩放到实测值、多出来的量单列 upstream）与锚定公式。</summary>
public sealed class ContextMeterTests
{
    private static PromptPart Part(string kind, int tokens) =>
        new(kind, tokens, [new PromptPartItem(kind, null, tokens)]);

    private static IReadOnlyList<PromptPart> Sample() =>
        [Part(ContextPartKinds.System, 600), Part(ContextPartKinds.Chat, 400)];

    [Fact]
    public void Scale_SumsExactlyToCountedAndGivesTheRemainderToTheLargest()
    {
        var scaled = ContextMeter.Scale(Sample(), estimate: 1000, counted: 1234);

        Assert.Equal(1234, ContextMeter.Total(scaled));
        // 余数补给最大的分项，较小的分项按比例缩放
        Assert.Equal(1234 - scaled[1].Tokens, scaled[0].Tokens);
        Assert.Equal(494, scaled[1].Tokens); // 400 * 1.234 = 493.6 → 494
    }

    [Fact]
    public void Scale_KeepsPartsWhenEstimateIsUnknown()
    {
        var parts = Sample();
        Assert.Same(parts, ContextMeter.Scale(parts, estimate: 0, counted: 1234));
    }

    [Theory]
    [InlineData(2000, 1000, false)] // 恰好 2 倍，但差额不足 1024：算估算误差
    [InlineData(3000, 1000, true)]
    [InlineData(2024, 1000, true)] // 差额恰好 1024
    [InlineData(1000, 0, false)]
    public void AddedUpstream_NeedsBothRatioAndAbsoluteGap(int counted, int estimate, bool expected)
    {
        Assert.Equal(expected, ContextMeter.AddedUpstream(counted, estimate));
    }

    [Fact]
    public void Calibrate_ScalesWhenTheMeasuredValueIsClose()
    {
        var calibrated = ContextMeter.Calibrate(Sample(), estimate: 1000, counted: 1200);

        Assert.Equal(1200, ContextMeter.Total(calibrated));
        Assert.DoesNotContain(calibrated, part => part.Kind == ContextPartKinds.Upstream);
    }

    [Fact]
    public void Calibrate_KeepsEstimateAndListsTheGapAsUpstream()
    {
        var calibrated = ContextMeter.Calibrate(Sample(), estimate: 1000, counted: 3000);

        // 实测远超估算：分项保持估算值，差额单列 upstream，总量仍等于实测值
        Assert.Equal(3000, ContextMeter.Total(calibrated));
        Assert.Equal(1000, ContextMeter.Total([.. calibrated.Where(part => part.Kind != ContextPartKinds.Upstream)]));
        Assert.Equal(2000, calibrated.Single(part => part.Kind == ContextPartKinds.Upstream).Tokens);
    }

    [Fact]
    public void Anchor_AddsTheEstimateDeltaAndRemovesUpstream()
    {
        // 上次实测 1200（当时估算 1000），现在估算 1400：锚定 1600
        Assert.Equal(1600, ContextMeter.Anchor(1200, 1000, 1400, upstream: 0));
        // 上游那部分不随历史增长，先减掉
        Assert.Equal(1400, ContextMeter.Anchor(1200, 1000, 1400, upstream: 200));
        // 历史被裁剪时不会出现负数
        Assert.Equal(0, ContextMeter.Anchor(100, 1000, 0, upstream: 0));
    }

    [Fact]
    public void UpstreamAmount_OnlyCountsBeyondTheThreshold()
    {
        Assert.Equal(0, ContextMeter.UpstreamAmount(1200, 1000));
        Assert.Equal(2000, ContextMeter.UpstreamAmount(3000, 1000));
    }

    [Fact]
    public void Resolve_UsesMeasuredValueWhenItMatchesTheCurrentRequest()
    {
        var estimate = Sample();
        var counted = ContextMeter.Calibrate(estimate, estimate: 1000, counted: 1200);

        var display = ContextMeter.Resolve(1200, 1000, estimate, counted);

        Assert.NotNull(display);
        Assert.True(display!.Counted);
        Assert.Equal(1200, display.Tokens);
        Assert.Same(counted, display.Parts);
    }

    [Fact]
    public void Resolve_AnchorsAndKeepsPartsInSyncWithTheDisplayedTotal()
    {
        // 实测值来自上一版请求（那时估算 1000），现在这一版估算已经涨到 2000：
        // 显示值走锚定，分项必须缩放到同一个总量，否则界面按显示值算占比会合计不到 100%
        IReadOnlyList<PromptPart> estimate = [Part(ContextPartKinds.Chat, 2000)];

        var display = ContextMeter.Resolve(1200, 1000, estimate, countedParts: []);

        Assert.NotNull(display);
        Assert.False(display!.Counted);
        Assert.Equal(2200, display.Tokens);
        Assert.Equal(display.Tokens, ContextMeter.Total(display.Parts!));
    }

    [Fact]
    public void Resolve_UsesMeasuredValueWhenPartsAreNotRebuiltYet()
    {
        // 刚重启 / 刚压缩：分项还没重建，实测值仍是权威总量
        var display = ContextMeter.Resolve(5000, null, [], null);

        Assert.NotNull(display);
        Assert.True(display!.Counted);
        Assert.Equal(5000, display.Tokens);
        Assert.Empty(display.Parts!);
    }

    [Fact]
    public void Resolve_FallsBackToEstimateWithoutMeasurement()
    {
        var display = ContextMeter.Resolve(null, null, Sample(), null);

        Assert.NotNull(display);
        Assert.False(display!.Counted);
        Assert.Equal(1000, display.Tokens);
        Assert.Equal(1000, ContextMeter.Total(display.Parts!));
    }

    [Fact]
    public void Resolve_ReturnsNullWithoutMeasurementOrParts()
    {
        Assert.Null(ContextMeter.Resolve(null, null, [], null));
    }
}
