// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Threading;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace SoufflePet.Hosting;

/// <summary>应用进程生命周期：数据导入需要彻底退出当前实例，而不是隐藏到托盘。</summary>
public interface IAppLifecycle
{
    void RequestShutdown();
}

/// <summary>通过 Avalonia 桌面生命周期关闭应用；重复请求只生效一次。</summary>
public sealed class AvaloniaAppLifecycle(IClassicDesktopStyleApplicationLifetime lifetime) : IAppLifecycle
{
    private int _requested;

    public void RequestShutdown()
    {
        if (Interlocked.Exchange(ref _requested, 1) != 0) return;
        Dispatcher.UIThread.Post(() => lifetime.Shutdown());
    }
}
