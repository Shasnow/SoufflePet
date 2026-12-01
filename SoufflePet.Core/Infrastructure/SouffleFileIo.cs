// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Infrastructure;

/// <summary>
/// 文件落盘工具。只覆盖语义明确的两类操作，调用方各自的容错与异常处理保持不变。
/// </summary>
public static class SouffleFileIo
{
    /// <summary>先写唯一临时文件再替换，避免断电或并发读到半个 JSON。</summary>
    public static void WriteAtomic(string path, string content)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, content);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// 按原始字节原子写回：先写同目录临时文件再替换，编码、BOM 与换行完全按原样保留。
    /// 目标不存在时直接改名为目标文件。
    /// </summary>
    public static void WriteBytesAtomic(string path, byte[] data)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory)) directory = ".";
        Directory.CreateDirectory(directory);

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, data);
            if (File.Exists(path))
                File.Replace(temp, path, null, ignoreMetadataErrors: true);
            else
                File.Move(temp, path);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>向 JSONL 追加一行，使用当前平台的换行符。</summary>
    public static void AppendLine(string path, string line) =>
        File.AppendAllText(path, line + Environment.NewLine);
}
