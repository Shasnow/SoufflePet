// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SoufflePet.Plugin.Sdk;

/// <summary>
/// 插件注册的一条斜杠命令：由宿主并入命令目录，在桌面端（或在允许时由消息平台）执行。
/// </summary>
/// <param name="Name">命令名，不含开头的斜杠。</param>
/// <param name="Summary">一句话摘要，显示在命令列表与 /help 中。</param>
/// <param name="Description">完整说明，显示在命令预览中。</param>
/// <param name="Handler">执行命令的回调；返回成功/失败与给用户看的消息。</param>
/// <param name="ArgumentLabel">可选参数占位说明；为 null 时界面按无参数命令处理。</param>
/// <param name="Aliases">可选别名列表（不含斜杠）。</param>
/// <param name="AllowFromPlatform">是否允许从消息平台执行；涉及交互界面的命令应保持 false。</param>
public sealed record PluginSlashCommand(
    string Name,
    string Summary,
    string Description,
    Func<PluginCommandContext, CancellationToken, Task<PluginCommandResult>> Handler,
    string? ArgumentLabel = null,
    IReadOnlyList<string>? Aliases = null,
    bool AllowFromPlatform = false)
{
    /// <summary>别名列表；没有别名时为空。</summary>
    public IReadOnlyList<string> AliasList => Aliases ?? [];
}

/// <summary>插件命令执行上下文。</summary>
/// <param name="SessionId">执行命令的会话 id。</param>
/// <param name="Argument">命令参数（已去掉首尾空白）。</param>
/// <param name="FromPlatform">是否来自消息平台。</param>
public sealed record PluginCommandContext(string SessionId, string Argument, bool FromPlatform);

/// <summary>插件命令执行结果；<paramref name="Skipped"/> 表示没有做改动但不是错误（只返回提示）。</summary>
public sealed record PluginCommandResult(bool Success, string Message, bool Skipped = false);
