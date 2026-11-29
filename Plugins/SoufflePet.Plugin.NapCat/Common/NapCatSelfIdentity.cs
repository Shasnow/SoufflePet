// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Threading;

namespace SoufflePet.Plugins.NapCat.Common;

/// <summary>
/// 线程安全地保存 NapCat 上报的自身 QQ 号：消息、通知、get_login_info 都可能写，
/// 解析、发送与历史补拉在各线程读。此前这些读写散落在多个类里，这里收敛成唯一入口。
/// </summary>
internal sealed class NapCatSelfIdentity
{
    private long _selfId;

    /// <summary>当前自身 QQ 号；尚未拿到时为 0。</summary>
    public long Value => Volatile.Read(ref _selfId);

    /// <summary>写入自身 QQ 号；非正数忽略。</summary>
    public void TrySet(long selfId)
    {
        if (selfId > 0) Volatile.Write(ref _selfId, selfId);
    }
}
