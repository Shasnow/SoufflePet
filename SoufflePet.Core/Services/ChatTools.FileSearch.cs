// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;

namespace SoufflePet.Services;

/// <summary>
/// 文件内容搜索与文件名查找，含 glob 匹配与目录枚举辅助。
/// </summary>
public sealed partial class ChatTools
{
    /// <summary>
    /// 用 .NET 正则搜索文件内容：默认搜索整个会话工作区，可用 include 过滤文件名；
    /// 命中按文件分组返回「行号: 行内容」，最多 250 条，超出时把完整匹配列表写入文件并回报路径。
    /// </summary>
    private string Grep(
        [Description("要搜索的正则表达式（.NET 语法，区分大小写；忽略大小写用 (?i) 前缀，"
            + "搜索字面量需转义 \\ . * + ? ( ) [ ] { } | ^ $ 等字符）")]
        string pattern,
        [Description("搜索的文件或目录，默认当前会话工作区；相对路径按工作区解析")]
        string? path = null,
        [Description("只搜索文件名/相对路径匹配该 glob 的文件，如 *.ts、*.{js,jsx}；不支持多个模式或取反")]
        string? include = null,
        CancellationToken cancellationToken = default)
    {
        if (pattern.Length == 0) return "搜索模式不能为空。";

        var rawPath = string.IsNullOrWhiteSpace(path) ? WorkspaceContext.Current : path.Trim();
        if (rawPath.StartsWith('@')) rawPath = rawPath[1..].Trim().Trim('"');

        string root;
        try
        {
            root = WorkspaceContext.Resolve(rawPath);
        }
        catch (Exception ex)
        {
            return $"搜索路径无效：{ex.Message}";
        }

        string? singleFile = null;
        if (Directory.Exists(root))
        {
            // 目录：递归搜索
        }
        else if (File.Exists(root))
        {
            singleFile = root;
        }
        else
        {
            return $"路径不存在：{root}";
        }

        return GrepIn(root, singleFile, pattern, include, GrepMaxResults, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// grep 核心：root 为目录时递归扫描，singleFile 非空时只搜该文件。
    /// 结果按文件分组、组内按行号排列，单行内容与总条数都做截断；
    /// 扫描文件数达到 <see cref="SearchMaxScannedFiles" /> 或取消请求时提前返回。
    /// </summary>
    internal static string GrepIn(
        string root,
        string? singleFile,
        string pattern,
        string? include,
        int maxResults,
        string? resultDirectory = null,
        CancellationToken cancellationToken = default)
    {
        Regex regex;
        try
        {
            regex = new Regex(
                pattern,
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            return $"正则表达式无效：{ex.Message}";
        }

        var includeMatchers = BuildGlobMatchers(include);
        var baseDirectory = singleFile is null ? root : Path.GetDirectoryName(singleFile) ?? root;
        var groups = new List<GrepFileMatches>();
        var timedOut = false;
        var scanned = 0;
        var scanLimitReached = false;

        IEnumerable<string> candidates = singleFile is null ? EnumerateSearchFiles(root) : [singleFile];
        foreach (var file in candidates)
        {
            if (cancellationToken.IsCancellationRequested) return "搜索已取消。";
            if (scanned >= SearchMaxScannedFiles)
            {
                scanLimitReached = true;
                break;
            }

            scanned++;
            var info = new FileInfo(file);
            if (!info.Exists || info.Length == 0 || info.Length > SearchFileMaxBytes) continue;

            var relative = Path.GetRelativePath(baseDirectory, file);
            if (includeMatchers is not null
                && !MatchesAny(includeMatchers, relative.Replace('\\', '/'), ref timedOut))
                continue;

            // 复用文本读取的编码/二进制校验：非 UTF-8/UTF-16 或含 NUL 的文件直接跳过
            if (!TryReadTextFile(file, out var text, out _, out _)) continue;

            var lines = text.Split('\n');
            // 文件以 \n 结尾时 Split 会多产出一个空段，去掉避免多余循环；
            // 不去掉中间合法空行以保证行号正确。
            if (lines.Length > 0 && lines[^1].Length == 0)
                lines = lines[..^1];

            var hits = new List<GrepLine>();
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index].TrimEnd('\r');
                try
                {
                    if (regex.IsMatch(line)) hits.Add(new GrepLine(index + 1, line));
                }
                catch (RegexMatchTimeoutException)
                {
                    timedOut = true;
                    break;
                }
            }

            if (hits.Count > 0) groups.Add(new GrepFileMatches(relative, hits));
            if (timedOut) break;
        }

        var total = groups.Sum(group => group.Hits.Count);
        if (total == 0)
        {
            var empty = $"没有找到匹配「{Truncate(pattern, 80)}」的内容。";
            // 区分「真的没有」与「没扫完 / 被跳过」：把扫描规模一并回报，避免模型误判为文件不存在
            if (scanned > 0)
            {
                empty += $"\n（已扫描 {scanned} 个文件"
                    + (singleFile is null ? "，跳过 .git、node_modules 等目录与隐藏项）" : "）");
            }
            if (timedOut) empty += "\n…（正则匹配超时，请简化表达式）";
            if (scanLimitReached) empty += $"\n…（已达 {SearchMaxScannedFiles} 个文件的上限，搜索提前停止，可用 path 缩小范围）";
            return empty;
        }

        groups.Sort(static (left, right) =>
            StringComparer.OrdinalIgnoreCase.Compare(left.Relative, right.Relative));

        var limit = Math.Clamp(maxResults, 1, GrepMaxResults);
        var builder = new StringBuilder(total > limit
            ? $"找到 {total} 条匹配，按文件分组返回前 {limit} 条："
            : $"找到 {total} 条匹配，按文件分组：");
        var shown = 0;
        foreach (var group in groups)
        {
            if (shown >= limit) break;
            builder.Append('\n').Append(group.Relative).Append(':');
            foreach (var hit in group.Hits)
            {
                if (shown >= limit) break;
                builder.Append('\n').Append(hit.Number).Append(": ")
                    .Append(hit.Text.Length <= 200 ? hit.Text : hit.Text[..200] + "…");
                shown++;
            }
        }

        if (total > limit)
        {
            var saved = SaveToolResult("grep", RenderGrepResult(groups), resultDirectory);
            builder.Append(DescribeSaved("完整匹配列表", total, saved));
        }

        if (timedOut) builder.Append("\n…（正则匹配超时，结果可能不完整）");
        if (scanLimitReached)
            builder.Append($"\n…（已扫描 {SearchMaxScannedFiles} 个文件后停止，结果可能不完整）");
        return builder.ToString();
    }

    /// <summary>把完整匹配列表渲染成「文件:」+「行号: 行内容」的分组文本，不截断行内容。</summary>
    private static string RenderGrepResult(IReadOnlyList<GrepFileMatches> groups)
    {
        var builder = new StringBuilder();
        foreach (var group in groups)
        {
            builder.Append('\n').Append(group.Relative).Append(':');
            foreach (var hit in group.Hits)
                builder.Append('\n').Append(hit.Number).Append(": ").Append(hit.Text);
        }

        return builder.ToString().TrimStart('\n');
    }

    private readonly record struct GrepLine(int Number, string Text);

    private sealed record GrepFileMatches(string Relative, List<GrepLine> Hits);

    /// <summary>
    /// 按 glob 模式查找文件（不含目录）：默认搜索整个会话工作区，包含隐藏文件、
    /// 跳过 .git / node_modules 等目录（includeIgnored 为 true 时也搜索它们），
    /// 结果按修改时间倒序返回最多 100 条；超过时前 100 条照常返回，
    /// 完整列表写入会话目录下的 tool-results 并回报路径。
    /// </summary>
    private string Glob(
        [Description("要匹配的 glob 模式，如 **/*.ts、src/**/*.test.js、*.{js,tsx}；"
            + "不含 / 的模式匹配任意深度的文件名，含 / 时按相对路径锚定层级；不区分大小写")]
        string pattern,
        [Description("搜索目录，默认当前会话工作区；相对路径按工作区解析")]
        string? path = null,
        [Description("是否连 .git、node_modules、bin 等目录一起搜索，默认 false")]
        bool includeIgnored = false,
        CancellationToken cancellationToken = default)
    {
        if (pattern.Length == 0) return "文件匹配模式不能为空。";

        var rawPath = string.IsNullOrWhiteSpace(path) ? WorkspaceContext.Current : path.Trim();
        if (rawPath.StartsWith('@')) rawPath = rawPath[1..].Trim().Trim('"');

        string root;
        try
        {
            root = WorkspaceContext.Resolve(rawPath);
        }
        catch (Exception ex)
        {
            return $"搜索路径无效：{ex.Message}";
        }

        if (File.Exists(root)) return $"「{root}」是文件，不是目录；path 需要传入目录。";
        if (!Directory.Exists(root)) return $"路径不存在：{root}";

        return GlobIn(
            root,
            pattern,
            GlobMaxResults,
            includeIgnored: includeIgnored,
            cancellationToken: cancellationToken);
    }

    /// <summary>glob 查找核心：root 为搜索根目录，返回相对路径；结果超过上限时把完整列表写入文件。</summary>
    internal static string GlobIn(
        string root,
        string pattern,
        int maxResults,
        string? resultDirectory = null,
        bool includeIgnored = false,
        CancellationToken cancellationToken = default)
    {
        Regex[] matchers;
        try
        {
            matchers = [.. ExpandBraces(pattern).Select(BuildGlobRegex).OfType<Regex>()];
        }
        catch (ArgumentException ex)
        {
            return $"文件匹配模式无效：{ex.Message}";
        }

        if (matchers.Length == 0) return "文件匹配模式不能为空。";

        var matches = new List<(string Relative, DateTime Modified)>();
        var timedOut = false;
        var scanned = 0;
        var scanLimitReached = false;

        foreach (var file in EnumerateAllFiles(root, includeIgnored))
        {
            if (cancellationToken.IsCancellationRequested) return "搜索已取消。";
            if (scanned >= SearchMaxScannedFiles)
            {
                scanLimitReached = true;
                break;
            }

            scanned++;
            var relative = Path.GetRelativePath(root, file);
            if (!MatchesAny(matchers, relative.Replace('\\', '/'), ref timedOut)) continue;

            DateTime modified;
            try
            {
                modified = File.GetLastWriteTimeUtc(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                modified = DateTime.MinValue;
            }

            matches.Add((relative, modified));
        }

        if (matches.Count == 0)
        {
            var empty = $"没有找到匹配「{Truncate(pattern, 80)}」的文件。";
            if (scanned > 0)
            {
                empty += includeIgnored
                    ? $"\n（已扫描 {scanned} 个文件，包含 .git、node_modules 等目录）"
                    : $"\n（已扫描 {scanned} 个文件，跳过 .git、node_modules 等目录；需要时传 includeIgnored）";
            }

            if (timedOut) empty += "\n…（模式匹配超时，请简化模式）";
            if (scanLimitReached) empty += $"\n…（已达 {SearchMaxScannedFiles} 个文件的上限，搜索提前停止，可用 path 缩小范围）";
            return empty;
        }

        matches.Sort(static (left, right) =>
        {
            var byTime = right.Modified.CompareTo(left.Modified);
            return byTime != 0 ? byTime : StringComparer.Ordinal.Compare(left.Relative, right.Relative);
        });

        var limit = Math.Clamp(maxResults, 1, GlobMaxResults);
        var builder = new StringBuilder(matches.Count > limit
            ? $"找到 {matches.Count} 个文件，按修改时间倒序返回最新的 {limit} 个："
            : $"找到 {matches.Count} 个文件（按修改时间倒序）：");
        foreach (var match in matches.Take(limit)) builder.Append('\n').Append(match.Relative);

        if (matches.Count > limit)
        {
            var saved = SaveToolResult(
                "glob",
                string.Join(Environment.NewLine, matches.Select(match => match.Relative)),
                resultDirectory);
            builder.Append(DescribeSaved("完整列表", matches.Count, saved));
        }

        if (timedOut) builder.Append("\n…（模式匹配超时，结果可能不完整）");
        if (scanLimitReached)
            builder.Append($"\n…（已扫描 {SearchMaxScannedFiles} 个文件后停止，结果可能不完整）");
        return builder.ToString();
    }

    /// <summary>完整结果落盘后的一句回报：条数、是否因体积上限被截断、实际路径。</summary>
    private static string DescribeSaved(string what, int total, ToolResultFile saved) =>
        saved.Path is null
            ? $"\n…（{what}共 {total} 条，保存失败）"
            : $"\n…（{what}共 {total} 条{(saved.Truncated ? $"，超过 {ToolResultMaxChars} 字符上限已截断" : "")}"
                + $"，已保存到 {saved.Path}）";

    /// <summary>落盘后的结果文件：路径为空表示写入失败，Truncated 表示内容超上限被截断。</summary>
    private readonly record struct ToolResultFile(string? Path, bool Truncated)
    {
        public static ToolResultFile Failed => new(null, false);
    }

    /// <summary>
    /// 把工具的完整结果写入会话目录下的 tool-results（无会话上下文时写临时目录），返回实际路径。
    /// 内容超过 <see cref="ToolResultMaxChars" /> 时截断，避免一次宽泛搜索写出几百 MB。
    /// </summary>
    private static ToolResultFile SaveToolResult(
        string prefix,
        string content,
        string? resultDirectory = null)
    {
        var directory = resultDirectory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            var session = ToolInvocationContext.BackupDirectory;
            directory = string.IsNullOrWhiteSpace(session)
                ? Path.Combine(Path.GetTempPath(), "SoufflePet", "tool-results")
                : Path.Combine(session, "tool-results");
        }

        var originalLength = content.Length;
        var truncated = originalLength > ToolResultMaxChars;
        if (truncated)
        {
            content = content[..ToolResultMaxChars]
                + $"\n…（其余内容已省略：完整结果共 {originalLength} 字符，本文件只保留前 {ToolResultMaxChars} 字符）";
        }

        try
        {
            Directory.CreateDirectory(directory);
            var file = Path.Combine(
                directory,
                $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}.txt");
            File.WriteAllText(file, content, Utf8NoBom);
            return new ToolResultFile(file, truncated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            Logger.Debug(ex, "save tool result failed directory={Directory}", directory);
            return ToolResultFile.Failed;
        }
    }

    /// <summary>
    /// 把 glob 转成匹配「/ 分隔相对路径」的正则：不含 / 的模式匹配任意深度的文件名；
    /// 含 / 时锚定相对路径，** 可跨目录，* 与 ? 不跨目录。
    /// </summary>
    private static Regex? BuildGlobRegex(string? glob)
    {
        if (string.IsNullOrWhiteSpace(glob)) return null;

        var pattern = glob.Replace('\\', '/');
        while (pattern.StartsWith("./", StringComparison.Ordinal)) pattern = pattern[2..];
        // 不含分隔符：在任意深度匹配文件名（* 与 *.ts 都搜索整棵树）
        if (!pattern.Contains('/')) pattern = "**/" + pattern;

        var builder = new StringBuilder("^", pattern.Length * 2);
        for (var index = 0; index < pattern.Length; index++)
        {
            var ch = pattern[index];
            switch (ch)
            {
                case '*':
                    if (index + 1 < pattern.Length && pattern[index + 1] == '*')
                    {
                        index++;
                        // "**/" 匹配零个或多个完整目录，让 **/*.ts 也能匹配根目录下的文件
                        if (index + 1 < pattern.Length && pattern[index + 1] == '/')
                        {
                            index++;
                            builder.Append("(?:.*/)?");
                        }
                        else
                        {
                            builder.Append(".*");
                        }
                    }
                    else
                    {
                        builder.Append("[^/]*");
                    }
                    break;
                case '?':
                    builder.Append("[^/]");
                    break;
                default:
                    builder.Append(Regex.Escape(ch.ToString()));
                    break;
            }
        }

        builder.Append('$');
        return new Regex(
            builder.ToString(),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// 把 include / glob 模式转成匹配「/ 分隔相对路径」的正则集合：支持 {a,b} 花括号展开；
    /// 不含 / 的模式匹配任意深度的文件名。模式为空时返回 null。
    /// </summary>
    private static Regex[]? BuildGlobMatchers(string? glob)
    {
        if (string.IsNullOrWhiteSpace(glob)) return null;

        try
        {
            var matchers = ExpandBraces(glob).Select(BuildGlobRegex).OfType<Regex>().ToArray();
            return matchers.Length == 0 ? null : matchers;
        }
        catch (ArgumentException)
        {
            // 单个模式非法时按「不过滤」处理，避免一次笔误让整次搜索失败
            return null;
        }
    }

    /// <summary>
    /// 判断路径是否匹配任一 glob：匹配超时视为不匹配，并把 timedOut 置位供调用方回报。
    /// </summary>
    private static bool MatchesAny(IReadOnlyList<Regex> matchers, string path, ref bool timedOut)
    {
        foreach (var matcher in matchers)
        {
            try
            {
                if (matcher.IsMatch(path)) return true;
            }
            catch (RegexMatchTimeoutException)
            {
                timedOut = true;
            }
        }

        return false;
    }

    /// <summary>
    /// 展开 glob 里的 {a,b,c} 花括号为多个模式：从最内层一对方括号开始展开，因此支持嵌套；
    /// 花括号不成对时按字面量返回。
    /// </summary>
    private static IEnumerable<string> ExpandBraces(string pattern)
    {
        // 最内层的一对：最后一个 { 之后遇到的第一个 }
        var open = -1;
        var close = -1;
        for (var index = 0; index < pattern.Length; index++)
        {
            if (pattern[index] == '{')
            {
                open = index;
            }
            else if (pattern[index] == '}' && open >= 0)
            {
                close = index;
                break;
            }
        }

        if (open < 0 || close < 0)
        {
            yield return pattern;
            yield break;
        }

        var prefix = pattern[..open];
        var suffix = pattern[(close + 1)..];
        foreach (var option in pattern[(open + 1)..close].Split(','))
        {
            foreach (var expanded in ExpandBraces(prefix + option + suffix))
                yield return expanded;
        }
    }

    /// <summary>深度优先枚举文件，跳过版本库/构建目录与重解析点，读目录失败时自动跳过。</summary>
    private static IEnumerable<string> EnumerateSearchFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();

            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                bool isDirectory;
                try
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Hidden) != 0) continue;
                    isDirectory = (attributes & FileAttributes.Directory) != 0;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 单个条目不可访问：跳过，不影响其余结果
                    continue;
                }

                if (isDirectory)
                {
                    if (!SearchSkippedDirectories.Contains(Path.GetFileName(entry))) pending.Push(entry);
                }
                else
                {
                    yield return entry;
                }
            }
        }
    }

    /// <summary>
    /// 深度优先枚举所有文件：包含隐藏文件；includeIgnored 为 false 时跳过
    /// 版本库/构建目录（如 .git、node_modules），为 true 时只跳过重解析点，避免符号链接成环。
    /// </summary>
    private static IEnumerable<string> EnumerateAllFiles(string root, bool includeIgnored)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();

            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                bool isDirectory;
                try
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    isDirectory = (attributes & FileAttributes.Directory) != 0;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 单个条目不可访问：跳过，不影响其余结果
                    continue;
                }

                if (isDirectory)
                {
                    if (includeIgnored || !SearchSkippedDirectories.Contains(Path.GetFileName(entry)))
                        pending.Push(entry);
                }
                else
                {
                    yield return entry;
                }
            }
        }
    }
}
