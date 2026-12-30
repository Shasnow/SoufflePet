// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;

using SoufflePet.Plugins.QqBot.Transport;

namespace SoufflePet.Plugins.QqBot;

/// <summary>表情解析、正文构建与发送者显示名解析。</summary>
public sealed partial class QqBotPlugin
{
    /// <summary>QQ 官方消息正文里的表情标记，形如 &lt;faceType=1,faceId="63",ext="..."&gt;。</summary>
    private static readonly Regex FaceTagPattern = new(
        @"<faceType=[^<>]*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>表情标记里的 ext 属性：base64 编码的 JSON，含表情文字。</summary>
    private static readonly Regex FaceExtPattern = new(
        @"(?:^|,)\s*ext\s*=\s*""(?<ext>[^""]*)""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>把消息正文里的表情标记转成可读文本，例如「[表情 囧]」。</summary>
    private static string ParseContent(string? raw)
    {
        var content = raw?.Trim() ?? string.Empty;
        if (content.IndexOf("<faceType=", StringComparison.OrdinalIgnoreCase) < 0) return content;

        return FaceTagPattern.Replace(content, match => FormatFace(match.Value)).Trim();
    }

    /// <summary>解析单个表情标记：优先使用 ext 里的文字，解析不到时退回「[表情]」。</summary>
    private static string FormatFace(string tag)
    {
        var ext = FaceExtPattern.Match(tag);
        if (ext.Success && DecodeFaceText(ext.Groups["ext"].Value) is { Length: > 0 } text)
            return $"[表情 {text}]";

        return "[表情]";
    }

    /// <summary>解码表情 ext（兼容 URL 安全 base64 与缺失的填充符），取出 JSON 里的 text 字段。</summary>
    private static string? DecodeFaceText(string base64)
    {
        var normalized = base64.Trim().Replace('-', '+').Replace('_', '/');
        normalized = (normalized.Length % 4) switch
        {
            2 => normalized + "==",
            3 => normalized + "=",
            _ => normalized,
        };

        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
            using var document = JsonDocument.Parse(json);
            var text = QqJson.GetString(document.RootElement, "text")?.Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// 命令文本判定：与宿主 <c>SlashCommandParser.TryParse</c> 的规则保持一致，
    /// 命中后不写会话历史、不做附件 / 引用补全，只按唤醒条件交给宿主执行。
    /// </summary>
    private static bool IsCommand(string text)
    {
        if (text.Contains('\n') || text.Contains('\r')) return false;

        var trimmed = text.TrimStart();
        return trimmed.Length >= 2 && trimmed[0] == '/' && !char.IsWhiteSpace(trimmed[1]);
    }

    /// <summary>
    /// 从事件里取出被引用消息的正文：message_type=103 时 msg_elements 第一项是引用内容。
    /// 没有引用时返回 null。
    /// </summary>
    private static string? ExtractQuotedContent(JsonElement data)
    {
        if (QqJson.GetInt(data, "message_type") != 103) return null;
        if (!data.TryGetProperty("msg_elements", out var elements)
            || elements.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var element in elements.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object) continue;
            var content = QqJson.GetString(element, "content");
            if (!string.IsNullOrWhiteSpace(content)) return content.Trim();
        }

        return null;
    }

    /// <summary>把被引用正文压成一行短摘要，作为引用字段与历史展示使用。</summary>
    private static string FormatQuote(string quotedContent)
        => QqOutboundText.Summarize(quotedContent);

    /// <summary>
    /// 拼出这条消息的正文：正文 + 已下载附件的本地路径。
    /// 只返回正文（不带「[会话 id] 发送者：」前缀），展示用的整行在读取历史时拼。
    /// </summary>
    private async Task<string> BuildBodyAsync(string content, JsonElement data)
    {
        if (!_downloadAttachments) return content;

        if (!data.TryGetProperty("attachments", out var attachments)
            || attachments.ValueKind != JsonValueKind.Array)
        {
            return content;
        }

        var additions = new List<string>();
        foreach (var item in attachments.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            var url = QqJson.GetString(item, "url");
            if (string.IsNullOrWhiteSpace(url)) continue;

            var contentType = QqJson.GetString(item, "content_type");
            var isImage = contentType is not null
                          && contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
            var label = isImage ? "图片" : "文件";

            var path = await DownloadAttachmentAsync(
                    url,
                    QqJson.GetString(item, "filename"),
                    contentType)
                .ConfigureAwait(false);

            additions.Add(path is null ? $"[{label}]" : $"[{label} {path}]");
        }

        return additions.Count == 0 ? content : content + "\n" + string.Join('\n', additions);
    }

    /// <summary>发送者显示名：手动映射优先，其次事件里的 username，最后回退 openid。</summary>
    private string ResolveSender(string openId, string? username)
    {
        if (_openIdNames.TryGetValue(openId, out var mapped)) return mapped;
        return username ?? openId;
    }

    /// <summary>
    /// 事件里自带的用户昵称。文档的 User 结构定义了 username，但实际推送可能为空串，
    /// 空值时返回 null，由调用方回退到 openid。
    /// </summary>
    private static string? EventUsername(JsonElement data)
    {
        var name = QqJson.GetString(data, "author", "username")?.Trim();
        return string.IsNullOrEmpty(name) ? null : name;
    }

    /// <summary>openid 缩写：只保留前 8 个字符，仅用于缺少发送者时的群标识。</summary>
    private static string ShortId(string openId)
        => openId.Length <= 8 ? openId : openId[..8];
}
