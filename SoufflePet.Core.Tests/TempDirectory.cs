// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow




namespace SoufflePet.Core.Tests;

/// <summary>测试用的临时目录：每个用例独占一个带唯一后缀的目录，用完整体删除。</summary>
internal static class TempDirectory
{
    /// <summary>在系统临时目录下新建一个带 <paramref name="prefix" /> 前缀的唯一目录并返回路径。</summary>
    internal static string Create(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), prefix, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>删除 <see cref="Create" /> 创建的目录；被索引器等进程占用时留给系统清理。</summary>
    internal static void Delete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // 测试目录偶尔被索引器占用：让系统自己清理
        }
    }
}
