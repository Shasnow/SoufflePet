// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Serilog;
using SoufflePet.Utils;

namespace SoufflePet.Presentation.Windows.Web;

/// <summary>
/// React SPA 主窗口：唯一常驻的 WebView2 窗口，关闭只隐藏；
/// 隐藏期间挂起 WebView2 渲染（不销毁），呼出即恢复原页面。
/// 只负责窗口外观/几何/拖拽缩放/焦点与 WebView 生命周期；业务状态全部经 WebBridgeServer。
/// </summary>
public sealed partial class AppWebWindow : Window, IAppWindowCommands
{
    private static readonly ILogger Logger = Log.ForContext<AppWebWindow>();

    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;

    private const int GwlStyle = -16;
    private const int WsThickFrame = 0x00040000;

    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpDoNotRound = 1;
    private const int DwmwcpRound = 2;
    private const int DwmColorDefault = unchecked((int)0xFFFFFFFF);
    private const int DwmColorNone = unchecked((int)0xFFFFFFFE);

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNoTopmost = new(-2);

    private readonly ThemeService _theme;
    private readonly UiMode _mode;
    private readonly ILocalFileServer _server;
    private readonly WebDevServer _devServer;
    private readonly SouffleSettings _settings;
    private readonly NativeWebView _view;
    private readonly WebBridgeServer _bridge;
    private readonly ChatRpc _rpc;
    private Uri? _appOrigin;

    /// <summary>WebView2 适配器句柄（取 ICoreWebView2Controller 用）；适配器重建时刷新。</summary>
    private IPlatformHandle? _webViewHandle;

    private bool _allowClose;
    private bool _closed;
    private bool _positioned;
    private bool _hasNormalGeometry;
    private double _normalWidth = 1120;
    private double _normalHeight = 760;
    private PixelPoint _normalPosition;

    /// <summary>
    /// 最近一次失去焦点前是否处于前台：点击桌宠会把主窗口顶掉（前台变成同进程的桌宠窗口），
    /// 这种失焦要保持 true；被其它应用切走时置 false。Toggle 据此区分「已在前台」和「被遮挡在后台」。
    /// </summary>
    private bool _wasForeground;

