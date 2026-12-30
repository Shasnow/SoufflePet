// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Text.Json;
using SoufflePet.Plugins.QqBot.Transport;

namespace SoufflePet.Plugins.QqBot;

/// <summary>入群申请的自动审批结论。</summary>
internal enum QqJoinDecision
{
    Approve,
    Reject,
    LeaveToManual,
}

/// <summary>入群申请的关键词判定与验证消息提取，纯逻辑便于单独测试。</summary>
internal static class QqJoinApproval
{
    /// <summary>
    /// 拒绝关键词优先；同意关键词为空时默认同意；配置了同意关键词但未命中时留给管理员手动审批。
    /// </summary>
    public static QqJoinDecision Evaluate(
        string? comment,
        IReadOnlyList<string> approveKeywords,
        IReadOnlyList<string> rejectKeywords)
    {
        var text = comment ?? string.Empty;
        if (ContainsAny(text, rejectKeywords)) return QqJoinDecision.Reject;
        if (approveKeywords.Count == 0) return QqJoinDecision.Approve;
        return ContainsAny(text, approveKeywords) ? QqJoinDecision.Approve : QqJoinDecision.LeaveToManual;
    }

    public static bool ContainsAny(string text, IReadOnlyList<string> keywords)
    {
        foreach (var keyword in keywords)
        {
            if (string.IsNullOrWhiteSpace(keyword)) continue;
            if (text.Contains(keyword.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>事件是否已由平台自动审批策略通过；此时无需再次调用审批接口。</summary>
    public static bool IsAutoApproved(JsonElement data)
        => data.ValueKind == JsonValueKind.Object
           && data.TryGetProperty("auto_approved", out var autoApproved)
           && autoApproved.ValueKind == JsonValueKind.Object;

    /// <summary>
    /// 提取用于关键词匹配的申请说明：优先验证消息；问答验证时拼接各题答案。
    /// </summary>
    public static string ExtractComment(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return string.Empty;
        if (!data.TryGetProperty("verify_info", out var verify) || verify.ValueKind != JsonValueKind.Object)
            return string.Empty;

        var message = QqJson.GetString(verify, "verify_message")?.Trim();
        if (!string.IsNullOrEmpty(message)) return message;

        if (!verify.TryGetProperty("review_qa_list", out var list) || list.ValueKind != JsonValueKind.Array)
            return string.Empty;

        var answers = new List<string>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var answer = QqJson.GetString(item, "answer")?.Trim();
            if (!string.IsNullOrEmpty(answer)) answers.Add(answer);
        }

        return string.Join(" ", answers);
    }
}

/// <summary>近期已处理申请 id 的有界集合，用于跳过重复推送的入群申请事件。</summary>
internal sealed class QqRecentIdSet
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<string>> _nodes = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new();
    private readonly int _capacity;

    public QqRecentIdSet(int capacity)
    {
        _capacity = Math.Max(1, capacity);
    }

    public bool TryAdd(string id)
    {
        lock (_gate)
        {
            if (_nodes.ContainsKey(id)) return false;
            _nodes[id] = _order.AddLast(id);
            while (_nodes.Count > _capacity && _order.First is { } first)
            {
                _order.RemoveFirst();
                _nodes.Remove(first.Value);
            }

            return true;
        }
    }

    public void Remove(string id)
    {
        lock (_gate)
        {
            if (_nodes.Remove(id, out var node)) _order.Remove(node);
        }
    }
}
