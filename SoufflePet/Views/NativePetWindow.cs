// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Serilog;
using SoufflePet.Models;
using SoufflePet.native;
using SoufflePet.Services;
using SoufflePet.Utils;

namespace SoufflePet.Views;

/// <summary>原生渲染版桌宠窗口：Live2DCSharpSDK + OpenGL，不依赖 WebView。</summary>
public class NativePetWindow : Window, IPetWindow
{
    private static readonly ILogger Logger = Log.ForContext<NativePetWindow>();

    private readonly NativePetControl _control;
    private readonly SouffleSettings _settings;
    private readonly DispatcherTimer _renderTimer;

    /// <summary>手柄输入服务：供应渲染层读取的输入快照，启停由组合根按活跃状态统一把关。</summary>
    private readonly IGamepadService _gamepad;

    /// <summary>上一次上报的活跃状态（可见 且 亮屏）：<see cref="IPetWindow.IsActive" /> 的唯一来源。</summary>
    private bool _active;

    /// <summary>窗口是否已关闭：关闭后不再改定时器与活跃状态，避免把定时器挂在已回收的窗口上。</summary>
    private bool _closed;

    /// <summary>右键菜单与其中的「切换模型」「切换表情」「切换动作」子菜单：子项每次弹出前重建。</summary>
    private readonly MenuFlyout _petMenu;
    private readonly MenuItem _modelMenu;
    private readonly MenuItem _expressionMenu;
    private readonly MenuItem _motionMenu;

    /// <summary>帧率采样起点与期间累计的渲染帧数（每满 1 秒刷新一次显示）。</summary>
    private DateTime _fpsSampleTime = DateTime.Now;
    private int _fpsAccum;

    /// <summary>右上角帧率叠加层（当前帧率），托盘"显示帧率"开关控制显隐。</summary>
    private readonly Border _fpsBadge;
    private readonly TextBlock _fpsText;

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private const uint WmNcLButtonDown = 0x00A1;
    private static readonly IntPtr HtCaption = new(2);

    private const int GwlExstyle = -20;
    private const long WsExTransparent = 0x00000020;
    private const long WsExLayered = 0x00080000;
    private const uint LwaAlpha = 0x2;
    private const int VkLbutton = 0x01;
    private const int VkRbutton = 0x02;
    private const int VkMbutton = 0x04;
    private bool _clickThrough;

    /// <summary>目光跟随开关（托盘勾选项）：关闭时不再把光标坐标喂给控制层。</summary>
    private bool _gazeFollow = true;

    /// <summary>是否已完成首次定位（Opened 每次显示都会触发，位置只设一次）。</summary>
    private bool _positioned;

    /// <summary>显示器电源状态（false=屏已关）：关屏期间停渲染链，亮屏恢复。</summary>
    private bool _displayOn = true;

    /// <summary>隐藏超时卸载模型：到点后请求渲染线程释放显存，恢复显示时首帧重新加载。</summary>
    private readonly DispatcherTimer _unloadTimer = new() { Interval = ModelUnloadDelay };

    /// <summary>隐藏多久后释放模型显存：太短会在频繁开关时反复重载，太长则显存一直占着。</summary>
    private static readonly TimeSpan ModelUnloadDelay = TimeSpan.FromMinutes(1);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    public NativePetWindow(SouffleSettings settings, ILipSyncService lipSync, IGamepadService gamepad,
        IAppWindowService appWindow)
    {
        Title = "SoufflePet";
        Width = 480;
        Height = 680;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        WindowDecorations = WindowDecorations.None;
        Topmost = true;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;

        _control = new NativePetControl(settings);
        _settings = settings;
        _gamepad = gamepad;

        // 右上角帧率叠加层：半透明底保证任意背景下可读，不参与命中检测（穿透判定读的是 GL 帧缓冲）
        _fpsText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 12,
            Text = "0",
        };
        _fpsBadge = new Border
        {
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 10, 0),
            Background = new SolidColorBrush(Color.FromArgb(110, 0, 0, 0)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Child = _fpsText,
        };
        Content = new Grid { Children = { _control, _fpsBadge } };