    public AppWebWindow(
        SouffleSettings settings,
        MemoryProfile memory,
        ILocalFileServer files,
        ThemeService theme,
        IStatisticsService statistics,
        ChatSessionManager sessions,
        IMcpToolService mcpTools,
        IMcpConfigStore mcpConfig,
        ILlmModelCatalog catalog,
        ISkillService skills,
        IPluginService plugins,
        PluginUiService pluginUi,
        IScheduledTaskService scheduler,
        ILive2DModelService models,
        IUiDispatcher ui,
        UiMode mode,
        DataTransferService dataTransfer,
        WebDevServer devServer)
    {
        _theme = theme;
        _mode = mode;
        _server = files;
        _devServer = devServer;
        _settings = settings;

        Title = $"{settings.PetName} · SoufflePet";
        Width = 1120;
        Height = 760;
        MinWidth = 400;
        MinHeight = 520;
        CanResize = true;
        ShowInTaskbar = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowDecorations = WindowDecorations.None;
        Topmost = false;
        // 窗口背景只用于 WebView 绘制前的兜底底色，跟随外观模式，避免浅色主题下露黑边。
        Background = new SolidColorBrush(theme.GetTheme().Mode == ThemeModes.Light
            ? Color.FromRgb(0xF4, 0xF4, 0xF5)
            : Color.FromRgb(0x1B, 0x1C, 0x1E));

        _view = new NativeWebView { Background = Background };
        _view.AdapterCreated += OnAdapterCreated;
        _view.AdapterDestroyed += OnAdapterDestroyed;
        _view.EnvironmentRequested += OnEnvironmentRequested;
        _view.NavigationStarted += OnNavigationStarted;
        _view.NewWindowRequested += OnNewWindowRequested;
        Content = _view;

        var settingsApi = new SettingsApi(
            this, settings, memory, theme, catalog, mcpConfig, mcpTools, skills, plugins, scheduler, sessions,
            models, files, ui, dataTransfer);
        _rpc = new ChatRpc(this, sessions, settings, theme, statistics, files, mcpTools, mcpConfig, skills, settingsApi, pluginUi, plugins);
        _bridge = new WebBridgeServer(
            _view,
            files,
            _rpc);
        _bridge.PageReady += OnPageReady;
        _theme.Changed += OnThemeChanged;
        settings.PropertyChanged += OnSettingsChanged;

        Opened += OnOpened;
        Closing += OnClosing;
        Closed += OnClosed;
        Activated += (_, _) => _wasForeground = true;
        // 失焦时区分是谁抢走的：同桌宠窗口（同进程）抢走说明主窗口本来就在前台，
        // 点到桌宠是想收起；被其它应用抢走则说明主窗口被压在后台。
        Deactivated += (_, _) => _wasForeground = IsOwnProcessForeground();
        PositionChanged += (_, _) => CaptureNormalGeometry();
        SizeChanged += (_, _) => CaptureNormalGeometry();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty)
            {
                ApplyWindowFrame();
                PublishWindowState();
                CaptureNormalGeometry();
            }
        };

        LoadPage();
    }

    /// <summary>从热键/托盘/戳一戳呼出：首次恢复几何/停靠，之后显示并强制提到前台。</summary>
    public void ShowNear(Window anchor)
    {
        if (!_positioned)
        {
            RestoreGeometry(anchor);
            _positioned = true;
        }

        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        SetWebViewVisible(true);
        BringToForeground();
        FocusInput();
        _bridge.RefreshSnapshot();
        PublishWindowState();
    }

    /// <summary>窗口上一次（被桌宠顶掉前）是否处于前台；供 Toggle 判断该收起还是提到前台。</summary>
    public bool WasForeground => _wasForeground;

    /// <summary>
    /// 把窗口带到前台。SetForegroundWindow 在前台属于其它进程时会被前台锁拒绝，
    /// 这时退化为「临时置顶再取消置顶」，至少把窗口抬到普通窗口之上，而不是留在后台。
    /// </summary>
    private void BringToForeground()
    {
        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd != IntPtr.Zero && !SetForegroundWindow(hwnd))
        {
            SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoSize | SwpNoMove);
            SetWindowPos(hwnd, HwndNoTopmost, 0, 0, 0, 0, SwpNoSize | SwpNoMove);
            SetForegroundWindow(hwnd);
        }

        Activate();
    }

    private static bool IsOwnProcessForeground()
    {
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero) return false;
        GetWindowThreadProcessId(foreground, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    /// <summary>关闭按钮/热键第二次：隐藏到托盘，并记住几何。</summary>
    public void HideAndSave()
    {
        CaptureNormalGeometry();
        SaveGeometry();
        // 窗口隐藏后 WebView2 不该继续出帧：挂起渲染，呼出时再恢复（页面与状态保留）。
        SetWebViewVisible(false);
        Hide();
        PublishWindowState();
    }

    public void CloseForShutdown()
    {
        _allowClose = true;
        CaptureNormalGeometry();
        SaveGeometry();
        Close();
    }

    /// <summary>聚焦输入框：WebView 的 Focus 返回值不可靠，OS 焦点实际会进容器；再让页面聚焦 composer。</summary>
    public void FocusInput()
    {
        Activate();
        _view.Focus();
        if (_bridge.IsPageReady) _ = FocusComposerAsync();
    }

    public void BeginDrag()
    {
        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;

        // 系统的拖拽贴边（拖到屏幕顶部最大化、拖到左右边缘对半分）只对带缩放边框的窗口生效。
        // WindowDecorations.None 让 Avalonia 不设 WS_THICKFRAME，所以只在拖拽期间临时补上，
        // 结束后立刻清掉：长期带着它会让 Avalonia 的客户区↔窗口矩形换算（AdjustWindowRectEx）
        // 多算一圈边框，程序化设置的窗口尺寸每次都会被撑大一点。
        var style = GetWindowLong(hwnd, GwlStyle);
        SetWindowLong(hwnd, GwlStyle, style | WsThickFrame);
        try
        {
            NativeMethods.ReleaseCapture();
            NativeMethods.SendMessage(hwnd, NativeMethods.WmNcLButtonDown, NativeMethods.HtCaption, IntPtr.Zero);
            ClampMaximizedToWorkArea(hwnd);
        }
        finally
        {
            // 只清自己那一位：拖拽期间 Avalonia 可能已重算过样式（贴边最大化就会触发），
            // 直接写回拖拽前的值会把 WS_MAXIMIZE 一起抹掉，窗口会掉回普通状态。
            var current = GetWindowLong(hwnd, GwlStyle);
            SetWindowLong(hwnd, GwlStyle, current & ~WsThickFrame);
        }
    }

    /// <summary>
    /// 贴边最大化后把窗口矩形夹回工作区。带 WS_THICKFRAME 的窗口最大化时会被系统放大到工作区之外
    /// （四边各多一圈边框），而 Avalonia 把整个窗口矩形当作客户区返回，不夹回来的话页面会比屏幕
    /// 大一圈、边缘被裁掉。窗口矩形就是客户区，所以直接改窗口矩形即可，最大化状态保持不变。
    /// </summary>
    private void ClampMaximizedToWorkArea(IntPtr hwnd)
    {
        if (!IsZoomed(hwnd)) return;
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;
        var work = screen.WorkingArea;
        SetWindowPos(hwnd, IntPtr.Zero, work.X, work.Y, work.Width, work.Height, SwpNoZOrder | SwpNoActivate);
    }

    public void BeginResize(string edge)
    {
        if (WindowState == WindowState.Maximized) return;

        var hit = edge switch
        {
            "l" => HtLeft,
            "r" => HtRight,
            "t" => HtTop,
            "b" => HtBottom,
            "lt" => HtTopLeft,
            "rt" => HtTopRight,
            "lb" => HtBottomLeft,
            "rb" => HtBottomRight,
            _ => 0,
        };
        if (hit == 0) return;

        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;
        if (!GetCursorPos(out var point)) return;

        NativeMethods.ReleaseCapture();
        NativeMethods.SendMessage(hwnd, NativeMethods.WmNcLButtonDown, hit, MakeLParam(point.X, point.Y));
    }

    public void Minimize() => WindowState = WindowState.Minimized;

    public void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>切换置顶：立即改窗口层级、落盘并广播，页面按钮据此同步激活态。</summary>
    public void ToggleAlwaysOnTop()
    {
        Topmost = !Topmost;
        try
        {
            // 置顶时提到前台，避免窗口被其他置顶窗口压住后看起来「没生效」
            if (Topmost) Activate();
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "activate after topmost failed");
        }

        SaveGeometry();
        PublishWindowState();
    }

    public void HideWindow() => HideAndSave();

    /// <summary>向页面推一条 toast（M2 用于“尚未接入”的占位说明）。</summary>
    public void Notify(string text, string level = "info") =>
        _bridge.PublishEvent("toast", new { level, text });

    public WindowStateDto GetWindowState() => new(IsVisible, WindowState == WindowState.Maximized, Topmost);

    public async Task<IReadOnlyList<string>> PickFilesAsync()
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择附件",
                AllowMultiple = true,
            });

            return [.. files.Select(file => file.TryGetLocalPath())
                .Where(path => !string.IsNullOrEmpty(path))
                .Select(path => path!)];
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "pick attachments failed");
            return [];
        }
    }

    public async Task<string?> PickFileAsync(string title, IReadOnlyList<string> extensions)
    {
        try
        {
            var types = extensions.Count == 0
                ? null
                : new List<FilePickerFileType>
                {
                    new(title) { Patterns = [.. extensions.Select(extension => $"*{extension}")] },
                };

            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                FileTypeFilter = types,
            });

            return files.Count == 0 ? null : files[0].TryGetLocalPath();
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "pick file failed title={Title}", title);
            return null;
        }
    }

    public async Task<string?> PickSaveFileAsync(string title, string suggestedName, IReadOnlyList<string> extensions)
    {
        try
        {
            var types = extensions.Count == 0
                ? null
                : new List<FilePickerFileType>
                {
                    new(title) { Patterns = [.. extensions.Select(extension => $"*{extension}")] },
                };

            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = title,
                SuggestedFileName = suggestedName,
                DefaultExtension = extensions.Count == 0 ? null : extensions[0].TrimStart('.'),
                FileTypeChoices = types,
                ShowOverwritePrompt = true,
            });

            return file?.TryGetLocalPath();
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "pick save file failed title={Title}", title);
            return null;
        }
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
            });

            return folders.Count == 0 ? null : folders[0].TryGetLocalPath();
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "pick workspace folder failed");
            return null;
        }
    }

    public async Task<ClipboardImage?> ReadClipboardImageAsync()
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return null;

            using var data = await clipboard.TryGetDataAsync();
            if (data is null) return null;

            var bitmap = await data.TryGetBitmapAsync();
            if (bitmap is null) return null;

            using var stream = new MemoryStream();
