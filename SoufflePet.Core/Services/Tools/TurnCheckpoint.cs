// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;
using Serilog;

namespace SoufflePet.Core.Services.Tools;

/// <summary>
/// 一轮对话的文件检查点：编辑工具第一次改文件前创建，把每个文件改动前的原始字节快照到
/// 会话目录的 <c>checkpoints/&lt;id&gt;/</c> 下。同一轮内的多个文件共用一个检查点。
/// </summary>
internal sealed class TurnCheckpoint(string sessionDirectory, DateTimeOffset createdAt)
{
    private static readonly ILogger Logger = Log.ForContext<TurnCheckpoint>();

    private readonly Lock _gate = new();
    private readonly HashSet<string> _recorded = new(StringComparer.OrdinalIgnoreCase);
    private string? _directory;
    private CheckpointManifest? _manifest;

    /// <summary>检查点 id；本轮还没有文件改动时为 null。</summary>
    public string? Id
    {
        get
        {
            lock (_gate) return _manifest?.Id;
        }
    }

    /// <summary>在文件被改动前记录其当前状态；同一轮内同一路径只记录一次。</summary>
    public void Record(string fullPath)
    {
        try
        {
            lock (_gate)
            {
                if (!_recorded.Add(fullPath)) return;

                EnsureCreatedLocked();
                var existed = File.Exists(fullPath);
                var blob = existed ? SaveBlobLocked(fullPath) : null;
                _manifest!.Files.Add(new CheckpointFile(fullPath, existed, blob));
                SaveManifestLocked();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            // 检查点失败不能影响正常写盘：只是这一轮无法回滚该文件
            Logger.Warning(ex, "record checkpoint failed path={Path} session={Session}",
                fullPath, sessionDirectory);
        }
    }

    private void EnsureCreatedLocked()
    {
        if (_manifest is not null) return;

        var root = Path.Combine(sessionDirectory, SessionCheckpoints.RootDirectoryName);
        Directory.CreateDirectory(root);

        var id = $"{createdAt.ToLocalTime():yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}";
        var directory = Path.Combine(root, id);
        Directory.CreateDirectory(directory);

        _directory = directory;
        _manifest = new CheckpointManifest(id, createdAt, []);
        PruneLocked(root, id);
        SaveManifestLocked();
    }

    /// <summary>把文件当前字节复制到检查点目录，返回相对路径；复制失败时抛出，由调用方兜底。</summary>
    private string SaveBlobLocked(string fullPath)
    {
        var filesDirectory = Path.Combine(_directory!, SessionCheckpoints.BlobDirectoryName);
        Directory.CreateDirectory(filesDirectory);

        var name = $"{_manifest!.Files.Count:D3}.bin";
        File.Copy(fullPath, Path.Combine(filesDirectory, name), overwrite: false);
        return $"{SessionCheckpoints.BlobDirectoryName}/{name}";
    }

    /// <summary>只保留最近 <see cref="SessionCheckpoints.MaxRetained" /> 个检查点目录，按名称即时间顺序裁剪。</summary>
    private static void PruneLocked(string root, string currentId)
    {
        try
        {
            var directories = Directory.EnumerateDirectories(root)
                .OrderByDescending(directory => Path.GetFileName(directory), StringComparer.Ordinal)
                .ToList();
            foreach (var directory in directories.Skip(SessionCheckpoints.MaxRetained))
            {
                if (string.Equals(Path.GetFileName(directory), currentId, StringComparison.Ordinal)) continue;
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "prune checkpoints failed root={Root}", root);
        }
    }

    private void SaveManifestLocked()
    {
        if (_directory is null || _manifest is null) return;
        SouffleFileIo.WriteAtomic(
            Path.Combine(_directory, SessionCheckpoints.ManifestFileName),
            JsonSerializer.Serialize(_manifest, SouffleJson.DocumentPascal));
    }
}
