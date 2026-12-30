// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using SoufflePet.Plugins.QqBot;

namespace SoufflePet.Plugins.Tests;

public sealed class QqBotAtTargetTests
{
    [Theory]
    [InlineData("7A3B9C1D5E2F4A6B8C0D1E3F5A7B9C2D", true)]
    [InlineData("7a3b9c1d5e2f4a6b8c0d1e3f5a7b9c2d", true)]
    [InlineData("小明", false)]
    [InlineData("12345", false)]
    [InlineData("7A3B9C1D5E2F4A6B8C0D1E3F5A7B9C2Z", false)]
    public void LooksLikeOpenId_detects_32_hex_identifiers(string value, bool expected)
    {
        Assert.Equal(expected, QqBotPlugin.LooksLikeOpenId(value));
    }
}