#pragma warning disable CS0618 // 12.x 推荐 BitmapEncoderOptions，但默认 PNG 编码足够；等该 API 稳定后再迁移
            bitmap.Save(stream);
#pragma warning restore CS0618
            return new ClipboardImage(stream.ToArray(), $"剪贴板-{DateTime.Now:HHmmss}.png");
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "read clipboard image failed");
            return null;
        }
    }

    private void LoadPage()
    {
        // 即使 WebDev 也启动本地服务器：页面里的 /local-file、/state 由 Vite proxy 转到这里。
        var port = _server.Start();
        if (_mode.WebDev)
        {
            _ = LoadDevPageAsync(port);
            return;
        }
        NavigateToPage($"http://localhost:{port}/app/index.html");
    }

    /// <summary>等待（必要时自动拉起）Vite dev server；不可用时回退到内置 wwwroot 产物。</summary>
    private async Task LoadDevPageAsync(int localPort)
    {
        var ready = false;
        try
        {
            ready = await _devServer.EnsureStartedAsync(localPort).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "ensure vite dev server failed");
        }

        if (!ready) Logger.Warning("vite dev server unavailable; falling back to built wwwroot");
        var baseUrl = ready ? WebDevServer.PageUrl : $"http://localhost:{localPort}/app/index.html";
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => NavigateToPage(baseUrl));
    }

    private void NavigateToPage(string baseUrl)
    {
        if (_closed) return;
        _appOrigin = new Uri(baseUrl);
        var theme = _theme.GetTheme();
        var accent = Uri.EscapeDataString(theme.Accent);
        var mode = Uri.EscapeDataString(theme.Mode);
        var preference = Uri.EscapeDataString(theme.ModePreference);
        _view.Source = new Uri($"{baseUrl}?accent={accent}&mode={mode}&modePreference={preference}");
        Logger.Information("react ui loading {Url}", _view.Source);
    }

    private void RestoreGeometry(Window anchor)
    {
        if (UiWindowStore.Load() is { } saved)
        {
            Width = Math.Max(MinWidth, saved.Width);
            Height = Math.Max(MinHeight, saved.Height);
            var position = WindowPlacement.ClampToWorkingArea(
                this,
                new PixelPoint(saved.X, saved.Y),
                Width,
                Height);
            Position = position;
            _normalPosition = position;
            _normalWidth = Width;
            _normalHeight = Height;
            _hasNormalGeometry = true;
            if (saved.Maximized) WindowState = WindowState.Maximized;
            Topmost = saved.AlwaysOnTop;
            return;
        }

        WindowPlacement.PositionNear(this, anchor, 1120, 760);
        _normalPosition = Position;
        _normalWidth = Width;
        _normalHeight = Height;
        _hasNormalGeometry = true;
    }

    private void CaptureNormalGeometry()
    {
        if (WindowState != WindowState.Normal) return;
        var width = Bounds.Width > 0 ? Bounds.Width : Width;
        var height = Bounds.Height > 0 ? Bounds.Height : Height;
        if (width <= 0 || height <= 0) return;
        _normalWidth = width;
        _normalHeight = height;
        _normalPosition = Position;
        _hasNormalGeometry = true;
    }

    private void SaveGeometry()
    {
        if (!_hasNormalGeometry) CaptureNormalGeometry();
        UiWindowStore.Save(new UiWindowState(
            _normalPosition.X,
            _normalPosition.Y,
            Math.Max(MinWidth, _normalWidth),
            Math.Max(MinHeight, _normalHeight),
            WindowState == WindowState.Maximized,
            Topmost));
    }

    private void PublishWindowState()
    {
        try
        {
            _bridge.PublishWindowState(GetWindowState());
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "publish window state failed");
        }
    }

    private void OnThemeChanged(object? sender, ThemeDto e)
    {
        // 主题变化可能来自线程池（如 pickBackground 在文件对话框之后接着执行），
        // 改窗口画刷必须回到 UI 线程，否则抛跨线程异常并连带丢掉 host.theme 推送。
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => OnThemeChanged(sender, e));
            return;
        }

        try
        {
            Background = new SolidColorBrush(e.Mode == ThemeModes.Light
                ? Color.FromRgb(0xF4, 0xF4, 0xF5)
                : Color.FromRgb(0x1B, 0x1C, 0x1E));
            _view.Background = Background;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "apply theme background failed");
        }

        try
        {
            _bridge.PublishTheme(e);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "publish theme failed");
        }
    }

    private void OnPageReady()
    {
        // 首次 hello 后页面才有 __bridge.receive；补发窗口状态并让 composer 拿焦点。
        PublishWindowState();
        _ = InstallPageGuardsAsync();
        if (IsVisible) FocusInput();
    }

    /// <summary>
    /// 关闭页面默认右键菜单（保留输入框/可编辑区与已有文本选择，复制仍然可用）。
    /// DevTools 在 Release 已由 WebView 默认关闭；页面本身也没有远程内容，CSP 由 LocalFileServer 下发。
    /// </summary>
    private async Task InstallPageGuardsAsync()
    {
        const string script = """
            (() => {
              if (window.__souffleGuards) return;
              window.__souffleGuards = true;
              document.addEventListener('contextmenu', (event) => {
                const target = event.target;
                if (target && target.closest && target.closest('input, textarea, [contenteditable="true"]')) return;
                if (window.getSelection && String(window.getSelection())) return;
                event.preventDefault();
              });
            })();
            """;
        try
        {
            await _view.InvokeScript(script);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "install page guards failed");
        }
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        ApplyWindowFrame();
        FocusInput();
        PublishWindowState();
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose)
        {
            CaptureNormalGeometry();
            SaveGeometry();
            return;
        }

        e.Cancel = true;
        HideAndSave();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _theme.Changed -= OnThemeChanged;
        _settings.PropertyChanged -= OnSettingsChanged;
        _view.AdapterCreated -= OnAdapterCreated;
        _view.AdapterDestroyed -= OnAdapterDestroyed;
        _view.EnvironmentRequested -= OnEnvironmentRequested;
        _view.NavigationStarted -= OnNavigationStarted;
        _view.NewWindowRequested -= OnNewWindowRequested;
        _bridge.PageReady -= OnPageReady;
        _bridge.Dispose();
        _rpc.Dispose();
    }

    /// <summary>
    /// 适配器重建（首次挂载 / WebView2 恢复）后刷新句柄，并按当前窗口可见性重新应用挂起状态：
    /// 进程崩溃恢复出的新控制器默认可见，窗口仍隐藏时必须再置为不可见。
    /// </summary>
    private void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        _webViewHandle = e.TryGetPlatformHandle();
        SetWebViewVisible(IsVisible);
    }

    private void OnAdapterDestroyed(object? sender, WebViewAdapterEventArgs e) => _webViewHandle = null;

    /// <summary>只对 WebView2 后端生效；句柄缺失或后端不同（其它平台）时跳过，句柄类型异常首次告警。</summary>
    private void SetWebViewVisible(bool visible) =>
        WebView2Visibility.SetVisible(_webViewHandle ?? _view.TryGetPlatformHandle(), visible);

    /// <summary>人设面板改了称呼后同步任务栏/Alt-Tab 标题；属性变更可能来自 RPC 线程，需切回 UI 线程。</summary>
    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SouffleSettings.PetName)) return;
        var title = $"{_settings.PetName} · SoufflePet";
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Title = title);
    }

    private async Task FocusComposerAsync()
    {
        try
        {
            await _view.InvokeScript(
                "document.querySelector('textarea[aria-label=\"输入消息\"]')?.focus();");
        }
        catch
        {
            // 页面尚未就绪：等 Opened/页面自身 autofocus
        }
    }

    /// <summary>
    /// 只允许 SPA 自己所在的源（内置静态服务器或 Vite dev server）导航。
    /// 其它 http/https 链接交给系统默认浏览器；javascript:/file: 等一律拒绝。
    /// </summary>
    private void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        if (e.Request is not { } target) return;
        if (_appOrigin is not null && IsSameOrigin(target, _appOrigin)) return;

        e.Cancel = true;
        OpenExternal(target);
    }

    /// <summary>页面里的 target="_blank" / window.open 不在应用内开新窗口，外链交给系统浏览器。</summary>
    private void OnNewWindowRequested(object? sender, WebViewNewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (e.Request is { } target) OpenExternal(target);
    }

    private static bool IsSameOrigin(Uri target, Uri origin) =>
        target.Scheme == origin.Scheme
        && string.Equals(target.Host, origin.Host, StringComparison.OrdinalIgnoreCase)
        && target.Port == origin.Port;

    private static void OpenExternal(Uri target)
    {
        if (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps) return;
        try
        {
            Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "open external link failed url={Url}", target);
        }
    }

    private static void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        WebViewProfile.Apply(e);
