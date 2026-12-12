// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using Serilog;

namespace SoufflePet.Core.Services.Tools;

/// <summary>一次文本读取的内容与边界：Text 为空表示该位置之后没有内容，LastLine 是读到/跳到的最后一行号。</summary>
public readonly record struct ToolFileText(string Text, int LastLine, bool HasMore);

/// <summary>
/// 文本文件结果的引用化：read_file 的正文只在请求历史里保留，
/// 气泡、会话记录与桥接只记引用（路径 + 行范围 + 文件指纹），需要时按引用重读，
/// 避免同一份正文被复制多份撑大常驻内存。
/// </summary>
public static class ToolFileReference
{
    private static readonly ILogger Logger = Log.ForContext(typeof(ToolFileReference));

    /// <summary>挂在 <see cref="AIContent.AdditionalProperties" /> 上的引用键：对话服务据此把引用透传给会话。</summary>
    public const string PropertyKey = "souffle.fileRef";

    /// <summary>
    /// 引用无法还原（文件已改动、删除或不可读）时回给模型的结果：
    /// 明确说明无法还原并让它重新读取，不用过时的旧正文冒充那次调用的结果。
    /// </summary>
    public const string UnresolvedNotice =
        "（该轮 read_file 的结果未能还原：原文件已修改或删除。如需最新内容，请重新调用 read_file。）";

    /// <summary>正文的 SHA-256 十六进制摘要：按内容而非时间戳判断文件是否被改动。</summary>
    public static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>把正文与引用一起包装成工具结果内容；引用里的内容哈希在读取时一次算好。</summary>
    public static AIContent Attach(string text, string path, int offset, int limit, long size)
    {
        var content = new TextContent(text);
        (content.AdditionalProperties ??= [])[PropertyKey] =
            new ChatToolRefState(path, offset, limit, size, Hash(text));
        return content;
    }

    /// <summary>从工具结果内容集合里取出引用；没有引用（非 read_file 结果）时返回 null。</summary>
    public static ChatToolRefState? Find(IEnumerable<AIContent> contents)
    {
        foreach (var content in contents)
        {
            if (content.AdditionalProperties is { } properties
                && properties.TryGetValue(PropertyKey, out var value)
                && value is ChatToolRefState reference)
                return reference;
        }

        return null;
    }

    /// <summary>
    /// 按引用重新读取正文：文件长度与正文内容哈希都和读取时一致才返回内容，
    /// 否则返回 null（文件已被改动或删除，调用方据此回给模型 <see cref="UnresolvedNotice" />）。
    /// </summary>
    public static string? Read(ChatToolRefState reference)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(reference.Path)) return null;

            var info = new FileInfo(reference.Path);
            if (!info.Exists) return null;
            // 长度先做一次廉价预判，真正的判定用内容哈希（不受文件系统时间戳精度影响）
            if (info.Length != reference.Size) return null;

            var text = ReadText(info, Math.Max(reference.Offset, 1), reference.Limit);
            if (string.IsNullOrEmpty(text?.Text)) return null;
            return string.Equals(Hash(text!.Value.Text), reference.ContentHash, StringComparison.Ordinal)
                ? text!.Value.Text
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Logger.Debug(ex, "re-read tool result file failed path={Path}", reference.Path);
            return null;
        }
    }

    /// <summary>
    /// 读取文本文件的一段（offset 从 1 开始，最多 limit 行），返回带文件头与截断提示的正文。
    /// 返回 null 表示内容是二进制（解码失败或含 NUL）；Text 为空表示该位置之后没有内容。
    /// </summary>
    public static ToolFileText? ReadText(FileInfo info, int offset, int limit)
    {
        var builder = new StringBuilder();
        var lineNumber = 0;
        var lastLine = 0;
        var appended = 0;
        var hasMore = false;
        try
        {
            using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true),
                detectEncodingFromByteOrderMarks: true);

            while (lineNumber < offset - 1)
            {
                if (reader.ReadLine() is null) break;
                lineNumber++;
            }

            while (true)
            {
                var line = reader.ReadLine();
                if (line is null) break;

                lineNumber++;
                if (lineNumber > offset + limit - 1)
                {
                    hasMore = true;
                    break;
                }

                if (appended > 0) builder.Append('\n');
                if (line.Length > ChatTools.ReadFileMaxLineChars)
                    builder.Append(line, 0, ChatTools.ReadFileMaxLineChars).Append("…（该行过长已截断）");
                else
                    builder.Append(line);
                appended++;
                lastLine = lineNumber;
            }
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        if (builder.ToString().Contains('\0')) return null;
        if (appended == 0) return new ToolFileText(string.Empty, lineNumber, false);

        var header = $"文件 {info.FullName}（{ChatTools.FormatSize(info.Length)}，第 {offset}–{lastLine} 行）：";
        if (hasMore)
            builder.Append($"\n…（已截断，本次返回第 {offset}–{lastLine} 行；可传 offset={lastLine + 1} 继续读取）");

        return new ToolFileText($"{header}\n{builder}", lastLine, hasMore);
    }
}
