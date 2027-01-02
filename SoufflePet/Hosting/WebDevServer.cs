// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Serilog;

namespace SoufflePet.Hosting;

/// <summary>
/// 开发期 Vite dev server 托管：--web-dev 或 Debug 从源码启动时，若 5173 尚无 SoufflePet 页面，
/// 自动在当前仓库的 web 目录执行 pnpm dev 并等待就绪；应用退出时回收自己拉起的子进程。
/// 当前实例的本地文件服务器端口经 SOUFFLE_LOCAL_PORT 传给 Vite，保证代理指向自己。
/// 页面走 Vite dev server 后，前端改动经 HMR 直接推入 WebView2，不必重新 dotnet build。
/// </summary>
public sealed class WebDevServer : IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<WebDevServer>();

    private const int Port = 5173;
    public const string PageUrl = "http://127.0.0.1:5173/app/index.html";
    private const string LocalPortEnv = "SOUFFLE_LOCAL_PORT";

    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromMilliseconds(200);
    private static readonly HttpClient ProbeClient = CreateProbeClient();

    private readonly string? _webDir;
    private readonly object _gate = new();
    private Task<bool>? _startTask;
    private Process? _process;
    private int _localPort = 18923;
    private volatile bool _disposed;

    public WebDevServer()
    {
        _webDir = TryLocateWebDir(out var dir) ? dir : null;
    }

    /// <summary>Debug 构建、仓库 web 目录与依赖都在位时，普通 dotnet run 也默认走 Vite 热更新。</summary>
    public static bool CanAutoStart()
    {
#if DEBUG
        return TryLocateWebDir(out var dir) && Directory.Exists(Path.Combine(dir, "node_modules"));
#else
        return false;
#endif
    }

    /// <summary>
    /// 确保 dev server 可用：已有服务直接复用，否则拉起 pnpm dev 并等待页面可访问。
    /// 成功结果会被缓存；失败不缓存，下次调用（如打开主窗口时）会重新探测并重试。
    /// </summary>
    public Task<bool> EnsureStartedAsync(int localPort)
    {
        lock (_gate)
        {
            _localPort = localPort;
            if (_startTask is null
                || (_startTask.IsCompleted
                    && !(_startTask.IsCompletedSuccessfully && _startTask.Result)))
            {
                _startTask = RunOnceAsync();
            }
            return _startTask;
        }
    }

    private async Task<bool> RunOnceAsync()
    {
        try
        {
            return await EnsureStartedCoreAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "ensure vite dev server failed");
            return false;
        }
    }

    private async Task<bool> EnsureStartedCoreAsync()
    {
        if (await IsPageServedAsync().ConfigureAwait(false))
        {
            Logger.Information("vite dev server already listening port={Port}", Port);
            return true;
        }
        if (_disposed) return false;
        if (_webDir is null)
        {
            Logger.Warning("vite dev server skipped: web source directory not found");
            return false;
        }

        Process? process;
        try
        {
            process = StartVite(_webDir, _localPort);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "start vite dev server failed");
            return false;
        }
        if (process is null) return false;
        _process = process;

        var deadline = DateTime.UtcNow + ReadyTimeout;
        while (!_disposed && DateTime.UtcNow < deadline)
        {
            if (await IsPageServedAsync().ConfigureAwait(false))
            {
                Logger.Information("vite dev server ready url={Url}", PageUrl);
                return true;
            }
            if (process.HasExited)
            {
                Logger.Warning("vite dev server exited code={Code}", process.ExitCode);
                StopProcess(process);
                return false;
            }
            try
            {
                await Task.Delay(ProbeInterval).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        if (!_disposed)
            Logger.Warning("vite dev server not ready within {Seconds}s; stopping it", ReadyTimeout.TotalSeconds);
        StopProcess(process);
        return false;
    }

    private static Process? StartVite(string webDir, int localPort)
    {
        var windows = OperatingSystem.IsWindows();
        var startInfo = new ProcessStartInfo
        {
            FileName = windows ? "cmd.exe" : "pnpm",
            Arguments = windows ? "/d /s /c \"pnpm dev\"" : "dev",
            WorkingDirectory = webDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.Environment[LocalPortEnv] = localPort.ToString();
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => LogLine(e.Data);
        process.ErrorDataReceived += (_, e) => LogLine(e.Data);
        if (!process.Start()) return null;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        Logger.Information("vite dev server starting dir={Dir} localPort={Port}", webDir, localPort);
        return process;
    }

    private static void LogLine(string? line)
    {
        if (!string.IsNullOrWhiteSpace(line)) Logger.Debug("vite: {Line}", line);
    }

    private static async Task<bool> IsPageServedAsync()
    {
        try
        {
            using var response = await ProbeClient.GetAsync(PageUrl).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;
            var html = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return html.Contains("id=\"root\"", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static HttpClient CreateProbeClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(400),
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(800) };
    }

    private static bool IsWebDir(string dir) =>
        File.Exists(Path.Combine(dir, "package.json")) && File.Exists(Path.Combine(dir, "vite.config.ts"));

    /// <summary>从输出目录向上找仓库里的 web 目录：dotnet run / 自定义输出目录都能定位。</summary>
    private static bool TryLocateWebDir(out string dir)
    {
        var cursor = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && cursor is not null; depth++, cursor = cursor.Parent)
        {
            var direct = Path.Combine(cursor.FullName, "web");
            if (IsWebDir(direct))
            {
                dir = direct;
                return true;
            }
            var nested = Path.Combine(cursor.FullName, "SoufflePet", "web");
            if (IsWebDir(nested))
            {
                dir = nested;
                return true;
            }
        }
        dir = string.Empty;
        return false;
    }

    /// <summary>终止并释放自己拉起的进程（幂等：只会停一次当前持有的那个进程）。</summary>
    private void StopProcess(Process process)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_process, process)) return;
            _process = null;
        }
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "stop vite dev server failed");
        }
        finally
        {
            process.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Process? process;
        lock (_gate)
        {
            process = _process;
        }
        if (process is not null) StopProcess(process);
    }
}