#if DEBUG
        if (e is WindowsWebView2EnvironmentRequestedEventArgs windows)
            windows.EnableDevTools = true;
#endif
    }

    /// <summary>
    /// 无边框窗口的 DWM 圆角与描边：窗口化时圆角要和页面里的圆角卡片一致；
    /// 最大化时窗口正好铺满工作区，强制圆角和 Windows 默认的 1px 描边会露在屏幕边缘
    /// （四角能透出桌面、四周多出一条亮边），所以最大化时改成直角并去掉描边，还原后恢复。
    /// 低于 Windows 11 时这些属性不存在，DwmSetWindowAttribute 会失败，直接忽略。
    /// </summary>
    private void ApplyWindowFrame()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;

        var maximized = WindowState == WindowState.Maximized;
        var corner = maximized ? DwmwcpDoNotRound : DwmwcpRound;
        var border = maximized ? DwmColorNone : DwmColorDefault;
        try
        {
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));
            DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(int));
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "apply dwm window frame failed");
        }
    }

    private static IntPtr MakeLParam(int x, int y) =>
        (y << 16) | (x & 0xFFFF);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out Point point);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static partial int GetWindowLong(IntPtr hWnd, int index);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static partial int SetWindowLong(IntPtr hWnd, int index, int value);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsZoomed(IntPtr hWnd);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);


    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }
}
