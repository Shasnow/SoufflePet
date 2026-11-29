// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using SoufflePet.Plugins.NapCat.Contracts;

namespace SoufflePet.Plugins.NapCat.Common;

/// <summary>@ 目标的昵称解析：优先本轮消息自带的发送者名，再退回本地会话历史。</summary>
internal static class NapCatAtNameResolver
{
    /// <summary>
    /// 构造「QQ 号 → 昵称」解析器。解析层不做网络调用，只查调用方给的本地数据。
    /// </summary>
    public static Func<long, string?> Create(
        INapCatHistoryStore store,
        string conversationId,
        IReadOnlyDictionary<long, string>? batchNames = null)
        => qq => batchNames?.GetValueOrDefault(qq) ?? store.ResolveDisplayName(conversationId, qq);
}
