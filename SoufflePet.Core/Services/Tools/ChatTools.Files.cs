// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.ComponentModel;
using System.Text;
using System.Text.Json.Serialization;

namespace SoufflePet.Core.Services.Tools;

/// <summary>
/// 文件展示、写入、编辑及其编码识别、原子写回、备份、差异记录与路径解析等辅助。
/// </summary>
public sealed partial class ChatTools
{
    /// <summary>在本地对话窗口展示图片或文件卡片。</summary>
    private string ShowFile(
        [Description("Absolute path of the local file")]
        string path,
        [Description("Display file name")]
        string? displayName = null)
    {
        if (!TryResolveLocalFile(path, out var fullPath, out var info, out var error)) return error;
        if (info.Length > ShowFileMaxBytes)
            return $"文件「{info.Name}」大小为 {FormatSize(info.Length)}，超过 {FormatSize(ShowFileMaxBytes)} 的展示上限。";

        var name = string.IsNullOrWhiteSpace(displayName) ? info.Name : displayName.Trim();
        var isImage = ImageExtensions.Contains(info.Extension);
        _files.Show(new ChatFileDisplay(fullPath, name, isImage, ToolInvocationContext.CurrentSessionId));

        return ChatFileService.ShownFileResult(name, isImage);
    }

    /// <summary>
    /// 写入文本文件：新建或整体覆盖。写入前计算行级差异，
    /// 成功后把差异交给界面展示；内容没变化时不写盘。
    /// </summary>
    private async Task<string> WriteFile(
        [Description("File path: absolute, or relative to the current session workspace")]
        string path,
        [Description("Full text content to write")]
        string content,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveWritableFile(path, out var fullPath, out var error)) return error;
        if (content.Length > MaxEditChars)
            return $"写入内容过长（{content.Length} 字符），超过 {MaxEditChars} 字符的上限。";

        string? oldText = null;
        Encoding encoding = Utf8NoBom;
        if (File.Exists(fullPath))
        {
            if (!TryReadTextFile(fullPath, out var existing, out var existingEncoding, out var readError))
                return readError;
            oldText = existing;
            encoding = existingEncoding;
        }

        if (oldText == content)
            return $"文件「{fullPath}」内容没有变化，未写入。";

