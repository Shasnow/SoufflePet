// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Serilog;

namespace SoufflePet.Core.Services.Memory;

/// <summary>档案记忆的写入、召回与 BM25 检索。</summary>
public sealed partial class ChatMemory
{
    /// <summary>写入/覆盖一条档案；value 为空等同于删除。</summary>
    public string Remember(string key, string value)
    {
        if (!Enabled) return "长期记忆已在设置里关闭，这条没有保存。";

        key = key.Trim();
        value = value.Trim();
        if (key.Length == 0) return "记忆的键不能为空。";
        if (key.Length > 30) key = key[..30];
        if (value.Length == 0) return Forget(key);

        lock (_gate)
        {
            var existing = _profile.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Value = value;
                existing.UpdatedAt = DateTimeOffset.Now;
            }
            else
            {
                _profile.Add(new MemoryEntry { Key = key, Value = value, UpdatedAt = DateTimeOffset.Now });
                if (_profile.Count > MaxProfileEntries)
                {
                    _profile = _profile
                        .OrderByDescending(e => e.UpdatedAt)
                        .Take(MaxProfileEntries)
                        .ToList();
                }
            }

            SaveProfile(merge: true);
        }

        return $"已记住：{key} = {value}";
    }

    /// <summary>删除一条档案；不存在时如实返回。</summary>
    public string Forget(string key)
    {
        if (!Enabled) return "长期记忆已在设置里关闭。";

        key = key.Trim();
        if (key.Length == 0) return "记忆的键不能为空。";

        lock (_gate)
        {
            var removed = _profile.RemoveAll(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return $"没有找到记忆：{key}";
            SaveProfile(merge: false);
        }

        return $"已删除记忆：{key}";
    }

    /// <summary>按关键词检索历史对话，返回给模型看的文本。</summary>
    /// <param name="exclude">已随当前请求发给模型的文本，不参与检索（通常是最近几轮）。</param>
    public string Recall(string query, IReadOnlyCollection<string>? exclude = null)
    {
        if (!Enabled) return "长期记忆已在设置里关闭。";

        var results = Search(query, exclude);
        if (results.Count == 0) return $"没有找到与「{query}」相关的历史对话。";

        var builder = new StringBuilder();
        foreach (var turn in results)
        {
            builder.Append("- [")
                .Append(turn.Time.ToString("yyyy-MM-dd HH:mm"))
                .Append("] ")
                .Append(RoleLabel(turn.Role))
                .Append('：')
                .AppendLine(turn.Text);
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// 把「记忆系统」块追加到系统提示词：长期记忆档案与 recall 使用说明。
    /// 内容只在 remember / forget 后变化，属于半静态内容，放在系统提示词里不会随每轮提问抖动，能保住前缀缓存。
    /// 关闭记忆时整块不追加；档案只影响长期记忆部分，使用说明照常注入。
    /// </summary>
    public void BuildMemoryBlock(StringBuilder builder)
    {
        if (!Enabled) return;

        List<string> profileLines;
        lock (_gate)
        {
            profileLines =
            [
                .. _profile
                    .OrderByDescending(e => e.UpdatedAt)
                    .Select(e => $"- {e.Key}：{e.Value}")
            ];
        }

        if (profileLines.Count == 0) return;

        builder.AppendLine();
        builder.AppendLine("## 记忆系统");
        builder.AppendLine();
        builder.AppendLine("使用 remember/forget 命令来 记住/遗忘 记忆，记忆跨会话共享；需要回顾更早的对话时，调用 recall 工具按关键词检索本会话的历史记录。以下是之前对话里记忆的信息，回答时可以自然使用，不要生硬复述。");
        builder.AppendLine();
        builder.AppendLine("### 长期记忆：");
        builder.AppendLine();
        foreach (var line in profileLines) builder.AppendLine(line);
    }

    private List<MemoryTurn> Search(string? query, IReadOnlyCollection<string>? exclude = null)
    {
        var results = new List<MemoryTurn>();
        if (!Enabled || string.IsNullOrWhiteSpace(query)) return results;

        var queryTokens = Tokenize(query).Distinct(StringComparer.Ordinal).ToArray();
        if (queryTokens.Length == 0) return results;

        // 已在当前上下文里的内容不参与检索，避免模型调用 recall 时拿回刚看过的内容
        HashSet<string>? excluded = exclude is { Count: > 0 }
            ? [.. exclude.Select(text => text.Trim())]
            : null;

        lock (_gate)
        {
            var count = _turns.Count;
            if (count == 0) return results;

            var documentFrequency = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var turn in _turns)
            {
                turn.EnsureTokens();
                foreach (var term in turn.Tokens.Distinct(StringComparer.Ordinal))
                    documentFrequency[term] = documentFrequency.GetValueOrDefault(term) + 1;
            }

            var averageLength = _turns.Average(t => t.Tokens.Length);
            if (averageLength <= 0) return results;

            var scored = new List<(Turn Turn, double Score)>(count);
            foreach (var turn in _turns)
            {
                // 检索不带工具调用与工具结果：它们只是过程的中间产物，不是「回忆」的内容
                if (IsToolRole(turn.Role)) continue;
                if (excluded is not null && excluded.Contains(turn.Text)) continue;

                var frequencies = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var term in turn.Tokens)
                    frequencies[term] = frequencies.GetValueOrDefault(term) + 1;

                double score = 0;
                foreach (var term in queryTokens)
                {
                    if (!frequencies.TryGetValue(term, out var frequency)) continue;
                    var idf = Math.Log(1 + (count - documentFrequency[term] + 0.5) / (documentFrequency[term] + 0.5));
                    score += idf * frequency * (Bm25K1 + 1)
                             / (frequency + Bm25K1 * (1 - Bm25B + Bm25B * turn.Tokens.Length / averageLength));
                }

                if (score > 0) scored.Add((turn, score));
            }

            if (scored.Count == 0) return results;

            // 相对阈值：只保留接近最佳命中的几条，避免返回弱相关的结果
            var best = scored.Max(s => s.Score);
            foreach (var item in scored
                         .Where(s => s.Score >= best * 0.5)
                         .OrderByDescending(s => s.Score)
                         .Take(SearchTopK))
                results.Add(new MemoryTurn(item.Turn.Time, item.Turn.Role, item.Turn.Text));
        }

        return results;
    }
}
