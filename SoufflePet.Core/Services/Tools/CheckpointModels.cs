// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using SoufflePet.Core.Conversation;

namespace SoufflePet.Core.Services.Tools;

/// <summary>检查点里记录的一个文件：<paramref name="Existed" /> 为 false 表示改动前不存在（本轮新建）。</summary>
internal sealed record CheckpointFile(string Path, bool Existed, string? Blob);

/// <summary>
/// 一个统一检查点的清单：文件快照都是改动前的原始字节，回滚时按字节还原。
/// <paramref name="TurnTime" /> 非空表示这是某一轮的轮次检查点，值为该轮用户消息的精确时间
/// （同时也是检查点的创建时间，回滚时按该时间找到用户记录并截断其后内容）；
/// 旧版本检查点没有该字段，不参与回滚。
/// <paramref name="ContextPolicy" /> 记录该轮开始时的上下文策略快照（回滚时恢复到该策略）；
/// <paramref name="ContextInputTokens" /> 记录该轮开始时的上下文占用（服务端实测，含系统提示词与工具定义），
/// 回滚后作为重估水位的下限，避免只按请求历史估算而漏掉这两部分。
/// </summary>
internal sealed record CheckpointManifest(
    string Id,
    List<CheckpointFile> Files,
    DateTimeOffset? TurnTime = null,
    ContextPolicy? ContextPolicy = null,
    int? ContextInputTokens = null);

/// <summary>磁盘上的检查点：清单与所在目录（快照文件相对该目录）。</summary>
internal sealed record StoredCheckpoint(string Id, string Directory, CheckpointManifest Manifest);

/// <summary>一次回滚的结果；<see cref="CheckpointId" /> 为 null 表示没有执行回滚（原因在 <see cref="SkippedReason" />）。</summary>
internal sealed record CheckpointRestoreResult(
    string? CheckpointId,
    DateTimeOffset? TurnTime,
    List<string> Restored,
    List<string> Deleted,
    List<string> Failures,
    string? SkippedReason = null)
{
    public bool Changed => Restored.Count > 0 || Deleted.Count > 0;
}
