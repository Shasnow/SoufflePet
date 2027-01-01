// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Microsoft.Extensions.AI;
using Xunit;

namespace SoufflePet.Core.Tests;

public sealed class ReasoningEffortLevelsTests
{
    [Fact]
    public void NormalizesAllowedValuesAndFallsBackToHigh()
    {
        Assert.Equal(ReasoningEffortLevels.Low, ReasoningEffortLevels.Normalize(" LOW "));
        Assert.Equal(ReasoningEffortLevels.High, ReasoningEffortLevels.Normalize("high"));
        Assert.Equal(ReasoningEffortLevels.Max, ReasoningEffortLevels.Normalize("max"));
        Assert.Equal(ReasoningEffortLevels.High, ReasoningEffortLevels.Normalize("xhigh"));
        Assert.Equal(ReasoningEffortLevels.High, ReasoningEffortLevels.Normalize(""));
        Assert.Equal(ReasoningEffortLevels.High, ReasoningEffortLevels.Normalize(null));
    }

    [Fact]
    public void ValidatesOnlyThreeLevels()
    {
        Assert.True(ReasoningEffortLevels.IsValid("low"));
        Assert.True(ReasoningEffortLevels.IsValid("high"));
        Assert.True(ReasoningEffortLevels.IsValid("max"));
        Assert.False(ReasoningEffortLevels.IsValid("xhigh"));
        Assert.False(ReasoningEffortLevels.IsValid("medium"));
    }

    [Fact]
    public void MapsLevelsToSdkReasoningEffort()
    {
        Assert.Equal(ReasoningEffort.Low, ReasoningEffortLevels.ToSdk("low"));
        Assert.Equal(ReasoningEffort.High, ReasoningEffortLevels.ToSdk("high"));
        Assert.Equal(ReasoningEffort.ExtraHigh, ReasoningEffortLevels.ToSdk("max"));
        Assert.Equal(ReasoningEffort.High, ReasoningEffortLevels.ToSdk("unknown"));
    }

    [Fact]
    public void TrySetChatReasoningEffortRejectsInvalidValuesAndNormalizesValidOnes()
    {
        var settings = new SouffleSettings();

        Assert.True(settings.TrySetChatReasoningEffort(" MAX "));
        Assert.Equal(ReasoningEffortLevels.Max, settings.ChatReasoningEffort);

        Assert.False(settings.TrySetChatReasoningEffort("xhigh"));
        Assert.Equal(ReasoningEffortLevels.Max, settings.ChatReasoningEffort);
    }

    [Fact]
    public void BuildChatOptionsOnlySendsReasoningForSupportedModels()
    {
        var unsupported = new ChatModelConfig { ModelId = "non-reasoning", SupportsReasoning = false };
        var ignored = AgentTurn.BuildChatOptions(unsupported, [], "max", out var ignoredEffort);
        Assert.Null(ignored.Reasoning);
        Assert.Null(ignoredEffort);

        var supported = new ChatModelConfig { ModelId = "reasoning", SupportsReasoning = true };
        var low = AgentTurn.BuildChatOptions(supported, [], "low", out var lowEffort);
        Assert.Equal(ReasoningEffort.Low, low.Reasoning?.Effort);
        Assert.Equal("low", lowEffort);

        var high = AgentTurn.BuildChatOptions(supported, [], "HIGH", out var highEffort);
        Assert.Equal(ReasoningEffort.High, high.Reasoning?.Effort);
        Assert.Equal("high", highEffort);

        var max = AgentTurn.BuildChatOptions(supported, [], "max", out var maxEffort);
        Assert.Equal(ReasoningEffort.ExtraHigh, max.Reasoning?.Effort);
        Assert.Equal("max", maxEffort);

        var fallback = AgentTurn.BuildChatOptions(supported, [], "bogus", out var fallbackEffort);
        Assert.Equal(ReasoningEffort.High, fallback.Reasoning?.Effort);
        Assert.Equal("high", fallbackEffort);
    }
}
