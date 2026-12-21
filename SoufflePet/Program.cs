// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.IO;
using System.Runtime.Versioning;
using Avalonia;
using Serilog;
using Serilog.Filters;
using SoufflePet.Core.Infrastructure;

// 宿主只面向 Windows（WGL 渲染、user32 P/Invoke），据此声明平台：
// 否则 NAudio / Avalonia 等库上的 SupportedOSPlatform("windows") 标注会在调用点刷 CA1416
[assembly: SupportedOSPlatform("windows")]

namespace SoufflePet;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // 数据导入交接：继任进程必须在旧实例退出后、任何设置/服务加载前替换数据目录。
        if (ImportHandoff.TryParse(args, out var previousProcessId, out var preparedDirectory, out var normalArgs))
        {
            try
            {
                ImportHandoff.WaitAndApply(previousProcessId, preparedDirectory);
                args = normalArgs.Contains("--open-ui", StringComparer.Ordinal)
                    ? normalArgs
                    : [.. normalArgs, "--open-ui"];
            }
            catch (TimeoutException ex)
            {
                ImportHandoff.ShowError($"导入备份失败：{ex.Message}\n\n原有数据未改动，请退出当前 SoufflePet 后重试。");
                return;
            }
            catch (Exception ex)
            {
                ImportHandoff.ShowError($"导入备份失败：{ex.Message}\n\n已恢复原有数据，应用将继续使用原配置启动。");
                args = normalArgs;
            }
        }

        // Serilog：DEBUG 级别，按天滚动写入 logs/pet-YYYYMMDD.log（保留 7 天）。
        // 完整 LLM 请求/响应不走 Serilog，而是覆盖写入 logs/llm/latest.json（见 LlmChatService）。
        // DEBUG 构建额外输出到控制台。日志模板带 SourceContext（类名）便于定位。
        const string template = "{Timestamp:HH:mm:ss.fff} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}";
        var logDirectory = Path.Combine(AppContext.BaseDirectory, "logs");
        var loggerConfig = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.File(
                Path.Combine(logDirectory, "pet-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                outputTemplate: template);
#if DEBUG
        // FileOnly 标记的日志（如完整请求体）体积大，只写文件，不打到控制台。
        // 过滤器必须放在子 logger 里，直接挂在 LoggerConfiguration 上会连文件 sink 一起过滤掉。
        loggerConfig = loggerConfig.WriteTo.Logger(console => console
            .Filter.ByExcluding(Matching.WithProperty<bool>("FileOnly", fileOnly => fileOnly))
            .WriteTo.Console(outputTemplate: template));
#endif
        Log.Logger = loggerConfig.CreateLogger();

        Log.Information("Application started args={Args}", string.Join(',', args));
        // 默认工作区：文档文件夹下的 SoufflePet/default-workspace（无工作区时的工具工作目录）
        WorkspaceContext.EnsureFallbackExists();
        System.Diagnostics.Trace.Listeners.Add(new System.Diagnostics.ConsoleTraceListener());
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Fatal(e.ExceptionObject as Exception, "Unhandled exception: {Reason}", e.ExceptionObject);
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            Log.Information("Main loop exited");
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Fatal exception in Main");
        }
        finally
        {
            Log.CloseAndFlush(); // 确保退出前把日志刷盘
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
