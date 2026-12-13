// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Threading;
using Microsoft.Win32.SafeHandles;
using Serilog;

namespace SoufflePet.Presentation.Native;

/// <summary>
///     高精度出帧节拍器：按固定间隔把回调投递到 UI 线程，本身不绘制任何东西。
///     限帧渲染用它决定"什么时候请求下一帧"。
/// </summary>
/// <remarks>
///     不能用 <c>DispatcherTimer</c>：它落在 Win32 <c>WM_TIMER</c> 上，最小粒度约 15.6 ms，
///     实测 60 档的请求间隔在 11~28 ms 之间乱跳——1 秒里既有只隔 2 个垂直同步的帧，
///     也有一掉掉到 5 个的，肉眼看就是"帧率稳不住、不如 VTS 顺"。
///     这里改用 <c>CREATE_WAITABLE_TIMER_HIGH_RESOLUTION</c> 的等待定时器（Win10 1803+，精度约 0.5 ms），
///     按绝对截止时间累加间隔（不累积漂移），到点只做一次极短的 Dispatcher 投递。
/// </remarks>
internal sealed partial class FramePacer : IDisposable
{
    /// <summary>高精度等待定时器（缺了这个标志，SetWaitableTimer 只有系统时钟粒度）。</summary>
    private const uint CreateWaitableTimerHighResolution = 0x00000002;

    private const uint TimerAllAccess = 0x1F0003;

    /// <summary>等出帧线程退出的上限：正常退出是微秒级，超过它说明线程被调度饿死（见 <see cref="Dispose" />）。</summary>
    private const int PacerExitWaitMs = 200;

    private static readonly ILogger Logger = Log.ForContext<FramePacer>();

    private readonly long _intervalTicks;

    private readonly Action _onTick;

    private readonly AutoResetEvent _quit = new(false);

    private readonly Thread _thread;

    /// <summary>定时器句柄与退出信号（null = 高精度定时器创建失败，退回 Sleep 轮询）。</summary>
    private readonly WaitHandle[]? _waits;

    private IntPtr _timer;
    private int _inFlight;
    private volatile bool _paused;
    private volatile bool _stop;
    private volatile bool _disposed;

    public FramePacer(double intervalMs, Action onTick)
    {
        _intervalTicks = Math.Max(1, (long)(intervalMs * Stopwatch.Frequency / 1000.0));
        _onTick = onTick;

        // 不命名定时器（name = null），所以签名直接收 IntPtr，省掉字符串编组
        _timer = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, CreateWaitableTimerHighResolution, TimerAllAccess);
        if (_timer != IntPtr.Zero)
        {
            _waits = [new TimerWaitHandle(_timer), _quit];
        }
        else
        {
            Logger.Warning("waitable timer unavailable, frame pacing falls back to Sleep (jitter will be higher)");
        }

        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "SoufflePet frame pacer",
            Priority = ThreadPriority.AboveNormal
        };
        _thread.Start();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop = true;
        _quit.Set();

        // 正常路径 _quit.Set() 会立刻唤醒线程，微秒级就退出；给足 200 ms 才判定为"线程被调度饿死"。
        // 此时宁可让句柄与退出信号随实例被 GC 回收（_quit 的 SafeWaitHandle 自行释放，_timer 则是一次性泄漏），
        // 也不要在后台线程可能仍在 SetWaitableTimer/WaitAny 时关闭它（use-after-free 会让整个进程崩溃）。
        // 该分支极难触发，泄漏一个定时器句柄远优于崩溃；超时判据不要收紧，否则只是让这条分支更容易被踩到。
        if (!_thread.Join(PacerExitWaitMs))
        {
            Logger.Warning("frame pacer thread did not exit within {Wait} ms; deferring handle release", PacerExitWaitMs);
            return;
        }

        if (_waits != null) _waits[0].Dispose(); // WaitHandle 不持有句柄所有权，句柄这里关
        if (_timer != IntPtr.Zero)
        {
            CloseHandle(_timer);
            _timer = IntPtr.Zero;
        }

        _quit.Dispose();
    }

    /// <summary>暂停 / 继续投递（窗口隐藏时停掉；线程仍按间隔空转，开销可忽略）。</summary>
    public void SetPaused(bool paused)
    {
        _paused = paused;
    }

    private void Run()
    {
        try
        {
            // 绝对截止时间累加：每次都从上一帧的计划时间推进一个间隔，等待误差不会逐帧累积
            var next = Stopwatch.GetTimestamp();
            while (!_stop)
            {
                next += _intervalTicks;
                WaitUntil(next);
                if (_stop) return;

                // 线程被长时间挂起等极端情况下不要连着补帧（补出来的是没有间隔的连发渲染）
                var now = Stopwatch.GetTimestamp();
                if (next < now - _intervalTicks) next = now;
                if (_paused) continue;

                // UI 线程忙（加载模型、布局）时投递会堆积：只保留一个在途投递，恢复后不会连着补帧
                if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0) continue;
                Dispatcher.UIThread.Post(Tick, DispatcherPriority.Send);
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "frame pacer thread failed");
        }
    }

    private void Tick()
    {
        Volatile.Write(ref _inFlight, 0);
        if (_disposed) return; // 节拍器已释放/重建：不再向已脱离的控件请求渲染
        _onTick();
    }

    private void WaitUntil(long deadline)
    {
        while (!_stop)
        {
            var remaining = deadline - Stopwatch.GetTimestamp();
            if (remaining <= 0) return;

            if (_waits == null)
            {
                Thread.Sleep((int)Math.Max(0, remaining * 1000 / Stopwatch.Frequency - 1));
                continue;
            }

            // SetWaitableTimer 的到期时间是 100 纳秒单位，负值 = 相对现在
            var due = -remaining * 10_000_000L / Stopwatch.Frequency;
            if (!SetWaitableTimer(_timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) return;
            if (WaitHandle.WaitAny(_waits) == 1) return; // 退出信号
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint access);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimer(
        IntPtr timer, ref long dueTime, int period, IntPtr completionRoutine, IntPtr arg,
        [MarshalAs(UnmanagedType.Bool)] bool resume);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);

    /// <summary>把裸句柄包成 <see cref="WaitHandle" />，以便和退出信号一起等。</summary>
    private sealed class TimerWaitHandle : WaitHandle
    {
        /// <summary>ownsHandle: false —— 句柄所有权留在 <see cref="FramePacer" />，只由它关闭一次。</summary>
        public TimerWaitHandle(IntPtr handle)
        {
            SafeWaitHandle = new SafeWaitHandle(handle, false);
        }
    }
}