        // 定时器只负责输入侧与统计，不驱动 GL 重绘：重绘由渲染回调自续帧
        // （跟随合成器帧时钟 / 显示器 vsync），不限帧。
        // 不在这里启动：与 GL 续帧同一门控，由 ControlRenderLoop 在「可见 且 亮屏」时拉起。
        _renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _renderTimer.Tick += (_, _) =>
        {
            TrackGlobalCursor();
            UpdateClickThrough();
            UpdateFps();                                        // 每满 1 秒刷新一次帧率显示
            _control.SetLipSync(lipSync.CurrentLevel);          // 口型律动音量每帧推给渲染层
            _control.SetLipSyncWide(lipSync.CurrentWideLevel);  // 口型水平宽窄每帧推给渲染层
            _control.SetGamepadInput(_gamepad.State);           // 手柄输入快照喂给渲染层（服务内部 30Hz 轮询）
        };

        // 隐藏超时后卸载模型释放显存：到点请求渲染线程释放，恢复显示时停表并由首帧重新加载
        _unloadTimer.Tick += OnUnloadTick;

        // 窗口可见性 或 显示器电源：两者都允许才拉起渲染链（关屏/隐藏时停，恢复时立即拉起）。
        // 用 ControlRenderLoop 而非直接读 IsVisible，状态门控集中在一处，避免两条路径互相覆盖
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) ControlRenderLoop();
        };

        // 右键交互菜单：戳一戳 = 先播 TapBody 反应动作/表情，再发起一轮对话唤醒桌宠
        var pokeItem = new MenuItem { Header = "戳一戳" };
        pokeItem.Click += (_, _) =>
        {
            _control.PlayPokeReaction();
            appWindow.WakeByPoke(this);
        };
        // 摸摸头 = 先播 TapHead 反应动作/表情，再发起一轮对话唤醒桌宠
        var patItem = new MenuItem { Header = "摸摸头" };
        patItem.Click += (_, _) =>
        {
            _control.PlayHeadPatReaction();
            appWindow.WakeByHeadPat(this);
        };
        // 「切换模型」子项每次弹出前按设置重建：导入/移除模型后不用重启即可看到新列表，
        // 当前模型的勾选也随之下标同步；点选只改下标，重载由 App 的设置变更订阅统一触发
        _modelMenu = new MenuItem { Header = "切换模型" };
        // 「切换表情 / 切换动作」同样在弹出前重建：列表来自当前模型登记的表情与动作组，
        // 切换模型后自动跟着变；表情用单选勾选标出当前生效的那个
        _expressionMenu = new MenuItem { Header = "切换表情" };
        _motionMenu = new MenuItem { Header = "切换动作" };
        RebuildModelMenu();
        RebuildExpressionMenu();
        RebuildMotionMenu();
        _petMenu = new MenuFlyout
        {
            Items = { pokeItem, patItem, _modelMenu, _expressionMenu, _motionMenu }
        };
        _petMenu.Opening += (_, _) =>
        {
            RebuildModelMenu();
            RebuildExpressionMenu();
            RebuildMotionMenu();
        };

        // 交互：
        // - 左键按住拖动（位移 > 6px）→ 系统级拖拽窗口
        // - 左键单击 → 呼出 / 收起 LLM 对话窗口
        // - 右键 → 在光标处弹出交互菜单（戳一戳 / 摸摸头）
        // - 滚轮 → 缩放模型
        // - 中键按住拖动 → 移动模型在窗口内的位置（不移动窗口）
        Point? pressPoint = null;
        Point? modelDragPoint = null;
        PointerPressed += (_, e) =>
        {
            var props = e.GetCurrentPoint(this).Properties;
            if (props.IsLeftButtonPressed)
            {
                pressPoint = e.GetPosition(this);
            }
            else if (props.IsMiddleButtonPressed)
            {
                modelDragPoint = e.GetPosition(this);
                e.Pointer.Capture(this); // 光标拖出窗口边界后仍能收到移动事件
            }
        };
        PointerMoved += (_, e) =>
        {
            // 目光跟随由 TrackGlobalCursor 全局轮询负责（PointerMoved 只在窗口内触发），
            // 这里只处理按住拖动判定。
            var pos = e.GetPosition(this);

            // 中键拖模型：按 DIP 增量移动模型显示位置
            if (modelDragPoint is not null)
            {
                _control.MoveModelBy(
                    (float)(pos.X - modelDragPoint.Value.X),
                    (float)(pos.Y - modelDragPoint.Value.Y));
                modelDragPoint = pos;
                return;
            }

            if (pressPoint is null) return;
            var dx = pos.X - pressPoint.Value.X;
            var dy = pos.Y - pressPoint.Value.Y;
            if (dx * dx + dy * dy < 36) return; // 位移 < 6px 不算拖拽
            pressPoint = null;                 // 进入系统拖拽模态后不再响应单击
            var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (hwnd == IntPtr.Zero) return;
            ReleaseCapture();
            SendMessage(hwnd, WmNcLButtonDown, HtCaption, IntPtr.Zero);
        };
        PointerReleased += (_, e) =>
        {
            var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
            if (kind == PointerUpdateKind.MiddleButtonReleased)
            {
                modelDragPoint = null;
                e.Pointer.Capture(null);
                return;
            }
            // 右键在释放时弹出菜单：light-dismiss 监听的是"按下"，若在按下时弹出会被随后的释放立即收起
            if (kind == PointerUpdateKind.RightButtonReleased)
            {
                _petMenu.ShowAt(this, showAtPointer: true);
                return;
            }
            if (pressPoint is null) return;
            pressPoint = null;
            appWindow.Toggle(this, fromPet: true);
        };
        PointerWheelChanged += (_, e) =>
        {
            Logger.Debug("Wheel delta={Delta}", e.Delta.Y);
            _control.Zoom(e.Delta.Y > 0 ? 1.1f : 1f / 1.1f);
        };

        Opened += (_, _) =>
        {
            // WS_EX_TRANSPARENT 只对分层窗口生效，而 Avalonia 12 的透明窗口并不挂
            // WS_EX_LAYERED——先补挂上并设不透明度 255（不影响正常渲染），
            // 之后点击穿透只切换 WS_EX_TRANSPARENT 即可。
            EnsureLayered();

            // Opened 在每次 Hide 后再 Show 时都会触发，只在首次显示时定位到右下角，
            // 避免托盘切换显示/隐藏把用户拖动过的窗口位置复原
            if (_positioned) return;
            _positioned = true;

            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            if (screen is null) return;
            var wa = screen.WorkingArea;
            // Position 是物理像素，Bounds 是 DIP，必须乘 RenderScaling（125% 屏 → 1.25）：
            // 否则按 DIP 尺寸算出的定位偏小，窗口底部/右侧会超出显示器
            var scaling = RenderScaling <= 0 ? 1.0 : RenderScaling;
            Position = new PixelPoint(
                wa.Right - (int)(Bounds.Width * scaling),
                wa.Bottom - (int)(Bounds.Height * scaling));
        };
    }

    /// <summary>
    /// 全局鼠标追踪：Avalonia 的 PointerMoved 只在光标位于窗口内时触发，移出窗口后
    /// 视线会定住。这里用 GetCursorPos 轮询屏幕光标（ClientToScreen 换算窗口客户区
    /// 原点），光标在窗口外也持续驱动目光跟随，超出窗口的坐标夹到 [-1,1]。
    /// </summary>
    private void TrackGlobalCursor()
    {
        if (!_gazeFollow || !IsVisible || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (!GlobalCursor.TryGetClientPos(hwnd, out var px, out var py)) return;

        // 光标坐标是物理像素，Bounds 是 DIP，先按 RenderScaling 换算
        var scaling = RenderScaling <= 0 ? 1.0 : RenderScaling;
        var x = (float)(px / scaling / Bounds.Width * 2 - 1);
        var y = (float)(py / scaling / Bounds.Height * 2 - 1);

        // 裁剪坐标：中心原点、y 向上；窗口外光标夹到边界。
        // 基准点（模型双眼中心）的换算在 NativePetControl.OnDrag 内完成。
        _control.OnDrag(Math.Clamp(x, -1f, 1f), -Math.Clamp(y, -1f, 1f));
    }

    /// <summary>
    /// 确保窗口带 WS_EX_LAYERED：WS_EX_TRANSPARENT 的鼠标穿透只在分层窗口上生效。
    /// 设不透明度 255 不改变现有渲染效果。
    /// </summary>
    private void EnsureLayered()
    {
        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
        {
            Logger.Warning("EnsureLayered skipped, hwnd is zero");
            return;
        }
        var style = GetWindowLongPtr(hwnd, GwlExstyle).ToInt64();
        if ((style & WsExLayered) != 0) return;
        SetWindowLongPtr(hwnd, GwlExstyle, (IntPtr)(style | WsExLayered));
        var ok = SetLayeredWindowAttributes(hwnd, 0, 255, LwaAlpha);
        Logger.Information("WS_EX_LAYERED applied hwnd={Hwnd} style=0x{Style:X} sla={Sla}", hwnd, style | WsExLayered, ok);
    }

    /// <summary>
    /// 鼠标穿透：光标没压在模型可见像素上时给窗口挂 WS_EX_TRANSPARENT，点击落到
    /// 下层应用；压在模型上（或按住鼠标期间）恢复交互。命中判定由
    /// NativePetControl 每帧读帧缓冲像素得出。
    /// </summary>
    private void UpdateClickThrough()
    {
        var hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;
        EnsureLayered();

        // 按住鼠标期间保持交互，避免拖拽中途穿透翻转把拖拽交给下层窗口
        // （中键拖模型时模型可能被拖离光标，IsPointerOverModel 会变 false）
        var held = (GetAsyncKeyState(VkLbutton) & 0x8000) != 0
                || (GetAsyncKeyState(VkRbutton) & 0x8000) != 0
                || (GetAsyncKeyState(VkMbutton) & 0x8000) != 0;
        var want = !_control.IsPointerOverModel && !held;
        if (want == _clickThrough) return;
        _clickThrough = want;

        var style = GetWindowLongPtr(hwnd, GwlExstyle).ToInt64();
        style = want ? style | WsExTransparent : style & ~WsExTransparent;
        SetWindowLongPtr(hwnd, GwlExstyle, (IntPtr)style);
    }

    /// <summary>托盘菜单：显示 / 隐藏切换。</summary>
    public void ToggleVisible()
    {
        if (IsVisible) Hide();
        else { Show(); Activate(); }
    }

    /// <summary>托盘菜单：重置模型大小与位置。</summary>
    public void ResetModel()
    {
        _control.ResetModel();
    }

    /// <summary>切换模型 / 模型列表变化后重载：交给渲染线程卸载旧模型再按当前下标加载。</summary>
    public void ReloadModel()
    {
        _control.ReloadModel();
    }

    /// <summary>自动表情联动：转发给控制层切换/清除表情。</summary>
    public void SetExpression(string? name)
    {
        _control.SetExpression(name);
    }

    /// <summary>当前表情：取自模型层，包含"戳一戳"与自动联动切换的结果。</summary>
    public string? CurrentExpression => _control.CurrentExpression;

    /// <summary>托盘菜单：目光跟随开关（关闭时视线回正并停止跟随光标）。</summary>
    public void SetGazeFollow(bool enabled)
    {
        _gazeFollow = enabled;
        _control.SetGazeFollow(enabled);
    }

    /// <summary>托盘菜单：帧率显示开关。</summary>
    public void SetFpsVisible(bool visible)
    {
        _fpsBadge.IsVisible = visible;
    }

    /// <summary>手柄参数驱动开关：转发给渲染层（关闭时参数自动回中）。</summary>
    public void SetGamepadEnabled(bool enabled)
    {
        _control.SetGamepadEnabled(enabled);
    }

    /// <inheritdoc />
    // 显式实现：基类 WindowBase 已有同名 IsActive（键盘焦点），语义不同，避免覆盖
    bool IPetWindow.IsActive => _active;

    /// <inheritdoc />
    public event Action? ActiveChanged;

    /// <inheritdoc />
    public void SetDisplayPower(bool on)
    {
        if (_displayOn == on) return;
        _displayOn = on;
        Logger.Information("display power render={On}", on);
        ControlRenderLoop();
    }

    /// <summary>按"窗口可见 且 显示器亮"决定渲染链与输入轮询启停：关屏/隐藏都停，两者都恢复才拉起。</summary>
    private void ControlRenderLoop()
    {
        if (_closed) return;

        var active = IsVisible && _displayOn;
        _control.SetRenderLoopEnabled(active);

        // 输入侧同源门控：隐藏/关屏期间停掉 16ms 定时器（命中检测、光标跟随、帧率统计与输入推送），
        // 不在后台继续读键盘/光标；手柄等后台服务的启停由组合根响应 ActiveChanged 处理。
        if (active)
        {
            // 恢复时重新计时：否则首秒的帧率分母是整段隐藏时长，会先显示 0
            _fpsSampleTime = DateTime.Now;
            _fpsAccum = 0;
            _renderTimer.Start();
        }
        else
        {
            _renderTimer.Stop();
        }

        // 先处理卸载计时，再通知组合根：处理器的异常不会让计时器停在错误状态
        // （停渲染的同时挂上卸载计时：真隐藏满一分钟后把模型纹理等显存还回去；
        // 重新可见时停表并撤销卸载请求，模型若已释放，首帧会自动重新加载）
        if (active) _unloadTimer.Stop();
        else _unloadTimer.Start();

        if (_active != active)
        {
            _active = active;
            ActiveChanged?.Invoke();
        }
    }

    /// <summary>
    /// 隐藏计时到点：请求渲染线程卸载模型。隐藏窗口仍会响应显式请求的帧，
    /// 一次请求即可；窗口已恢复可见或模型早就卸掉了就什么都不做。
    /// </summary>
    private void OnUnloadTick(object? sender, EventArgs e)
    {
        _unloadTimer.Stop();

        if (IsVisible && _displayOn || !_control.IsModelLoaded) return;

        _control.RequestModelUnload();
    }

    /// <summary>帧率统计：取走渲染层这一秒渲染的帧数，刷新显示。</summary>
    private void UpdateFps()
    {
        if (!_fpsBadge.IsVisible) return;
        _fpsAccum += _control.TakeRenderedFrames();
        var now = DateTime.Now;
        var elapsed = (now - _fpsSampleTime).TotalSeconds;
        if (elapsed < 1) return;
        _fpsSampleTime = now;
        _fpsText.Text = $"{Math.Round(_fpsAccum / elapsed)}";
        _fpsAccum = 0;
    }

    /// <summary>托盘菜单：退出（原生窗口不劫持关闭行为）。</summary>
    public void ExitForShutdown()
    {
        Close();
    }

    /// <summary>关闭时停掉两个定时器并锁住门控：DispatcherTimer 的回调一直引用着窗口，不停表窗口就回收不掉。</summary>
    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _renderTimer.Stop();
        _unloadTimer.Stop();
        base.OnClosed(e);
    }

    /// <summary>
    /// 重建右键菜单的「切换模型」子项：按设置里的模型列表逐项生成，当前模型打勾。
    /// 点选只改下标（随设置落盘），重载由 App 的设置变更订阅统一触发。
    /// </summary>
    private void RebuildModelMenu()
    {
        _modelMenu.Items.Clear();

        for (var i = 0; i < _settings.Live2DModels.Count; i++)
        {
            var index = i;
            var name = _settings.Live2DModels[i].Name;
            var item = new MenuItem
            {
                Header = string.IsNullOrWhiteSpace(name) ? $"模型 {i + 1}" : name,
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = i == _settings.ActiveLive2DModelIndex,
            };
            item.Click += (_, _) =>
            {
                if (index < _settings.Live2DModels.Count) _settings.ActiveLive2DModelIndex = index;
            };
            _modelMenu.Items.Add(item);
        }
    }

    /// <summary>
    /// 重建「切换表情」子项：列表来自当前模型登记的表情，可多选同时激活（勾选框标出已激活项）；
    /// 表情是叠加应用的，多选时按激活顺序合并参数。
    /// </summary>
    private void RebuildExpressionMenu()
    {
        _expressionMenu.Items.Clear();

        var clear = new MenuItem { Header = "清除表情" };
        clear.Click += (_, _) => _control.ClearExpressions();
        _expressionMenu.Items.Add(clear);

        foreach (var expression in _control.ExpressionNames)
        {
            var name = expression;
            var item = new MenuItem
            {
                Header = name,
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = _control.IsExpressionActive(name),
            };
            item.Click += (_, _) => _control.ToggleExpression(name);
            _expressionMenu.Items.Add(item);
        }
    }

    /// <summary>
    /// 重建「切换动作」子项：只有单个动作的组直接平铺成菜单项，多动作的组包一层子菜单，
    /// 避免把几十个动作一次性铺满右键菜单。点选以 Force 优先级立即播放。
    /// </summary>
    private void RebuildMotionMenu()
    {
        _motionMenu.Items.Clear();

        // 首项固定为「清除动作」：部分动作不是循环的，播完会把参数留在末帧状态（换姿势、变装等），
        // 这里停掉动作并把参数写回默认值，恢复模型初始状态
        var reset = new MenuItem { Header = "清除动作" };
        reset.Click += (_, _) => _control.ResetMotion();
        _motionMenu.Items.Add(reset);

        foreach (var group in _control.MotionGroups)
        {
            var count = _control.MotionCount(group);
            if (count <= 0) continue;

            if (count == 1)
            {
                var single = new MenuItem { Header = _control.MotionFileName(group, 0) ?? group };
                single.Click += (_, _) => _control.PlayMotion(group, 0);
                _motionMenu.Items.Add(single);
                continue;
            }

            var parent = new MenuItem { Header = group };
            for (var i = 0; i < count; i++)
            {
                var no = i;
                var child = new MenuItem { Header = _control.MotionFileName(group, no) ?? $"{group}_{no}" };
                child.Click += (_, _) => _control.PlayMotion(group, no);
                parent.Items.Add(child);
            }
            _motionMenu.Items.Add(parent);
        }
    }
}
