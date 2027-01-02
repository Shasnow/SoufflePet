// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SoufflePet.Core.Chat;
using SoufflePet.Utils;

namespace SoufflePet;

public class App : Application
{
    private static readonly ILogger Logger = Log.ForContext<App>();
    public static double RenderScaling { get; private set; } = 1.0;

    /// <summary>DI 容器（组合根在 OnFrameworkInitializationCompleted 装配，Exit 时统一 Dispose）。</summary>
    private ServiceProvider? _provider;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Logger.Error(e.Exception, "Unhandled UI exception");
            e.Handled = true;
        };
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // 桌宠只有 Live2DCSharpSDK OpenGL 原生渲染；对话/设置统一走 React SPA 主窗口
            var args = desktop.Args ?? [];
            var loadedSettings = SouffleSettings.Load();
            // Debug 从源码启动默认走 Vite dev server（自动热更新）；--no-web-dev 可关，--web-dev 在 Release 下强制开启。
            var webDev = args.Contains("--web-dev")
                || (!args.Contains("--no-web-dev") && WebDevServer.CanAutoStart());
            Logger.Information("Lifetime initialized webDev={WebDev}", webDev);

            // 附件保留期清理只在启动时做一次，不挂在每次添加附件的热路径上
            _ = System.Threading.Tasks.Task.Run(ChatSession.CleanupExpiredAttachments);

            // ===== 组合根：注册服务 =====
            var services = new ServiceCollection();
            // 插件通过 Microsoft.Extensions.Logging 写日志，由 Serilog 统一落到应用日志
            services.AddLogging(builder => builder.AddSerilog(Log.Logger, dispose: false));
            services.AddSingleton(loadedSettings);
            services.AddSingleton(new UiMode(webDev));
            services.AddSingleton<WebDevServer>();
            services.AddSingleton<ThemeService>();
            services.AddSingleton<IProcessDetector, ProcessDetector>();
            services.AddSingleton<IForegroundDetector, ForegroundDetector>();
            services.AddSingleton<IAutoExpressionService, AutoExpressionService>();
            services.AddSingleton<ILocalFileServer, LocalFileServer>();
            services.AddSingleton<ILipSyncService, LipSyncService>();
            services.AddSingleton<IGamepadService, GamepadService>();
            services.AddSingleton<IPowerNotificationService, PowerNotificationService>();
            services.AddSingleton<PetExpressionService>();
            services.AddSingleton<IPetController>(sp => sp.GetRequiredService<PetExpressionService>());
            services.AddSingleton<IUiDispatcher, AvaloniaUiDispatcher>();
            services.AddSingleton<IAppLifecycle>(_ => new AvaloniaAppLifecycle(desktop));
            services.AddSingleton<DataTransferService>();

            // 无 Avalonia 的 Core：模型、会话记忆、LLM/工具/MCP/技能/插件/调度、Live2D 文件操作
            services.AddSouffleCore();

            // M4 会话层：会话索引/状态机/事件路由（全部无 Avalonia，宿主只做 DTO 投影）
            services.AddSingleton<ChatSessionFactory>();
            services.AddSingleton<ChatSessionManager>();
            services.AddSingleton<ChatTriggerRouter>();

            services.AddSingleton<IAppWindowService, AppWindowService>();
            services.AddSingleton<NativePetWindow>();
            services.AddSingleton<IPetWindow>(sp => sp.GetRequiredService<NativePetWindow>());
            services.AddSingleton<ITrayService, TrayService>();
            _provider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateOnBuild = true,   // 构建时即校验漏注册/循环依赖
                ValidateScopes = true,
            });

            // 开发模式提前启动本地文件服务器并拉起 Vite dev server（传入实际端口供代理使用），
            // 等用户首次呼出主窗口时页面已就绪。
            if (webDev)
            {
                var localPort = _provider.GetRequiredService<ILocalFileServer>().Start();
                _ = _provider.GetRequiredService<WebDevServer>().EnsureStartedAsync(localPort);
            }

            // ===== 解析与接线 =====
            var petOps = _provider.GetRequiredService<IPetWindow>();
            var window = (Window)petOps; // 单实例，避免二次解析
            desktop.MainWindow = window;
            RenderScaling = window.RenderScaling;
            Logger.Debug("Main window assigned");

            // 表情工具需要窗口才能生效；ChatTools 先于窗口解析，所以在这里补挂（避免 DI 循环）
            var expressions = _provider.GetRequiredService<PetExpressionService>();
            expressions.Attach(petOps);

            // 自动表情检测服务的事件订阅必须早于其内部 DispatcherTimer 首次触发，避免漏掉初始状态
            var autoExpression = _provider.GetRequiredService<IAutoExpressionService>();
            var settings = _provider.GetRequiredService<SouffleSettings>();
            var lipSync = _provider.GetRequiredService<ILipSyncService>();
            var gamepad = _provider.GetRequiredService<IGamepadService>();

            // ===== 表情结算漏斗 =====
            // autoExpression.EffectiveExpression 是"当前实际生效的表情"的唯一事实源：手动模式 > 自动检测
            // （game 优先于 music，与 AutoExpressionService 内部的汇总优先级一致）。
            // 三个下游（窗口表情、手柄轮询、口型采集）全部基于它判定，
            // 互斥天然成立，不再需要两侧服务互相 Stop 抢占。

            // 自动检测结果变化 → 走漏斗重算。手动模式接管期间结算结果不变、
            // 自动事件自然落到无变化的分支，因此不需要在事件里单独 early return。
            autoExpression.ExpressionChanged += _ => ApplyExpression();

            // 桌宠活跃状态（可见 且 亮屏）变化：隐藏/关屏时停掉自动表情检测、手柄轮询与口型采集，
            // 避免在后台继续监听进程/窗口、读手柄/键鼠或占用音频设备；恢复时按当前设置重新拉起。
            // 处理推迟到下一轮消息循环执行，并合并同一批翻转：这些动作会同步枚举进程、读 model3.json、
            // 开关 WASAPI 设备，留在 Show()/Hide() 的调用栈里（以及连点托盘时）会造成可感知的卡顿。
            var activeRefreshPending = false;
            void RefreshActiveState()
            {
                if (activeRefreshPending) return;
                activeRefreshPending = true;
                Dispatcher.UIThread.Post(() =>
                {
                    activeRefreshPending = false;
                    if (_provider is null) return; // 应用已退出：服务都释放了，不再触碰
                    ApplyAutoExpression();
                    ApplyLinkage();
                }, DispatcherPriority.Background);
            }

            petOps.ActiveChanged += RefreshActiveState;

            // ===== 设置变化统一接线 =====
            // SouffleSettings 是唯一事实源：任何写入方（托盘菜单/设置界面）只改属性，
            // 持久化与运行时副作用全部在这一个订阅里处理，写入方不做 Save、不直接调服务。
            settings.PropertyChanged += (_, e) =>
            {
                try { settings.Save(); } catch (Exception ex) { Logger.Warning(ex, "save settings failed"); }
                switch (e.PropertyName)
                {
                    case nameof(SouffleSettings.GazeFollowEnabled):
                        petOps.SetGazeFollow(settings.GazeFollowEnabled);
                        break;
                    case nameof(SouffleSettings.IsShowFps):
                        petOps.SetFpsVisible(settings.IsShowFps);
                        break;
                    case nameof(SouffleSettings.GamepadEnabled):
                        ApplyLinkage();
                        break;
                    case nameof(SouffleSettings.GamepadManual):
                    case nameof(SouffleSettings.MusicManual):
                        ApplyExpression();
                        break;
                    case nameof(SouffleSettings.StartWithWindows):
                        ApplyAutoStart();
                        break;
                    case nameof(SouffleSettings.AutoExpressionEnabled):
                        ApplyAutoExpression();
                        break;
                    case nameof(SouffleSettings.ActiveLive2DModelIndex):
                        // 右键菜单与模型管理面板都只改这个下标，重载统一在这里触发。
                        // 表情名是跟随模型的配置，换模型后先清掉「已生效」记录再按新模型重算；
                        // 新模型没有对应表情时也要重置联动，避免旧模型的手柄/口型服务继续跑。
                        autoExpression.EffectiveExpression = null;
                        petOps.ReloadModel();
                        ApplyExpression();
                        if (autoExpression.EffectiveExpression is null) ApplyLinkage();
                        break;
                }
            };
            
            void ApplyAutoExpression()
            {
                // 桌宠隐藏/关屏时只暂停轮询（Suspend：保留当前表情，恢复后不闪回默认）；
                // 只有开关被关掉才走 Stop（停表 + 清检测状态 + 让表情回默认）。
                if (!settings.AutoExpressionEnabled) autoExpression.Stop();
                else if (petOps.IsActive) autoExpression.Start();
                else autoExpression.Suspend();
            }

            // 开机自启：把设置写进/移出 HKCU Run 注册表项（失败只记警告，不影响应用运行）
            void ApplyAutoStart()
            {
                try
                {
                    AutoStart.SetEnabled(settings.StartWithWindows);
                    Logger.Debug("auto start applied enabled={Enabled}", settings.StartWithWindows);
                }
                catch (Exception ex)
                {
                    Logger.Warning(ex, "apply auto start failed");
                }
            }

            // 结算当前生效的表情并同步到窗口。
            // 「游戏模式 / 音乐模式」这两个托盘开关在此优先级最高：开启期间无论自动检测
            // 命中什么都不改写表情；关闭后自动回落到 AutoExpressionService 当前命中的状态。
            void ApplyExpression()
            {
                var next = settings.GamepadManual ? settings.AutoExpressionGameExpression
                    : settings.MusicManual ? settings.AutoExpressionMusicExpression
                    : autoExpression.CurrentExpression;
                // 模型没配表情（空串）时按「无表情」处理，否则空串也会被当成一个表情名去比对联动
                if (string.IsNullOrWhiteSpace(next)) next = null;
                if (next == autoExpression.EffectiveExpression) return; // 无变化：不重复写参数、不重启服务
                autoExpression.EffectiveExpression = next;
                petOps.SetExpression(next);
                ApplyLinkage();
            }

            // 联动服务启停：同一时刻只有一个联动在跑（game > music），因此两者不会抢占。
            // 手柄/口型都只在桌宠活跃（可见且亮屏）时运行：隐藏/关屏期间停掉轮询与音频采集，
            // 不在后台继续听输入。
            // 口型侧：是否真的开始采集还由 LipSyncService 内部按 LipSyncEnabled 把关，
            //         这里不重复判断（重复判断会让总开关重新勾选时服务的 music 态已被清掉、采不回来）。
            void ApplyLinkage()
            {
                // 手柄联动只在当前模型确实登记了游戏表情时开启：表情不存在时模型不会显示手柄，
                // 用户按键看不到任何反馈，继续轮询只是白耗 CPU。
                // 口型不受此限制——模型总有嘴，表情缺失时口型律动照常工作。
                // 判定本身是纯函数（PetLinkagePlan），由 Core 测试锁住「隐藏即全停」「game 优先」。
                var gameExpression = settings.AutoExpressionGameExpression;
                var hasGameExpression = gameExpression.Length > 0
                    && expressions.GetExpressionNames()
                        .Any(name => string.Equals(name, gameExpression, StringComparison.OrdinalIgnoreCase));
                var plan = PetLinkagePlan.DecideLinkage(
                    petOps.IsActive,
                    settings.GamepadEnabled,
                    hasGameExpression,
                    autoExpression.EffectiveExpression,
                    gameExpression,
                    settings.AutoExpressionMusicExpression);
                petOps.SetGamepadEnabled(plan.Gamepad);
                if (plan.Gamepad) gamepad.Start(); else gamepad.Stop();
                if (plan.LipSync) lipSync.Start(); else lipSync.Stop();
            }

            petOps.SetGazeFollow(settings.GazeFollowEnabled);
            petOps.SetFpsVisible(settings.IsShowFps);
            // 应用持久化的初始状态（订阅只响应变化，初始值需显式应用一次）。
            // 此时模型尚未加载，表情由窗口侧缓存、模型就绪后补设。
            ApplyExpression();
            ApplyAutoStart(); // 开机自启：启动时按设置重写一次注册表项（exe 移动后自动刷新路径）

            try
            {
                window.Show();
                Logger.Information("Window shown visible={Visible} hwnd={Hwnd}", window.IsVisible, window.TryGetPlatformHandle()?.Handle);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "window.Show() failed");
            }

            // 显示器电源事件：复用桌宠窗口句柄注册，把回调挂进该窗口的 WndProc 钩子链。
            // 必须在 Show() 之后启动——依赖已创建的 HWND；事件在 UI 线程消息泵中触发，
            // 直接调用即可。关屏时无人观看，停掉渲染链省 CPU/GPU（微软 Power Setting
            // GUIDs 文档的推荐用法）；亮屏恢复
            var power = _provider.GetRequiredService<IPowerNotificationService>();
            power.DisplayPowerChanged += petOps.SetDisplayPower;
            power.Start(window);
            // 启动时按设置应用一次：Show() 里的 ActiveChanged 已经排了一次刷新，这里补一次调用，
            // 不依赖「订阅早于 Show()」这个隐式顺序（否则改了顺序会变成联动永远不启动）。
            ApplyAutoExpression();
            ApplyLinkage();

            // 对话窗口热键（Ctrl+Alt+Space）：同样复用桌宠窗口句柄，须在 Show() 之后注册
            _provider.GetRequiredService<IAppWindowService>().Start(window);

            _provider.GetRequiredService<ITrayService>().Show(this, desktop);

            // 开发验收：--open-ui 启动即呼出 SPA 主窗口（正式启动默认隐藏）
            if (args.Contains("--open-ui"))
            {
                Logger.Information("opening ui at startup (--open-ui)");
                _provider.GetRequiredService<IAppWindowService>().Toggle(window);
            }

            // 定时任务调度：对话层已就绪并订阅了 Triggered，此时启动可避免漏掉启动瞬间到点的任务
            _provider.GetRequiredService<ChatTriggerRouter>();
            _provider.GetRequiredService<IScheduledTaskService>().Start();

            // 退出时统一 Dispose 容器（收集 AutoExpressionService/LocalFileServer/TrayService 等 IDisposable）
            desktop.Exit += (_, _) =>
            {
                Logger.Information("Application exit, disposing service provider");
                _provider?.Dispose();
                _provider = null;
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
