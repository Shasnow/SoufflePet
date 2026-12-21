// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SoufflePet.Hosting;

/// <summary>数据导出与导入交接（宿主侧）：导入先解压到数据根同级临时目录，再由继任进程替换数据目录。</summary>
public sealed class DataTransferService(IAppLifecycle lifecycle, IUiDispatcher ui)
{
    private int _importing;

    public async Task ExportAsync(string destination, CancellationToken cancellationToken) =>
        await Task.Run(() => DataBackup.Export(SoufflePaths.Root, destination, cancellationToken), cancellationToken);

    /// <summary>
    /// 校验并解压备份到数据根同级临时目录，随后启动继任进程并请求当前应用退出。
    /// 正常返回后当前进程即将关闭；任何校验/解压/启动失败都会清理临时目录并抛给调用方。
    /// </summary>
    public async Task ImportAsync(string archivePath, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _importing, 1, 0) != 0)
            throw new InvalidOperationException("已有数据导入任务正在进行");

        string? preparedDirectory = null;
        try
        {
            preparedDirectory = await Task.Run(
                () => DataBackup.PrepareImport(archivePath, SoufflePaths.Root, cancellationToken),
                cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            Process? successor;
            try
            {
                successor = Process.Start(BuildSuccessorStartInfo(preparedDirectory));
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                throw new IOException($"无法启动新的 SoufflePet 进程：{ex.Message}", ex);
            }

            if (successor is null) throw new IOException("无法启动新的 SoufflePet 进程");
            successor.Dispose();

            // 排到当前 UI 调度轮次之后：先让桥接把导入结果发回页面，再退出进程。
            ui.Post(lifecycle.RequestShutdown);
            preparedDirectory = null; // 已解压目录交给继任进程消费
        }
        catch
        {
            if (preparedDirectory is not null) TryDeleteDirectory(preparedDirectory);
            Interlocked.Exchange(ref _importing, 0);
            throw;
        }
    }

    private static ProcessStartInfo BuildSuccessorStartInfo(string preparedDirectory)
    {
        var processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法确定当前程序路径");
        var commandLineArgs = Environment.GetCommandLineArgs();
        var startInfo = new ProcessStartInfo
        {
            FileName = processPath,
            UseShellExecute = false,
            WorkingDirectory = Environment.CurrentDirectory,
        };

        // 通过 dotnet <dll> 启动时 ProcessPath 是 dotnet.exe，命令行第一个参数是需要补回的 dll。
        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            startInfo.ArgumentList.Add(commandLineArgs[0]);
        for (var index = 1; index < commandLineArgs.Length; index++)
            startInfo.ArgumentList.Add(commandLineArgs[index]);

        startInfo.ArgumentList.Add(ImportHandoff.ArgumentName);
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(preparedDirectory);
        return startInfo;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // 临时候选目录清理失败不影响拒绝本次导入
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }
    }
}
