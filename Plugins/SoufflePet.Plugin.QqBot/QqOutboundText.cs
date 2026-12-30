// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace SoufflePet.Plugins.QqBot;

/// <summary>
/// 出站正文的纯文本处理：引用标记、@ 标记、分段与内容过滤、按字数拆分，
/// 以及把标记转换成 QQ 官方机器人支持的文本 / markdown 写法。
/// 这里不发任何网络请求，便于单独测试。
/// </summary>
internal sealed class QqOutboundText
{
    /// <summary>配置正则的匹配超时：写出灾难性回溯时按「不分段 / 不过滤」降级，别把发送路径卡死。</summary>
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// 回复开头的引用标记：[quote:消息 id 或原句片段]；兼容中文方括号与全角冒号。
    /// 原句允许出现成对的方括号（例如历史里的「[图片] 名称」），避免照抄时标记失效。
    /// </summary>
    private static readonly Regex QuoteMarkerPattern = new(
        @"^\s*[\[【]\s*quote\s*[:：]\s*(?<quote>(?:[^\[\]【】]|\[[^\[\]【】]*\]|【[^\[\]【】]*】)+?)\s*[\]】]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        RegexTimeout);

    /// <summary>正文里的 @ 标记：[at:openid或昵称]；兼容中文方括号与全角冒号。</summary>
    private static readonly Regex AtMarkerPattern = new(
        @"[\[【]\s*at\s*[:：]\s*(?<target>[^\[\]【】]+?)\s*[\]】]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        RegexTimeout);

    /// <summary>@ 占位符的定界符：解析好的 at 目标先变成 \uE000目标\uE001，跟着分段与拆分一起走。</summary>
    private const char AtOpen = '\uE000';

    private const char AtClose = '\uE001';

    /// <summary>引用摘要的最大正文字数（方括号占位符不计入）。</summary>
    private const int QuotedSummaryLength = 60;

    private readonly ILogger _logger;
    private readonly Regex? _segmentRegex;
    private readonly Regex? _filterRegex;

    public QqOutboundText(ILogger logger, string? segmentRegex, string? filterRegex)
    {
        _logger = logger;
        _segmentRegex = CompileRegex(segmentRegex, "分段正则");
        _filterRegex = CompileRegex(filterRegex, "内容过滤正则");
    }

    /// <summary>
    /// 解析回复开头的引用标记 [quote:消息 id 或原句片段]，返回对应消息 id，并把标记从文本里移除。
    /// 找不到匹配消息时只移除标记，按普通回复发送。
    /// </summary>
    public string? ExtractQuoteMarker(ref string text, Func<string, string?> resolveTarget)
    {
        Match match;
        try
        {
            match = QuoteMarkerPattern.Match(text);
        }
        catch (RegexMatchTimeoutException ex)
        {
            _logger.LogWarning(ex, "解析引用标记超时，本次按普通回复发送");
            return null;
        }

        if (!match.Success) return null;

        var quote = match.Groups["quote"].Value.Trim();
        text = text[match.Length..].Trim();

        var messageId = resolveTarget(quote);
        if (messageId is null)
            _logger.LogDebug("引用目标未匹配到消息，按普通回复发送：{Quote}", quote);
        return messageId;
    }

    /// <summary>
    /// 把 [at:openid或昵称] 提前解析成占位符（\uE000目标\uE001），
    /// 让标记跟着分段与按字数拆分一起走，避免被切点截断；解析不出目标时退回纯文本 @昵称。
    /// 单聊不支持 @，一律退回文本。
    /// </summary>
    public string PrepareAtMarkers(string text, bool isGroup, Func<string, string?> resolveTarget)
    {
        try
        {
            if (!AtMarkerPattern.IsMatch(text)) return text;

            return AtMarkerPattern.Replace(text, match =>
            {
                var target = match.Groups["target"].Value.Trim();
                var resolved = isGroup ? resolveTarget(target) : null;
                if (resolved is null)
                {
                    _logger.LogDebug("未能解析 @ 目标，按纯文本发送：{Target}", target);
                    var next = match.Index + match.Length;
                    return next < text.Length && !char.IsWhiteSpace(text[next]) ? $"@{target} " : $"@{target}";
                }

                _logger.LogDebug("已解析 @ 目标：{Target} → {OpenId}", target, resolved);
                return $"{AtOpen}{resolved}{AtClose}";
            });
        }
        catch (RegexMatchTimeoutException ex)
        {
            _logger.LogWarning(ex, "解析 @ 标记超时，本次按纯文本发送");
            return text;
        }
    }

    /// <summary>按分段正则切分，并移除过滤正则命中的内容。</summary>
    public List<string> BuildChunks(string text, bool enableSegmentation)
    {
        string[] segments = enableSegmentation && _segmentRegex is not null
            ? SplitAtMatches(text, _segmentRegex)
            : [text];

        var chunks = new List<string>();
        foreach (var raw in segments)
        {
            var segment = FilterText(raw).Trim();
            if (segment.Length > 0) chunks.Add(segment);
        }

        return chunks;
    }

    /// <summary>间隔 = 下一句字数 × 每字毫秒，受单次上限约束；配置为 0 时不等待。</summary>
    public static int ComputeDelay(string nextChunk, int millisecondsPerChar, int maxDelayMilliseconds)
    {
        if (millisecondsPerChar <= 0) return 0;

        return Math.Min(nextChunk.Length * millisecondsPerChar, maxDelayMilliseconds);
    }

    /// <summary>
    /// 按字数拆分超长回复：不拆开代理对，也不拆开 @ 占位符。
    /// </summary>
    public static IEnumerable<string> SplitByLength(string text, int maxChars)
    {
        text = text.Trim();
        var index = 0;
        while (index < text.Length)
        {
            var length = Math.Min(maxChars, text.Length - index);
            var end = index + length;
            if (end < text.Length && char.IsHighSurrogate(text[end - 1])) length--;
            end = index + length;

            // 切点落在占位符中间时，尽量把整个占位符留在当前段；当前段放不下就整体挪到下一段
            var open = text.LastIndexOf(AtOpen, Math.Max(0, end - 1), end - index);
            if (open >= index)
            {
                var close = text.IndexOf(AtClose, open + 1);
                if (close >= end && close >= 0)
                {
                    if (open > index) end = open;
                    else end = Math.Min(text.Length, close + 1);
                }
            }

            length = end - index;
            if (length <= 0) break;

            yield return text.Substring(index, length);
            index += length;
        }
    }

    /// <summary>
    /// 把占位符还原成官方文本 / markdown 写法。
    /// 群聊 @ 用户需要 markdown 消息（msg_type=2），因此返回是否需要按 markdown 发送；
    /// @全体成员在文本消息里即可使用。
    /// </summary>
    public static (string Content, bool Markdown) BuildContent(string text)
    {
        if (text.IndexOf(AtOpen) < 0) return (text, false);

        var builder = new StringBuilder(text.Length + 32);
        var markdown = false;
        var start = 0;
        while (start < text.Length)
        {
            var open = text.IndexOf(AtOpen, start);
            if (open < 0)
            {
                builder.Append(text, start, text.Length - start);
                break;
            }

            builder.Append(text, start, open - start);
            var close = text.IndexOf(AtClose, open + 1);
            if (close < 0)
            {
                builder.Append(text, open, text.Length - open);
                break;
            }

            var target = text[(open + 1)..close];
            if (string.Equals(target, "all", StringComparison.OrdinalIgnoreCase))
            {
                builder.Append("<qqbot-at-everyone />");
            }
            else
            {
                builder.Append("<qqbot-at-user id=\"").Append(target).Append("\" />");
                markdown = true;
            }

            start = close + 1;
            if (start < text.Length && !char.IsWhiteSpace(text[start])) builder.Append(' ');
        }

        return (builder.ToString(), markdown);
    }

    /// <summary>把占位符还原成「@目标」，供会话历史记录使用。</summary>
    public static string DisplayText(string text)
    {
        if (text.IndexOf(AtOpen) < 0) return text;

        var builder = new StringBuilder(text.Length);
        var start = 0;
        while (start < text.Length)
        {
            var open = text.IndexOf(AtOpen, start);
            if (open < 0)
            {
                builder.Append(text, start, text.Length - start);
                break;
            }

            builder.Append(text, start, open - start);
            var close = text.IndexOf(AtClose, open + 1);
            if (close < 0)
            {
                builder.Append(text, open, text.Length - open);
                break;
            }

            builder.Append('@').Append(text, open + 1, close - open - 1);
            start = close + 1;
        }

        return builder.ToString();
    }

    /// <summary>
    /// 把被引用的正文压成一行短摘要，避免长文把历史记录撑爆。
    /// 方括号里的占位符（如「[图片 C:\...\x.png]」）不计入字数、也不会被截断。
    /// </summary>
    public static string Summarize(string text)
    {
        var single = ToSingleLine(text);
        if (single.Length == 0) return "[非文本消息]";

        var builder = new StringBuilder();
        var budget = QuotedSummaryLength;
        var truncated = false;
        for (var index = 0; index < single.Length;)
        {
            if (single[index] == '[')
            {
                var close = single.IndexOf(']', index + 1);
                if (close > index)
                {
                    builder.Append(single, index, close - index + 1);
                    index = close + 1;
                    continue;
                }
            }

            if (char.IsHighSurrogate(single[index])
                && index + 1 < single.Length
                && char.IsLowSurrogate(single[index + 1]))
            {
                if (budget < 2)
                {
                    if (!truncated)
                    {
                        builder.Append('…');
                        truncated = true;
                    }

                    budget = 0;
                    index += 2;
                    continue;
                }

                builder.Append(single, index, 2);
                budget -= 2;
                index += 2;
                continue;
            }

            if (budget == 0)
            {
                if (!truncated)
                {
                    builder.Append('…');
                    truncated = true;
                }

                index++;
                continue;
            }

            builder.Append(single[index]);
            budget--;
            index++;
        }

        return builder.ToString();
    }

    private static string ToSingleLine(string text)
        => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Trim();

    /// <summary>
    /// 按分段正则切分：只取匹配区间作为切分点，分隔符本身丢弃。
    /// 不用 Regex.Split——它会把用户写的具名捕获组内容也塞进结果。
    /// 匹配超时（灾难性回溯）时退化为整条不切分。
    /// </summary>
    private string[] SplitAtMatches(string text, Regex regex)
    {
        var segments = new List<string>();
        var start = 0;
        try
        {
            foreach (Match match in regex.Matches(text))
            {
                if (match.Index > start) segments.Add(text[start..match.Index]);
                start = match.Index + match.Length;
            }
        }
        catch (RegexMatchTimeoutException ex)
        {
            _logger.LogWarning(ex, "分段正则匹配超时，本次不分段：{Pattern}", regex.ToString());
            return [text];
        }

        if (start < text.Length) segments.Add(text[start..]);
        return [.. segments];
    }

    /// <summary>应用内容过滤正则；匹配超时时保留原文，不影响发送。</summary>
    private string FilterText(string text)
    {
        if (_filterRegex is null) return text;

        try
        {
            return _filterRegex.Replace(text, string.Empty);
        }
        catch (RegexMatchTimeoutException ex)
        {
            _logger.LogWarning(ex, "内容过滤正则匹配超时，本次不过滤：{Pattern}", _filterRegex.ToString());
            return text;
        }
    }

    /// <summary>编译配置里的正则；非法表达式记警告并忽略，避免影响发送。</summary>
    private Regex? CompileRegex(string? pattern, string label)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return null;

        try
        {
            return new Regex(
                pattern,
                RegexOptions.Compiled | RegexOptions.Multiline,
                RegexTimeout);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "{Label} 配置无效，已忽略：{Pattern}", label, pattern);
            return null;
        }
    }
}
