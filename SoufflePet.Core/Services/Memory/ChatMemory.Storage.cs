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

/// <summary>落盘格式、diff 文件与档案加载/保存。</summary>
public sealed partial class ChatMemory
{
    private MemoryTurn ToMemoryTurn(Turn turn) => new(
        turn.Time, turn.Role, turn.Text, turn.CallId, turn.ToolName, turn.Arguments, turn.Result,
        turn.Reasoning, turn.Display, turn.IsPlatformNotice, turn.RequestText,
        turn.InputTokens, turn.OutputTokens, turn.CachedInputTokens, turn.Model, turn.Label,
        turn.DiffFile is { Length: > 0 } file ? LoadDiffFile(file) : null);

    /// <summary>把完整 diff 写到会话目录的 <c>diffs/</c>，返回 JSONL 里保存的文件名（调用方须持有锁）。</summary>
    private string? SaveDiffFileLocked(IReadOnlyList<ChatFileDiffState> diffs)
    {
        try
        {
            EnsureDirectory();
            var directory = Path.Combine(_root, "diffs");
            Directory.CreateDirectory(directory);
            var name = $"{Guid.NewGuid():N}.json";
            File.WriteAllText(Path.Combine(directory, name), JsonSerializer.Serialize(diffs, SouffleJson.LinePascal));
            return name;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "save conversation diff failed");
            return null;
        }
    }

    /// <summary>按文件名加载 diff；文件缺失或损坏时当作没有 diff，不影响会话恢复。</summary>
    private IReadOnlyList<ChatFileDiffState>? LoadDiffFile(string fileName)
    {
        try
        {
            // 文件名来自会话文件，按不可信输入处理，禁止路径穿越
            if (fileName != Path.GetFileName(fileName)
                || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return null;

            var path = Path.Combine(_root, "diffs", fileName);
            if (!File.Exists(path)) return null;

            return JsonSerializer.Deserialize<List<ChatFileDiffState>>(File.ReadAllText(path), SouffleJson.LinePascal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Logger.Warning(ex, "load conversation diff failed file={File}", fileName);
            return null;
        }
    }

    private void LoadTurns()
    {
        try
        {
            if (!File.Exists(_conversationsPath)) return;

            var lines = File.ReadLines(_conversationsPath)
                .Where(line => !string.IsNullOrWhiteSpace(line))
                .TakeLast(MaxTurnsInMemory);

            foreach (var line in lines)
            {
                try
                {
                    var turn = JsonSerializer.Deserialize<Turn>(line, SouffleJson.LinePascal);
                    if (turn is { Text: { Length: > 0 } }) _turns.Add(turn);
                }
                catch (JsonException)
                {
                    // 跳过损坏行，不让一条坏记录导致整个记忆失效
                }
            }

            Logger.Debug("conversation loaded turns={Count}", _turns.Count);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "load conversations failed");
        }
    }

    private void LoadProfile()
    {
        try
        {
            if (!File.Exists(_profilePath)) return;

            var entries = JsonSerializer.Deserialize<List<MemoryEntry>>(File.ReadAllText(_profilePath), SouffleJson.DocumentPascal);
            if (entries is null) return;

            _profile =
            [
                .. entries
                    .Where(e => !string.IsNullOrWhiteSpace(e.Key))
                    .OrderByDescending(e => e.UpdatedAt)
                    .Take(MaxProfileEntries)
            ];
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "load profile failed");
        }
    }

    /// <summary>
    /// 落盘用户档案。多会话共享同一个 memory.json 时，<paramref name="merge" /> 先把磁盘上
    /// 其他会话刚写入的条目合并进来（同键以本实例为准），避免后写的会话覆盖先写的记忆；
    /// <paramref name="excludeKeys" /> 里的键（如改名前的旧键）不参与合并；
    /// 删除走 merge: false，确保删除结果就是最终结果。
    /// </summary>
    private void SaveProfile(bool merge, IReadOnlyCollection<string>? excludeKeys = null)
    {
        try
        {
            if (merge && File.Exists(_profilePath))
            {
                var onDisk = JsonSerializer.Deserialize<List<MemoryEntry>>(
                    File.ReadAllText(_profilePath), SouffleJson.DocumentPascal);
                if (onDisk is { Count: > 0 })
                {
                    var keys = _profile.Select(e => e.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var excluded = excludeKeys is { Count: > 0 }
                        ? excludeKeys.ToHashSet(StringComparer.OrdinalIgnoreCase)
                        : null;
                    _profile.AddRange(onDisk.Where(e =>
                        !string.IsNullOrWhiteSpace(e.Key)
                        && !keys.Contains(e.Key)
                        && (excluded is null || !excluded.Contains(e.Key))));
                    if (_profile.Count > MaxProfileEntries)
                    {
                        _profile = _profile
                            .OrderByDescending(e => e.UpdatedAt)
                            .Take(MaxProfileEntries)
                            .ToList();
                    }
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_profilePath)!);
            File.WriteAllText(_profilePath, JsonSerializer.Serialize(_profile, SouffleJson.DocumentPascal));
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "save profile failed");
        }
    }

    private static bool IsUserRole(string role) =>
        string.Equals(role, UserRole, StringComparison.OrdinalIgnoreCase);

    private static bool IsToolRole(string role) =>
        string.Equals(role, ToolRole, StringComparison.OrdinalIgnoreCase);

    private static string RoleLabel(string role) =>
        IsUserRole(role) ? "用户" : IsToolRole(role) ? "工具" : "你";

    /// <summary>中文按 2-gram 切分，英文/数字按连续词切分；零依赖，够用且召回稳定。</summary>
    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var word = new StringBuilder();
        var cjkRun = new StringBuilder();

        void FlushCjk()
        {
            if (cjkRun.Length == 1) tokens.Add(cjkRun.ToString());
            else
                for (var i = 0; i + 1 < cjkRun.Length; i++)
                    tokens.Add(cjkRun.ToString(i, 2));
            cjkRun.Clear();
        }

        void FlushWord()
        {
            if (word.Length == 0) return;
            tokens.Add(word.ToString().ToLowerInvariant());
            word.Clear();
        }

        foreach (var ch in text)
        {
            if (IsCjk(ch))
            {
                FlushWord();
                cjkRun.Append(ch);
            }
            else if (char.IsLetterOrDigit(ch) || ch == '_')
            {
                FlushCjk();
                word.Append(ch);
            }
            else
            {
                FlushCjk();
                FlushWord();
            }
        }

        FlushCjk();
        FlushWord();
        return tokens;
    }

    private static bool IsCjk(char ch) =>
        ch is >= '\u4E00' and <= '\u9FFF'
            or >= '\u3400' and <= '\u4DBF'
            or >= '\uF900' and <= '\uFAFF';

}
