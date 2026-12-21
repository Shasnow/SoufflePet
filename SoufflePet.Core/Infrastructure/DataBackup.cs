// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.IO.Compression;

namespace SoufflePet.Core.Infrastructure;

/// <summary>
/// 用户数据目录的整体备份与恢复。
/// <para>
/// 压缩包内统一以 <see cref="ArchiveRoot" /> 为根目录，导入时剥离该前缀并映射到当前数据根，
/// 因此默认的 <c>.souffle</c> 与通过 <c>SOUFFLEPET_DATA_DIR</c> 重定向的目录可以互相迁移。
/// </para>
/// </summary>
public static class DataBackup
{
    /// <summary>压缩包内的逻辑根目录名。</summary>
    public const string ArchiveRoot = ".souffle";

    private const string ArchivePrefix = ArchiveRoot + "/";
    private const int ReadAttempts = 3;

    /// <summary>
    /// 把 <paramref name="dataRoot" /> 下的全部普通文件打包到 <paramref name="destination" />。
    /// 先写同目录临时文件，成功后再覆盖目标；任何失败都不会留下半截目标文件。
    /// </summary>
    public static void Export(string dataRoot, string destination, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) throw new ArgumentException("数据目录不能为空", nameof(dataRoot));
        if (string.IsNullOrWhiteSpace(destination)) throw new ArgumentException("导出路径不能为空", nameof(destination));

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"数据目录不存在：{root}");

        var destinationPath = Path.GetFullPath(destination);
        if (IsSameOrUnder(destinationPath, root))
            throw new ArgumentException("导出文件不能保存在数据目录内部", nameof(destination));

        var destinationDirectory = Path.GetDirectoryName(destinationPath)
            ?? throw new ArgumentException("导出路径无效", nameof(destination));
        Directory.CreateDirectory(destinationDirectory);

        var tempPath = destinationPath + ".tmp-" + Guid.NewGuid().ToString("N");
        var fileCount = 0;
        try
        {
            using (var archive = ZipFile.Open(tempPath, ZipArchiveMode.Create))
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = false,
                    // 只跳过重解析点，避免目录联接把数据根外的内容带进来；隐藏文件仍需保留。
                    AttributesToSkip = FileAttributes.ReparsePoint,
                };

                foreach (var file in Directory.EnumerateFiles(root, "*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                    var entry = archive.CreateEntry(ArchivePrefix + relative, CompressionLevel.Optimal);
                    using var input = OpenShared(file);
                    using var output = entry.Open();
                    input.CopyTo(output);
                    fileCount++;
                }
            }

            if (fileCount == 0)
                throw new InvalidOperationException("数据目录为空，没有可导出的文件");

            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    /// <summary>
    /// 在 <paramref name="dataRoot" /> 同级解压并校验备份包，返回准备好的新数据目录。
    /// 校验与解压合并为一次；失败时清理临时目录并保留现有数据。
    /// </summary>
    public static string PrepareImport(string archivePath, string dataRoot, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) throw new ArgumentException("数据目录不能为空", nameof(dataRoot));

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
        var parent = Path.GetDirectoryName(root)
            ?? throw new ArgumentException("数据目录无效", nameof(dataRoot));
        Directory.CreateDirectory(parent);

        var importDirectory = Path.Combine(parent, $"{Path.GetFileName(root)}.import-{Guid.NewGuid():N}");
        try
        {
            Extract(archivePath, importDirectory, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return importDirectory;
        }
        catch
        {
            TryDeleteDirectory(importDirectory);
            throw;
        }
    }

    /// <summary>
    /// 用已准备好的新数据目录整体替换 <paramref name="dataRoot" />；失败时恢复旧目录。
    /// </summary>
    public static void ApplyPrepared(string preparedDirectory, string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) throw new ArgumentException("数据目录不能为空", nameof(dataRoot));

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
        var prepared = Path.TrimEndingDirectorySeparator(Path.GetFullPath(preparedDirectory));
        if (!Directory.Exists(prepared)) throw new DirectoryNotFoundException($"待导入目录不存在：{prepared}");
        if (IsSameOrUnder(prepared, root) || IsSameOrUnder(root, prepared))
            throw new ArgumentException("待导入目录不能与数据目录互相包含", nameof(preparedDirectory));

        var parent = Path.GetDirectoryName(root)
            ?? throw new ArgumentException("数据目录无效", nameof(dataRoot));
        Directory.CreateDirectory(parent);

        var backupDirectory = Path.Combine(parent, $"{Path.GetFileName(root)}.pre-import-{Guid.NewGuid():N}");
        var oldMoved = false;
        var newMoved = false;
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Move(root, backupDirectory);
                oldMoved = true;
            }

            Directory.Move(prepared, root);
            newMoved = true;
        }
        catch
        {
            if (newMoved) TryDeleteDirectory(root);
            if (oldMoved && !Directory.Exists(root)) Directory.Move(backupDirectory, root);
            TryDeleteDirectory(prepared);
            throw;
        }

        TryDeleteDirectory(backupDirectory);
    }

    private static void Extract(string archivePath, string targetDirectory, CancellationToken cancellationToken)
    {
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        var targetPrefix = target + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(target);

        using var archive = ZipFile.OpenRead(archivePath);
        var entries = ReadFileEntries(archive);
        foreach (var (entry, relative) in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var destination = Path.GetFullPath(
                Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!destination.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"备份条目越出目标目录：{entry.FullName}");

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            try
            {
                entry.ExtractToFile(destination, overwrite: false);
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException($"备份条目无法解压：{relative}（{ex.Message}）", ex);
            }
        }
    }

    private static List<(ZipArchiveEntry Entry, string Relative)> ReadFileEntries(ZipArchive archive)
    {
        var files = new List<(ZipArchiveEntry Entry, string Relative)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;

            var name = entry.FullName.Replace('\\', '/');
            if (name.Length == 0 || name.Contains('\0'))
                throw new InvalidDataException($"备份包含非法条目：{entry.FullName}");
            if (name.StartsWith('/') || name.Contains(':'))
                throw new InvalidDataException($"备份条目不能使用绝对路径：{entry.FullName}");
            if (!name.StartsWith(ArchivePrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"备份条目必须位于 {ArchiveRoot}/ 下：{entry.FullName}");

            var relative = name[ArchivePrefix.Length..];
            if (relative.Length == 0)
                throw new InvalidDataException($"备份包含空条目：{entry.FullName}");

            var parts = relative.Split('/');
            foreach (var part in parts)
            {
                if (part.Length == 0 || part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new InvalidDataException($"备份包含非法路径：{entry.FullName}");
            }

            var normalized = string.Join('/', parts);
            if (!seen.Add(normalized))
                throw new InvalidDataException($"备份包含重复条目：{entry.FullName}");

            files.Add((entry, normalized));
        }

        if (files.Count == 0)
            throw new InvalidDataException("备份为空或缺少 .souffle 数据目录");

        // 文件与目录同名（例如 a 与 a/b）无法解压，提前拒绝。
        var fileNames = new HashSet<string>(seen, StringComparer.OrdinalIgnoreCase);
        foreach (var (entry, relative) in files)
        {
            var slash = relative.IndexOf('/');
            while (slash > 0)
            {
                var ancestor = relative[..slash];
                if (fileNames.Contains(ancestor))
                    throw new InvalidDataException($"备份条目与文件路径冲突：{entry.FullName}");
                slash = relative.IndexOf('/', slash + 1);
            }
        }

        return files;
    }

    private static FileStream OpenShared(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 81920,
                    FileOptions.SequentialScan);
            }
            catch (IOException) when (attempt < ReadAttempts)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static bool IsSameOrUnder(string path, string root)
    {
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase)) return true;
        return path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // 临时文件清理失败不影响导出结果与原有目标文件
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // 旧备份清理失败不阻断导入；残留目录留待用户自行处理
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }
    }
}
