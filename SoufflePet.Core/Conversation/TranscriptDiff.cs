// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Conversation;

/// <summary>差异中的一行：kind 为 add / del / ctx。</summary>
public sealed record ChatDiffLineState(string Kind, string Text);

/// <summary>一个差异块（hunk）。行号从 1 开始；oldLines / newLines 是本块在两侧占的行数。</summary>
public sealed record ChatDiffHunkState(
    int OldStart,
    int OldLines,
    int NewStart,
    int NewLines,
    IReadOnlyList<ChatDiffLineState> Lines);

/// <summary>一个文件的编辑差异；Truncated 表示文件过大或差异过多，只展示了一部分。</summary>
public sealed record ChatFileDiffState(
    string Path,
    int Added,
    int Removed,
    bool Truncated,
    IReadOnlyList<ChatDiffHunkState> Hunks);

/// <summary>
/// 工具结果的引用：read_file 这类「结果就是某个文件的一段内容」的调用只记引用与预览，
/// 完整正文按路径 + 行范围 + 文件指纹重新读取；气泡渲染成文件链接，界面不再取回全文。
/// </summary>
/// <param name="Path">被读取文件的绝对路径。</param>
/// <param name="Offset">起始行号（从 1 开始），与工具参数一致。</param>
/// <param name="Limit">本次读取的行数上限。</param>
/// <param name="Size">读取时的文件字节数，用于快速判断长度是否变化。</param>
/// <param name="ContentHash">读取正文的 SHA-256 摘要，重读时据此判断内容是否被改动（不依赖时间戳精度）。</param>
public sealed record ChatToolRefState(
    string Path,
    int Offset,
    int Limit,
    long Size,
    string ContentHash);
