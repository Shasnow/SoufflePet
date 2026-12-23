// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text;
using System.Text.Json;
using Serilog;

namespace SoufflePet.Core.Services.Tools;

/// <summary>
/// 会话目录下 <c>checkpoints/</c> 的读取、裁剪与回滚。每个用户轮次开始都会创建一个检查点
/// （记录轮次边界与懒记录的文件快照）；回滚目标统一是「该轮提问之前」，对话与文件一起还原。
/// </summary>
internal static class SessionCheckpoints
{
    private static readonly ILogger Logger = Log.ForContext(typeof(SessionCheckpoints));

    /// <summary>每个会话保留的检查点数。</summary>
    public const int MaxRetained = 50;

    /// <summary>检查点目录名（相对会话目录）。</summary>
    internal const string RootDirectoryName = "checkpoints";

    /// <summary>单个检查点的清单文件名。</summary>
    internal const string ManifestFileName = "manifest.json";

    /// <summary>检查点内快照文件所在子目录名。</summary>
    internal const string BlobDirectoryName = "files";

    /// <summary>读取会话下全部检查点，按 id（即时间）倒序；损坏或缺少清单的目录静默跳过。</summary>
    public static IReadOnlyList<StoredCheckpoint> Load(string sessionDirectory)
    {
        var root = Path.Combine(sessionDirectory, RootDirectoryName);
        if (!Directory.Exists(root)) return [];

        var result = new List<StoredCheckpoint>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            try
            {
                var manifestPath = Path.Combine(directory, ManifestFileName);
                if (!File.Exists(manifestPath)) continue;

                var manifest = JsonSerializer.Deserialize<CheckpointManifest>(
                    File.ReadAllText(manifestPath), SouffleJson.DocumentPascal);
                if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id)) continue;
                result.Add(new StoredCheckpoint(manifest.Id, directory, manifest));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Logger.Warning(ex, "load checkpoint failed directory={Directory}", directory);
            }
        }

        return [.. result.OrderByDescending(checkpoint => checkpoint.Id, StringComparer.Ordinal)];
    }

    /// <summary>按用户消息时间找到对应的轮次检查点；旧会话或已经被裁剪时返回 null。</summary>
    public static StoredCheckpoint? FindByTurnTime(string sessionDirectory, DateTimeOffset turnTime) =>
        Load(sessionDirectory).FirstOrDefault(checkpoint =>
            checkpoint.Manifest.TurnTime == turnTime);

    /// <summary>可回滚的检查点（带轮次时间），按时间倒序；旧版本生成、缺少 TurnTime 的检查点不列入。</summary>
    public static IReadOnlyList<StoredCheckpoint> LoadRollbackable(string sessionDirectory) =>
        [.. Load(sessionDirectory).Where(checkpoint => checkpoint.Manifest.TurnTime is not null)];

    /// <summary>
    /// 只保留 <paramref name="boundary" /> 之前（不含该轮）的检查点：回滚会截断目标轮及之后的对话，
    /// 这些轮次的检查点已经无对话可回滚，留着只会在命令面板里变成「该轮提问已不可用」。
    /// </summary>
    public static void DropFromTurnTime(string sessionDirectory, DateTimeOffset boundary)
    {
        var removable = LoadRollbackable(sessionDirectory)
            .Where(checkpoint => checkpoint.Manifest.TurnTime >= boundary)
            .ToList();
        if (removable.Count == 0) return;

        foreach (var checkpoint in removable)
        {
            try
            {
                // 旧版本生成、缺少 TurnTime 的检查点比较结果为 null，不会进入上面的列表，保持不动
                Directory.Delete(checkpoint.Directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warning(ex, "drop rolled back checkpoint failed directory={Directory}",
                    checkpoint.Directory);
            }
        }
    }

    /// <summary>
    /// 删除会话的全部检查点（<c>/clear</c> 时与上下文一起清空）：清空上下文后这些轮次的回滚已无意义，
    /// 留着只会在命令面板里变成「该轮提问已不可用」。目录不存在时静默返回。
    /// </summary>
    public static void Clear(string sessionDirectory)
    {
        var root = Path.Combine(sessionDirectory, RootDirectoryName);
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "clear checkpoints failed directory={Directory}", root);
        }
    }

    /// <summary>
    /// 回滚到 <paramref name="checkpointId" /> 那一轮开始之前（撤销该轮及之后的所有文件改动）；
    /// id 为空时取最近一个检查点。<paramref name="fullPath" /> 非空时只回滚该文件。
    /// </summary>
    public static CheckpointRestoreResult Restore(
        string sessionDirectory,
        string? checkpointId,
        string? fullPath,
        CancellationToken cancellationToken)
    {
        var checkpoints = Load(sessionDirectory);
        if (checkpoints.Count == 0)
            return Skipped("当前会话还没有文件检查点，没有可回滚的内容。");

        var targetIndex = ResolveTargetIndex(checkpoints, checkpointId);
        if (targetIndex < 0)
            return Skipped($"没有找到检查点 {checkpointId}，可先执行 /rollback 查看。");

        var target = checkpoints[targetIndex];
        var entries = SelectEntries(checkpoints, targetIndex, fullPath);
        if (entries.Count == 0)
        {
            return fullPath is { Length: > 0 }
                ? Skipped($"文件 {fullPath} 在检查点 {target.Id} 及之后的轮次中没有改动记录，未做回滚。")
                : Skipped($"检查点 {target.Id} 没有记录任何文件，未做回滚。");
        }

        var restored = new List<string>();
        var deleted = new List<string>();
        var failures = new List<string>();
        foreach (var (path, entry) in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryReadChange(path, entry, failures, out var before, out var after)) continue;
            if (IsUnchanged(before, after)) continue;
            ApplyChange(path, after, restored, deleted, failures);
        }

        return new CheckpointRestoreResult(target.Id, target.Manifest.TurnTime, restored, deleted, failures);
    }

    /// <summary>把检查点列表转成文本：只展示最近若干个检查点与少量文件路径。</summary>
    public static string FormatList(
        IReadOnlyList<StoredCheckpoint> checkpoints,
        int maxCheckpoints = 10,
        int maxFiles = 5)
    {
        if (checkpoints.Count == 0)
            return "当前会话还没有检查点：开始一轮对话后才会生成。";

        var builder = new StringBuilder($"当前会话共有 {checkpoints.Count} 个检查点（最新在前）：");
        foreach (var checkpoint in checkpoints.Take(maxCheckpoints))
        {
            builder.Append("\n- id=").Append(checkpoint.Id)
                .Append(" 时间=").Append(checkpoint.Manifest.TurnTime?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "时间未知")
                .Append(" 文件=").Append(checkpoint.Manifest.Files.Count);

            foreach (var file in checkpoint.Manifest.Files.Take(maxFiles))
            {
                builder.Append("\n  - ").Append(file.Path)
                    .Append(file.Existed ? "（改动前已存在）" : "（本轮新建）");
            }

            if (checkpoint.Manifest.Files.Count > maxFiles)
                builder.Append("\n  - …（另有 ").Append(checkpoint.Manifest.Files.Count - maxFiles).Append(" 个文件）");
        }

        if (checkpoints.Count > maxCheckpoints)
            builder.Append("\n…（另有 ").Append(checkpoints.Count - maxCheckpoints).Append(" 个更早的检查点）");
        return builder.ToString();
    }

    /// <summary>
    /// 给斜杠命令用的人类可读列表：带从 1 开始的编号（1 = 最新），便于 <c>/rollback 2</c> 这种写法。
    /// 与 <see cref="FormatList" /> 不同，这里不夹带文件路径，只给命令使用者挑目标。
    /// </summary>
    public static string FormatCommandList(IReadOnlyList<StoredCheckpoint> checkpoints, int maxCheckpoints = 20)
    {
        if (checkpoints.Count == 0)
            return "当前会话还没有检查点：开始一轮对话后才会生成。";

        var builder = new StringBuilder($"当前会话共有 {checkpoints.Count} 个检查点（编号 1 是最新的一轮）：");
        var shown = Math.Min(checkpoints.Count, maxCheckpoints);
        for (var index = 0; index < shown; index++)
        {
            var checkpoint = checkpoints[index];
            builder.Append("\n  ").Append(index + 1).Append(". ")
                .Append(checkpoint.Manifest.TurnTime?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "时间未知")
                .Append(" · ").Append(checkpoint.Manifest.Files.Count).Append(" 个文件");
        }

        if (checkpoints.Count > shown)
            builder.Append("\n  …（另有 ").Append(checkpoints.Count - shown)
                .Append(" 个更早的检查点，编号继续递增；也可以 /rollback <检查点id>）");

        builder.Append("\n用法：/rollback 1 回滚到该轮提问之前（对话与文件一起还原）");
        return builder.ToString();
    }

    /// <summary>
    /// 把回滚结果转成给人看的文本：只回报文件数量，失败时列出原因。
    /// <paramref name="ordinal" /> 非空时按「第 N 个检查点」表述（命令路径），否则用检查点 id（工具路径）。
    /// </summary>
    public static string FormatRestore(CheckpointRestoreResult result, string? path, int? ordinal = null)
    {
        if (result.CheckpointId is null) return result.SkippedReason ?? "没有可回滚的检查点。";

        var builder = new StringBuilder();
        if (path is { Length: > 0 })
            builder.Append("已把文件 ").Append(path).Append(" 回滚到检查点 ");
        else if (ordinal is { } number)
            builder.Append("已回滚到第 ").Append(number).Append(" 个检查点（");
        else
            builder.Append("已回滚到检查点 ");

        if (path is { Length: > 0 } || ordinal is null)
            builder.Append(result.CheckpointId).Append("（");

        builder.Append(result.TurnTime?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "时间未知")
            .Append("）之前：还原 ").Append(result.Restored.Count).Append(" 个文件，删除 ")
            .Append(result.Deleted.Count).Append(" 个文件。");

        if (!result.Changed) builder.Append("\n文件内容没有变化。");
        if (result.Failures.Count > 0)
        {
            builder.Append("\n失败 ").Append(result.Failures.Count).Append(" 个文件：");
            foreach (var failure in result.Failures.Take(10)) builder.Append("\n- ").Append(failure);
            if (result.Failures.Count > 10)
                builder.Append("\n- …（另有 ").Append(result.Failures.Count - 10).Append(" 个）");
        }

        return builder.ToString();
    }

    /// <summary>定位目标检查点下标；未指定 id 时取最新一个，找不到返回 -1。</summary>
    private static int ResolveTargetIndex(IReadOnlyList<StoredCheckpoint> checkpoints, string? checkpointId)
    {
        if (checkpointId is not { Length: > 0 }) return 0;

        for (var i = 0; i < checkpoints.Count; i++)
        {
            if (string.Equals(checkpoints[i].Id, checkpointId, StringComparison.Ordinal)) return i;
        }

        return -1;
    }

    /// <summary>
    /// 选区 = 目标检查点到最新检查点。对每个路径取选区中最旧（最接近目标）的记录，
    /// 该记录就是目标轮开始前的状态，之后各轮的记录都由它覆盖。
    /// </summary>
    private static Dictionary<string, (CheckpointFile File, string Directory)> SelectEntries(
        IReadOnlyList<StoredCheckpoint> checkpoints,
        int targetIndex,
        string? fullPath)
    {
        var entries = new Dictionary<string, (CheckpointFile File, string Directory)>(StringComparer.OrdinalIgnoreCase);
        for (var i = targetIndex; i >= 0; i--)
        {
            foreach (var file in checkpoints[i].Manifest.Files)
            {
                if (fullPath is { Length: > 0 }
                    && !string.Equals(file.Path, fullPath, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!entries.ContainsKey(file.Path)) entries[file.Path] = (file, checkpoints[i].Directory);
            }
        }

        return entries;
    }

    /// <summary>读取文件当前字节与检查点快照字节；任一步失败都记入 failures 并返回 false。</summary>
    private static bool TryReadChange(
        string path,
        (CheckpointFile File, string Directory) entry,
        List<string> failures,
        out byte[]? before,
        out byte[]? after)
    {
        before = null;
        after = null;

        if (File.Exists(path))
        {
            try
            {
                before = File.ReadAllBytes(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add($"{path}: {ex.Message}");
                return false;
            }
        }

        if (!entry.File.Existed) return true;

        if (string.IsNullOrWhiteSpace(entry.File.Blob)
            || ReadBlob(entry.Directory, entry.File.Blob) is not { } blob)
        {
            failures.Add($"{path}: 检查点快照缺失");
            return false;
        }

        after = blob;
        return true;
    }

    /// <summary>回滚前后一致（或文件已经不存在且本就不该存在）时无需写入。</summary>
    private static bool IsUnchanged(byte[]? before, byte[]? after) =>
        before is null && after is null
        || before is not null && after is not null && before.AsSpan().SequenceEqual(after);

    private static void ApplyChange(
        string path,
        byte[]? after,
        List<string> restored,
        List<string> deleted,
        List<string> failures)
    {
        try
        {
            if (after is null)
            {
                if (File.Exists(path)) File.Delete(path);
                deleted.Add(path);
            }
            else
            {
                SouffleFileIo.WriteBytesAtomic(path, after);
                restored.Add(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            failures.Add($"{path}: {ex.Message}");
        }
    }

    private static byte[]? ReadBlob(string directory, string blob)
    {
        try
        {
            var path = Path.GetFullPath(Path.Combine(directory, blob.Replace('/', Path.DirectorySeparatorChar)));
            var root = Path.GetFullPath(directory);
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            Logger.Warning(ex, "read checkpoint blob failed directory={Directory} blob={Blob}", directory, blob);
            return null;
        }
    }

    private static CheckpointRestoreResult Skipped(string reason) =>
        new(null, null, [], [], [], reason);
}