        var diff = LineDiff.Compute(fullPath, oldText ?? string.Empty, content);
        return CommitFileWrite(fullPath, content, encoding, diff, "已写入");
    }

    /// <summary>edit_file 的一次替换：旧文本、新文本，以及是否替换全部匹配。</summary>
    public sealed class FileEdit
    {
        [JsonPropertyName("old_string")]
        [Description("Old text to replace; line-ending differences are ignored when matching")]
        public string OldString { get; set; } = string.Empty;

        [JsonPropertyName("new_string")]
        [Description("New replacement text")]
        public string NewString { get; set; } = string.Empty;

        [JsonPropertyName("replace_all")]
        [Description("Replace all matches of this edit (default false; must be enabled explicitly when there are multiple matches)")]
        public bool ReplaceAll { get; set; }
    }

    /// <summary>
    /// 编辑文本文件：按顺序把多处旧文本替换成新文本。所有编辑先在内存中串行应用，
    /// 任一处失败即整体放弃、不写盘；单处默认只允许唯一匹配，多处匹配时必须显式 replace_all。
    /// </summary>
    private async Task<string> EditFile(
        [Description("File path: absolute, or relative to the current session workspace")]
        string path,
        [Description("Ordered edits applied to the file in sequence; each replaces old_string with new_string, optionally replace_all")]
        FileEdit[]? edits,
        CancellationToken cancellationToken = default)
    {
        if (edits is null || edits.Length == 0)
            return "edits 不能为空：至少提供一处替换。要整体覆盖请用 write_file。";

        if (!TryResolveWritableFile(path, out var fullPath, out var error)) return error;
        if (!File.Exists(fullPath)) return $"文件不存在：{fullPath}";
        if (!TryReadTextFile(fullPath, out var text, out var encoding, out var readError)) return readError;

        if (!TryApplyEdits(text, edits, out var updated, out var appliedCount, out var applyError)) return applyError;

        if (updated == text) return "替换后内容没有变化，未写入。";
        if (updated.Length > MaxEditChars)
            return $"修改后的内容超过 {MaxEditChars} 字符的上限，未写入。";

        var diff = LineDiff.Compute(fullPath, text, updated);
        return CommitFileWrite(fullPath, updated, encoding, diff, appliedCount > 1 ? $"已编辑 {appliedCount} 处" : "已编辑");
    }

    /// <summary>
    /// 在内存中串行应用全部编辑：任何一处失败都会返回 false 并给出定位到具体编辑的错误，
    /// 此时 <paramref name="updated"/> 保持为原始文本，调用方据此不写盘。新旧相同的编辑按无操作跳过。
    /// </summary>
    internal static bool TryApplyEdits(
        string text,
        IReadOnlyList<FileEdit> edits,
        out string updated,
        out int appliedCount,
        out string error)
    {
        updated = text;
        appliedCount = 0;
        error = string.Empty;

        var working = text;
        for (var index = 0; index < edits.Count; index++)
        {
            var edit = edits[index];
            if (edit is null)
            {
                error = $"第 {index + 1} 个编辑为空，未写入。";
                appliedCount = 0;
                return false;
            }

            var oldString = edit.OldString ?? string.Empty;
            var newString = edit.NewString ?? string.Empty;

            if (oldString.Length == 0)
            {
                error = $"第 {index + 1} 个编辑的 old_string 不能为空；要整体覆盖请用 write_file。";
                appliedCount = 0;
                return false;
            }

            if (NormalizeNewlines(oldString) == NormalizeNewlines(newString)) continue;

            var count = ReplaceIgnoringLineEndings(working, oldString, newString, edit.ReplaceAll, out var replaced);
            if (count == 0)
            {
                error = $"第 {index + 1} 个编辑没有找到要替换的内容，请先用 read_file 核对。old_string 开头：{Truncate(oldString, 120)}";
                appliedCount = 0;
                return false;
            }

            if (count > 1 && !edit.ReplaceAll)
            {
                error = $"第 {index + 1} 个编辑的 old_string 在文件里出现了 {count} 次，请提供更长的上下文使其唯一，或传 replace_all=true。";
                appliedCount = 0;
                return false;
            }

            working = replaced;
            appliedCount++;
        }

        updated = working;
        return true;
    }

    /// <summary>
    /// 写入前的公共收尾：把文件当前状态记入检查点、原子写盘，并把差异交给界面。
    /// 写盘失败时返回错误文本，成功时返回带增删行数的工具结果。
    /// </summary>
    private string CommitFileWrite(
        string fullPath,
        string content,
        Encoding encoding,
        ChatFileDiffState diff,
        string verb)
    {
        // 快照必须在写盘前完成，否则检查点里存的就是改过的内容
        ToolInvocationContext.CurrentCheckpoint?.Record(fullPath);

        try
        {
            // 临时文件 + File.Replace：中途崩溃不会把原文件截断；沿用原编码与 BOM
            WriteTextFile(fullPath, content, encoding);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            return $"写入文件失败：{ex.Message}";
        }

        ToolInvocationContext.RecordDiff(diff);
        return EditResult(verb, fullPath, diff);
    }

    /// <summary>工具回给模型的写盘结果：有差异时带增删行数，过大时说明未生成 diff。</summary>
    private static string EditResult(string verb, string fullPath, ChatFileDiffState diff) =>
        diff.Truncated && diff.Hunks.Count == 0
            ? $"{verb} {fullPath}（文件过大，未生成 diff）。"
            : $"{verb} {fullPath}（+{diff.Added} −{diff.Removed}）。";

    /// <summary>解析可写文件路径：去掉 @ 前缀，拒绝目录；文件可以不存在（新建）。</summary>
    private static bool TryResolveWritableFile(string path, out string fullPath, out string error)
    {
        if (!TryResolveWorkspacePath(path, out fullPath, out error)) return false;

        if (Directory.Exists(fullPath))
        {
            error = $"「{fullPath}」是目录，不能作为文件写入。";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 读取文本文件并带回原编码：支持 UTF-8（有无 BOM）、UTF-16、UTF-32；
    /// 写回时沿用该编码，避免只改一行却把整个文件换成 UTF-8 无 BOM。
    /// </summary>
    internal static bool TryReadTextFile(
        string fullPath,
        out string text,
        out Encoding encoding,
        out string error)
    {
        text = string.Empty;
        encoding = Utf8NoBom;
        error = string.Empty;

        try
        {
            var info = new FileInfo(fullPath);
            if (info.Length > MaxEditableBytes)
            {
                error = $"文件「{info.Name}」大小为 {FormatSize(info.Length)}，"
                    + $"超过可编辑上限 {FormatSize(MaxEditableBytes)}。";
                return false;
            }

            return TryDecodeText(File.ReadAllBytes(info.FullName), out text, out encoding, out error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"读取文件失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 原子写回文本文件：先写同目录临时文件，再用 <see cref="File.Replace(string, string, string?, bool)" />
    /// 替换目标。中途失败或断电时原文件保持完整，不会出现写到一半被截断。
    /// </summary>
    internal static void WriteTextFile(string fullPath, string text, Encoding encoding)
    {
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory)) directory = ".";
        Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(directory, $".souffle-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempPath, text, encoding);

            if (!File.Exists(fullPath))
            {
                File.Move(tempPath, fullPath);
                return;
            }

            File.Replace(tempPath, fullPath, null, ignoreMetadataErrors: true);
        }
        finally
        {
            DeleteIfExists(tempPath);
        }
    }

    private static void DeleteIfExists(string path)
    {
        if (!File.Exists(path)) return;

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Debug(ex, "delete edit temp file failed path={Path}", path);
        }
    }

    /// <summary>按 BOM 识别编码并严格解码；无 BOM 时只接受 UTF-8。</summary>
    internal static bool TryDecodeText(
        byte[] bytes,
        out string text,
        out Encoding encoding,
        out string error)
    {
        text = string.Empty;
        error = string.Empty;
        DetectTextEncoding(bytes, out encoding, out var offset);

        try
        {
            text = encoding.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (Exception ex) when (ex is DecoderFallbackException or ArgumentException)
        {
            error = "文件不是 UTF-8 / UTF-16 文本，无法编辑。";
            return false;
        }

        if (text.Contains('\0'))
        {
            error = "文件包含 NUL 字节，不是文本文件，无法编辑。";
            return false;
        }

        return true;
    }

    /// <summary>按 BOM 识别文本编码与 BOM 长度；无 BOM 时按严格 UTF-8 处理。</summary>
    internal static void DetectTextEncoding(ReadOnlySpan<byte> head, out Encoding encoding, out int offset)
    {
        if (head.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
            offset = 3;
        }
        else if (head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0x00, 0x00]))
        {
            encoding = new UTF32Encoding(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true);
            offset = 4;
        }
        else if (head.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xFE, 0xFF]))
        {
            encoding = new UTF32Encoding(bigEndian: true, byteOrderMark: true, throwOnInvalidCharacters: true);
            offset = 4;
        }
        else if (head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            encoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
            offset = 2;
        }
        else if (head.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            encoding = new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);
            offset = 2;
        }
        else
        {
            encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            offset = 0;
        }
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static string ReplaceFirst(string text, string oldValue, string newValue)
    {
        var index = text.IndexOf(oldValue, StringComparison.Ordinal);
        return index < 0
            ? text
            : string.Concat(text.AsSpan(0, index), newValue, text.AsSpan(index + oldValue.Length));
    }

    /// <summary>
    /// 忽略换行符差异的替换：匹配前把 CRLF/LF/CR 统一成 LF，写回时再还原成原文件的换行风格。
    /// 模型给出的 old_string 通常是 LF，而 Windows 文件多为 CRLF，直接精确匹配会找不到。
    /// </summary>
    internal static int ReplaceIgnoringLineEndings(
        string text,
        string oldString,
        string newString,
        bool replaceAll,
        out string updated)
    {
        var lineEnding = DetectLineEnding(text);
        var source = NormalizeNewlines(text);
        var normalizedOld = NormalizeNewlines(oldString);
        var normalizedNew = NormalizeNewlines(newString);

        var count = CountOccurrences(source, normalizedOld);
        updated = text;
        if (count == 0) return 0;

        var replaced = replaceAll
            ? source.Replace(normalizedOld, normalizedNew, StringComparison.Ordinal)
            : ReplaceFirst(source, normalizedOld, normalizedNew);
        updated = RestoreLineEndings(replaced, lineEnding);
        return count;
    }

    /// <summary>统一成 LF，便于跨平台比较与替换。</summary>
    internal static string NormalizeNewlines(string value) =>
        value.IndexOf('\r') < 0
            ? value
            : value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    /// <summary>取文件第一个换行符的风格，作为写回时统一的换行符。</summary>
    private static string DetectLineEnding(string text)
    {
        var lf = text.IndexOf('\n');
        if (lf >= 0) return lf > 0 && text[lf - 1] == '\r' ? "\r\n" : "\n";
        return text.IndexOf('\r') >= 0 ? "\r" : "\n";
    }

    private static string RestoreLineEndings(string value, string lineEnding) =>
        lineEnding == "\n" ? value : value.Replace("\n", lineEnding, StringComparison.Ordinal);

    /// <summary>
    /// 把文件类工具的路径参数规范成绝对路径：去掉 @ 前缀与包裹的引号，
    /// 相对路径按当前会话的逻辑工作区解析（不能依赖进程 cwd）。
    /// </summary>
    private static bool TryResolveWorkspacePath(string path, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;

        var raw = path.Trim();
        if (raw.StartsWith('@')) raw = raw[1..].Trim().Trim('"');
        if (raw.Length == 0)
        {
            error = "文件路径不能为空。";
            return false;
        }

        try
        {
            fullPath = WorkspaceContext.Resolve(raw);
            return true;
        }
        catch (Exception ex)
        {
            error = $"文件路径无效：{ex.Message}";
            return false;
        }
    }

    /// <summary>解析并校验本地文件路径：去掉 @ 前缀，拒绝目录与不存在的文件。</summary>
    private static bool TryResolveLocalFile(
        string path,
        out string fullPath,
        out FileInfo info,
        out string error)
    {
        info = null!;
        if (!TryResolveWorkspacePath(path, out fullPath, out error)) return false;

        if (Directory.Exists(fullPath))
        {
            error = $"「{fullPath}」是目录，不能作为文件使用。";
            return false;
        }

        info = new FileInfo(fullPath);
        if (info.Exists) return true;

        error = $"文件不存在：{fullPath}";
        return false;
    }
}
