// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Threading;
using System.Threading.Tasks;

namespace SoufflePet.Plugin.Sdk;

/// <summary>会话生命周期回调：宿主在会话被删除后通知已加载插件，用于清理该会话的插件状态。</summary>
public interface ISessionLifecycle
{
    /// <summary>会话已从宿主删除（含随父会话一起删除的子会话）；插件应清理该会话的内存状态与持久化数据。</summary>
    Task OnSessionDeletedAsync(string sessionId, CancellationToken cancellationToken = default);
}
