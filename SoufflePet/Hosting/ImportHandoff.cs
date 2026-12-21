// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace SoufflePet.Hosting;

/// <summary>
/// 导入交接：旧实例暂存备份、启动带内部参数的继任进程后退出；
/// 继任进程在创建任何设置/服务之前等到旧 PID 结束，再替换数据目录。
/// </summary>
internal static partial class ImportHandoff
{
    public const string ArgumentName = "--apply-import";

    private const int WaitTimeoutMilliseconds = 60_000;
    private const uint MbIconError = 0x10;

    public static bool TryParse(
        string[] args,
        out int processId,
        out string preparedDirectory,
        out string[] appArgs)
    {
        processId = 0;
        preparedDirectory = string.Empty;

        var remaining = new List<string>(args.Length);
        var found = false;
        for (var index = 0; index < args.Length; index++)
        {
            if (!found
                && args[index] == ArgumentName
                && index + 2 < args.Length
                && int.TryParse(args[index + 1], out var parsed)
                && parsed > 0)
            {
                processId = parsed;
                preparedDirectory = args[index + 2];
                found = true;
                index += 2;
                continue;
            }

            remaining.Add(args[index]);
        }

        appArgs = [.. remaining];
        return found && preparedDirectory.Length > 0;
    }

    public static void WaitAndApply(int processId, string preparedDirectory)
    {
        try
        {
            WaitForExit(processId);
            DataBackup.ApplyPrepared(preparedDirectory, SoufflePaths.Root);
        }
        finally
        {
            TryDeleteDirectory(preparedDirectory);
        }
    }

    public static void ShowError(string message) =>
        MessageBoxW(IntPtr.Zero, message, "SoufflePet", MbIconError);

    private static void WaitForExit(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.WaitForExit(WaitTimeoutMilliseconds))
                throw new TimeoutException("原 SoufflePet 实例未在限定时间内退出");
        }
        catch (ArgumentException)
        {
            // 旧进程已经退出，可以直接替换数据目录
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
            // 临时目录清理失败不影响导入结果
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
