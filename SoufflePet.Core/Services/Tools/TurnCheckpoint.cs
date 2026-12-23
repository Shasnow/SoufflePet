// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;
using Serilog;
using SoufflePet.Core.Conversation;

namespace SoufflePet.Core.Services.Tools;

/// <summary>
/// 统一检查点写入器：一轮对话开始时创建目录与 manifest（记录该轮用户消息的精确时间），
/// 文件快照随后由编辑工具在改动前通过 <see cref="Record" /> 懒追加。
/// </summary>
internal sealed class TurnCheckpoint
{
    private static readonly ILogger Logger = Log.ForContext<TurnCheckpoint>();

    private readonly Lock _gate = new();
    private readonly HashSet<string> _recorded = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _sessionDirectory;
    private readonly DateTimeOffset _turnTime;
    private readonly ContextPolicy? _contextPolicy;
    private readonly int? _contextInputTokens;
    private string? _directory;
    private CheckpointManifest? _manifest;

    /// <param name="turnTime">该轮用户消息的精确时间；同时用作检查点的创建时间与目录 id 前缀。</param>
    public TurnCheckpoint(
        string sessionDirectory,
        DateTimeOffset turnTime,
        ContextPolicy? contextPolicy = null,
        int? contextInputTokens = null)
    {
        _sessionDirectory = sessionDirectory;
        _turnTime = turnTime;
        _contextPolicy = contextPolicy;
        _contextInputTokens = contextInputTokens;

        try
        {
            EnsureCreated();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            // 检查点失败不能影响正常对话：只是这一轮无法回滚
            Logger.Warning(ex, "create checkpoint failed session={Session}", sessionDirectory);
        }
    }

    /// <summary>检查点 id；创建失败时为 null。</summary>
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
                if (_manifest is null || !_recorded.Add(fullPath)) return;

                var existed = File.Exists(fullPath);
                var blob = existed ? SaveBlobLocked(fullPath) : null;
                _manifest.Files.Add(new CheckpointFile(fullPath, existed, blob));
                SaveManifestLocked();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            // 检查点失败不能影响正常写盘：只是这一轮无法回滚该文件
            Logger.Warning(ex, "record checkpoint failed path={Path} session={Session}",
                fullPath, _sessionDirectory);
        }
    }

    private void EnsureCreated()
    {
        var root = Path.Combine(_sessionDirectory, SessionCheckpoints.RootDirectoryName);
        Directory.CreateDirectory(root);

        var id = $"{_turnTime.ToLocalTime():yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}";
        var directory = Path.Combine(root, id);
        Directory.CreateDirectory(directory);

        _directory = directory;
        _manifest = new CheckpointManifest(
            id, [], _turnTime, _contextPolicy, _contextInputTokens);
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
