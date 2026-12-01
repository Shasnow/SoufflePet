// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.ComponentModel;

namespace SoufflePet.Core.Services.Tools;

/// <summary>文件检查点：列出本轮对话留下的文件快照，并按检查点回滚（可只回滚单个文件）。</summary>
public sealed partial class ChatTools
{
    /// <summary>列出当前会话的文件检查点；没有会话上下文时返回提示。</summary>
    private string ListCheckpoints()
    {
        var session = ToolInvocationContext.SessionDirectory;
        if (string.IsNullOrWhiteSpace(session)) return "当前不在会话内，无法读取检查点。";

        return SessionCheckpoints.FormatList(SessionCheckpoints.Load(session));
    }

    /// <summary>
    /// 回滚到某个检查点那一轮开始之前：撤销该轮及之后的所有文件改动。
    /// 传 path 时只回滚该文件；回滚前的状态会记入本轮检查点，因此可以再次回滚撤销。
    /// </summary>
    private string RestoreCheckpoint(
        [Description("检查点 id；留空表示最近一个")]
        string? checkpointId = null,
        [Description("只回滚该文件（绝对或相对工作区路径）；留空回滚全部")]
        string? path = null,
        CancellationToken cancellationToken = default)
    {
        var session = ToolInvocationContext.SessionDirectory;
        if (string.IsNullOrWhiteSpace(session)) return "当前不在会话内，无法回滚检查点。";

        // 与 write_file / edit_file 共用同一套路径规则：去 @ 前缀、相对当前会话工作区解析
        string? fullPath = null;
        if (!string.IsNullOrWhiteSpace(path)
            && !TryResolveWritableFile(path, out fullPath, out var pathError))
            return pathError;

        CheckpointRestoreResult result;
        try
        {
            result = SessionCheckpoints.Restore(
                session,
                string.IsNullOrWhiteSpace(checkpointId) ? null : checkpointId.Trim(),
                fullPath,
                // 回滚前把当前状态记入本轮检查点，紧接着再回滚一次即可撤销本次操作
                p => ToolInvocationContext.CurrentCheckpoint?.Record(p),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return "回滚已取消。";
        }

        return SessionCheckpoints.FormatRestore(result, fullPath);
    }
}
