// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Runtime.InteropServices;
using Avalonia.Platform;
using Serilog;

namespace SoufflePet.Presentation.Windows.Web;

/// <summary>
/// 直接设置 WebView2 控制器的可见性：主窗口隐藏到托盘后让 WebView2 停止渲染与合成，
/// 后台不再出帧。Avalonia 的 WebView 适配器在 Windows 上不实现 IWebViewAdapterWithVisibility，
/// 也不会跟随父窗口隐藏，所以从适配器句柄取 ICoreWebView2Controller 自己设置。
/// 只声明用得到的两个方法（IsVisible 的 get/put），vtable 顺序与 WebView2 SDK 一致。
/// 这里只暂停渲染，不释放 WebView2 内存：主窗口是单例复用、隐藏期间不销毁，
/// </summary>
internal static class WebView2Visibility
{
    private static readonly ILogger Logger = Log.ForContext(typeof(WebView2Visibility));

    /// <summary>句柄类型不符只提示一次，避免每次显隐都刷日志。</summary>
    private static bool _reportedUnsupportedHandle;

    /// <summary>设置 WebView2 渲染可见性；句柄不是 WebView2 后端或控制器尚未创建时跳过（后者属正常时序）。</summary>
    public static void SetVisible(IPlatformHandle? handle, bool visible)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (handle is not IWindowsWebView2PlatformHandle webView2)
        {
            // 句柄类型不符多为后端/适配器变化，功能会静默失效：首次提示一次便于排查
            if (handle is not null && !_reportedUnsupportedHandle)
            {
                _reportedUnsupportedHandle = true;
                Logger.Warning(
                    "webview2 visibility skipped: handle type {HandleType} is not WebView2",
                    handle.GetType().FullName);
            }

            return;
        }

        var controller = webView2.CoreWebView2Controller;
        // 控制器尚未创建属正常时序（适配器刚建、页面未起），保持静默
        if (controller == IntPtr.Zero) return;

        ICoreWebView2Controller? com = null;
        try
        {
            // GetObjectForIUnknown 只加一次引用，不接管适配器持有的原指针；用完显式释放。
            com = Marshal.GetObjectForIUnknown(controller) as ICoreWebView2Controller;
            if (com is null)
            {
                Logger.Warning("webview2 visibility skipped: controller does not expose ICoreWebView2Controller");
                return;
            }

            var hr = com.put_IsVisible(visible);
            if (hr != 0) Logger.Warning("webview2 put_IsVisible({Visible}) failed hr={Hr}", visible, hr);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "set webview2 visible={Visible} failed", visible);
        }
        finally
        {
            if (com is not null) Marshal.ReleaseComObject(com);
        }
    }

    /// <summary>
    /// ICoreWebView2Controller（WebView2 SDK 的 WebView2.h）：只保留 IsVisible 的 get/put 两槽。
    /// TODO: 这是 Windows 适配器尚未实现 IWebViewAdapterWithVisibility 时的临时做法；
    /// 待 Avalonia 在 Windows 上提供该接口后，改用官方的 IWebViewAdapterWithVisibility.SetVisible。
    /// 引用：https://learn.microsoft.com/microsoft-edge/webview2/reference/win32/icorewebview2controller
    /// </summary>
    [ComImport]
    [Guid("4D00C0D1-9434-4EB6-8078-8697A560334F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICoreWebView2Controller
    {
        [PreserveSig]
        int get_IsVisible([MarshalAs(UnmanagedType.Bool)] out bool isVisible);

        [PreserveSig]
        int put_IsVisible([MarshalAs(UnmanagedType.Bool)] bool isVisible);
    }
}
