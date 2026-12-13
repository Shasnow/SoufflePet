// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Runtime.InteropServices;

namespace SoufflePet.Presentation.Native;

/// <summary>
/// 窗口拖拽共用的 Win32 声明：桌宠窗口与 React 主窗口都只需要这三个成员，
/// 其余窗口专属的 P/Invoke 与命中测试常量仍留在各自窗口内。
/// </summary>
internal static partial class NativeMethods
{
    public const uint WmNcLButtonDown = 0x00A1;
    public const int HtCaption = 2;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ReleaseCapture();

    // EntryPoint 必须点名 W 版：LibraryImport 按精确名字查找，不会像 DllImport 那样按 CharSet 补后缀，
    // 而 user32 只有 SendMessageA / SendMessageW 两个导出，无后缀的 SendMessage 会 EntryPointNotFoundException
    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    public static partial IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
