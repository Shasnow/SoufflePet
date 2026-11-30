// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SoufflePet.Core.Infrastructure;

/// <summary>
/// 序列化预设。不同存储格式的命名策略与忽略规则**刻意保持独立**，不要互相合并：
/// 会话索引使用 camelCase，长期记忆/统计使用 PascalCase，JSONL 行使用 PascalCase 且忽略 null。
/// </summary>
public static class SouffleJson
{
    /// <summary>会话索引：camelCase、缩进、忽略 null、中文不转义。</summary>
    public static readonly JsonSerializerOptions StoreCamelCase = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>长期记忆档案：PascalCase、缩进、中文不转义。</summary>
    public static readonly JsonSerializerOptions DocumentPascal = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>JSONL 行：PascalCase、中文不转义、忽略 null。</summary>
    public static readonly JsonSerializerOptions LinePascal = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>紧凑统计：沿用 System.Text.Json 默认命名与编码。</summary>
    public static readonly JsonSerializerOptions CompactPascal = new();
}
