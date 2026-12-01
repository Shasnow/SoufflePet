// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Services.Tools;

/// <summary>检查点里记录的一个文件：<paramref name="Existed" /> 为 false 表示改动前不存在（本轮新建）。</summary>
internal sealed record CheckpointFile(string Path, bool Existed, string? Blob);

/// <summary>一个轮次检查点的清单：文件快照都是改动前的原始字节，回滚时按字节还原。</summary>
internal sealed record CheckpointManifest(string Id, DateTimeOffset CreatedAt, List<CheckpointFile> Files);

/// <summary>磁盘上的检查点：清单与所在目录（快照文件相对该目录）。</summary>
internal sealed record StoredCheckpoint(string Id, string Directory, CheckpointManifest Manifest);

/// <summary>一次回滚的结果；<see cref="CheckpointId" /> 为 null 表示没有执行回滚（原因在 <see cref="SkippedReason" />）。</summary>
internal sealed record CheckpointRestoreResult(
    string? CheckpointId,
    DateTimeOffset? CreatedAt,
    List<string> Restored,
    List<string> Deleted,
    List<string> Failures,
    string? SkippedReason = null)
{
    public bool Changed => Restored.Count > 0 || Deleted.Count > 0;
}
