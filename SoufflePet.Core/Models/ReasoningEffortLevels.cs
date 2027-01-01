// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Microsoft.Extensions.AI;

namespace SoufflePet.Core.Models;

/// <summary>
/// 推理强度的取值与 SDK 映射：设置、DTO 与 RPC 统一使用 <c>low / high / max</c> 三档，
/// 请求时映射到 <see cref="ReasoningEffort" />（最高档对应 SDK 的 ExtraHigh）。
/// </summary>
public static class ReasoningEffortLevels
{
    public const string Low = "low";
    public const string High = "high";
    public const string Max = "max";
    public const string Default = High;

    /// <summary>规范化配置值：去掉首尾空白与大小写差异，未知值回落到默认档（高）。</summary>
    public static string Normalize(string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        return normalized is Low or High or Max ? normalized : Default;
    }

    /// <summary>是否为允许的三档之一（用于校验来自界面的输入）。</summary>
    public static bool IsValid(string? value) =>
        (value ?? string.Empty).Trim().ToLowerInvariant() is Low or High or Max;

    /// <summary>把配置值映射成请求使用的 SDK 推理强度。</summary>
    public static ReasoningEffort ToSdk(string? value) => Normalize(value) switch
    {
        Low => ReasoningEffort.Low,
        Max => ReasoningEffort.ExtraHigh,
        _ => ReasoningEffort.High
    };
}
