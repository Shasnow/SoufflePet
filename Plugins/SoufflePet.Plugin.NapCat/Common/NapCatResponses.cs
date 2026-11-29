// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Plugins.NapCat.Common;

/// <summary>OneBot action 响应的统一解包：data 可能是对象或数组，message_id 可能缺失。</summary>
internal static class NapCatResponses
{
    /// <summary>从响应里取对象形式的 data；没有或类型不符时返回 false。</summary>
    public static bool TryGetData(JsonElement response, out JsonElement data)
    {
        if (response.ValueKind == JsonValueKind.Object
            && response.TryGetProperty("data", out data)
            && data.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        data = default;
        return false;
    }

    /// <summary>从响应里取数组形式的 data；没有或类型不符时返回 false。</summary>
    public static bool TryGetDataArray(JsonElement response, out JsonElement data)
    {
        if (response.ValueKind == JsonValueKind.Object
            && response.TryGetProperty("data", out data)
            && data.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        data = default;
        return false;
    }

    /// <summary>取发送响应里的 message_id；没有时返回 null。</summary>
    public static string? GetSentMessageId(JsonElement response)
        => TryGetData(response, out var data) ? PluginJson.GetString(data, "message_id") : null;
}
