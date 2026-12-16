// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;

namespace SoufflePet.Core.Services.Memory;

/// <summary>落盘格式、diff 文件与档案加载/保存。</summary>
public sealed partial class ChatMemory
{
    private MemoryTurn ToMemoryTurn(Turn turn) => new(
        turn.Time, turn.Role, turn.Text, turn.CallId, turn.ToolName, turn.Arguments, turn.Result,
        turn.Reasoning, turn.Display, turn.IsPlatformNotice, turn.RequestText,
        turn.InputTokens, turn.OutputTokens, turn.CachedInputTokens, turn.Model, turn.Label,
        turn.DiffFile is { Length: > 0 } file ? LoadDiffFile(file) : null, turn.Ref);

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

    /// <summary>分页读取结果：一页轮次记录，以及该方向上是否还有更早内容。</summary>
    public readonly record struct TurnPage(IReadOnlyList<MemoryTurn> Turns, bool HasMore);

    /// <summary>
    /// 逐行流式读取 <c>conversation.jsonl</c>：不把整份历史留在内存里，
    /// 供按需分页与按时间范围检索使用。损坏行直接跳过；文件无法打开或读取中断时
    /// 记录警告并返回已读到的部分，避免一次临时 IO 错误让会话打不开或回滚停在半重建状态。
    /// </summary>
    private IEnumerable<Turn> ReadTurnLines(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_conversationsPath)) yield break;

        if (!TryOpenTurnFile(out var stream, out var reader)) yield break;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var line = ReadLineSafe(reader!, out var readFailed);
                if (readFailed || line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                Turn? turn = null;
                try
                {
                    turn = JsonSerializer.Deserialize<Turn>(line, SouffleJson.LinePascal);
                }
                catch (JsonException)
                {
                    // 跳过损坏行，不让一条坏记录导致整页读取失败
                }

                if (turn is { Text.Length: > 0 }) yield return turn;
            }
        }
        finally
        {
            reader?.Dispose();
            stream?.Dispose();
        }
    }

    private bool TryOpenTurnFile(out FileStream? stream, out StreamReader? reader)
    {
        stream = null;
        reader = null;
        try
        {
            // 与写入方共享读写：翻页时宿主可能仍在追加本轮记录
            var file = new FileStream(
                _conversationsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream = file;
            reader = new StreamReader(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "open conversations failed path={Path}", _conversationsPath);
            reader?.Dispose();
            stream?.Dispose();
            reader = null;
            stream = null;
            return false;
        }
    }

    private string? ReadLineSafe(StreamReader reader, out bool failed)
    {
        try
        {
            failed = false;
            return reader.ReadLine();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "read conversations failed path={Path}", _conversationsPath);
            failed = true;
            return null;
        }
    }

    /// <summary>
    /// 读取最近 <paramref name="maxUserTurns" /> 个用户轮（不足时返回全部），
    /// 并额外用 <paramref name="maxEntries" /> 限制条目数，避免工具链特别长的轮次撑爆内存。
    /// <paramref name="maxUserTurns" /> 为 <see cref="int.MaxValue" /> 时只受条目数限制。
    /// </summary>
    public TurnPage ReadRecentTurns(
        int maxUserTurns,
        int maxEntries,
        bool includeTools = true,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (maxEntries <= 0) return new TurnPage([], false);

            var window = new List<Turn>();
            var hasMore = false;
            foreach (var turn in ReadTurnLines(cancellationToken))
            {
                window.Add(turn);
                while (window.Count > maxEntries)
                {
                    window.RemoveAt(0);
                    hasMore = true;
                }
            }

            // 按用户轮截断：从队首删到刚移除一个用户轮，保证一页从提问开始
            var userTurns = window.Count(turn => IsUserRole(turn.Role));
            while (userTurns > maxUserTurns && window.Count > 0)
            {
                var removedUser = IsUserRole(window[0].Role);
                window.RemoveAt(0);
                hasMore = true;
                if (removedUser) userTurns--;
            }

            // 条目上限可能把一轮截成半截：页内还有别的提问时继续裁到用户轮边界
            while (window.Count > 1
                   && !IsUserRole(window[0].Role)
                   && window.Skip(1).Any(turn => IsUserRole(turn.Role)))
            {
                window.RemoveAt(0);
                hasMore = true;
            }

            return new TurnPage(Project(window, includeTools), hasMore);
        }
    }

    /// <summary>
    /// 读取 <paramref name="cursor" /> 之前最近的一页轮次记录，页首对齐到用户轮。
    /// <see cref="TurnPage.HasMore" /> 表示该页之外是否还有更早记录。
    /// </summary>
    public TurnPage ReadTurnsBefore(
        DateTimeOffset cursor,
        int maxEntries,
        bool includeTools = true,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (maxEntries <= 0) return new TurnPage([], false);

            var window = new List<Turn>();
            var hasMore = false;
            foreach (var turn in ReadTurnLines(cancellationToken))
            {
                if (turn.Time >= cursor) continue;
                window.Add(turn);
                while (window.Count > maxEntries)
                {
                    window.RemoveAt(0);
                    hasMore = true;
                }
            }

            // 页首对齐用户轮；整页都属于同一轮时保留原样，避免返回空页让游标无法前进
            while (window.Count > 1
                   && !IsUserRole(window[0].Role)
                   && window.Skip(1).Any(turn => IsUserRole(turn.Role)))
            {
                window.RemoveAt(0);
                hasMore = true;
            }

            return new TurnPage(Project(window, includeTools), hasMore);
        }
    }

    private IReadOnlyList<MemoryTurn> Project(List<Turn> window, bool includeTools) =>
        [.. window.Where(turn => includeTools || !IsToolRole(turn.Role)).Select(ToMemoryTurn)];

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

}
