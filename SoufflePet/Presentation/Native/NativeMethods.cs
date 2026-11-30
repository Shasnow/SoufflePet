// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Runtime.InteropServices;

namespace SoufflePet.Presentation.Native;

/// <summary>
/// 窗口拖拽共用的 Win32 声明：桌宠窗口与 React 主窗口都只需要这三个成员，
/// 其余窗口专属的 P/Invoke 与命中测试常量仍留在各自窗口内。
/// </summary>
internal static class NativeMethods
{
    public const uint WmNcLButtonDown = 0x00A1;
    public const int HtCaption = 2;

    [DllImport("user32.dll")]
    public static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
