// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.IO.Compression;
using System.Text;

namespace SoufflePet.Core.Infrastructure;

/// <summary>
/// 从压缩包安装内容（Live2D 模型 / 技能 / 插件）时共用的解压规则：
/// 过滤系统垃圾、定位入口所在目录、按目录解压并拦住越界路径。
/// 各调用方只保留自己特有的差异（入口文件名、安装目录、额外校验）。
/// </summary>
internal static class ZipPackage
{
    /// <summary>压缩包里的系统垃圾（__MACOSX、.DS_Store 等）不参与安装。</summary>
    public static bool IsJunk(string path) =>
        path.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)
        || path.Split('/').Any(part => part.StartsWith('.'));

    /// <summary>过滤掉目录项与系统垃圾，返回可安装的文件条目。</summary>
    public static List<ZipArchiveEntry> ReadEntries(ZipArchive archive) =>
        [.. archive.Entries.Where(entry => !string.IsNullOrEmpty(entry.Name) && !IsJunk(entry.FullName))];

    /// <summary>取层级最浅的匹配条目作为入口；它所在的目录就是安装根目录。</summary>
    public static ZipArchiveEntry? FindShallowest(
        IEnumerable<ZipArchiveEntry> entries,
        Func<ZipArchiveEntry, bool> match) =>
        entries
            .Where(match)
            .OrderBy(entry => entry.FullName.Count(ch => ch == '/'))
            .FirstOrDefault();

    /// <summary>
    /// 把 <paramref name="prefix" /> 下的条目解压到 <paramref name="target" />。
    /// 解压结果必须仍落在目标目录内（防目录穿越），越界条目直接跳过。
    /// </summary>
    public static void ExtractUnder(IEnumerable<ZipArchiveEntry> entries, string prefix, string target)
    {
        var targetRoot = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
        foreach (var entry in entries)
        {
            if (!entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

            var relative = entry.FullName[prefix.Length..];
            if (relative.Length == 0) continue;

            var destination = Path.GetFullPath(
                Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar)));

            // 防目录穿越：解压结果必须仍落在目标目录内
            if (!destination.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase)) continue;

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination, overwrite: true);
        }
    }

    /// <summary>换成合法的目录名：不允许的字符换成连字符；返回空串表示调用方需要另选名字。</summary>
    public static string SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Trim().Length);
        foreach (var ch in name.Trim())
            builder.Append(invalid.Contains(ch) ? '-' : ch);

        var result = builder.ToString().Trim(' ', '.', '-');
        return result is "" or "." or ".." ? string.Empty : result;
    }
}
