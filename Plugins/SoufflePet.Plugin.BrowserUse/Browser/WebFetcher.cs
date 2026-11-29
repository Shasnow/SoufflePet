// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoufflePet.Plugins.BrowserUse.Browser;

/// <summary>
/// web_fetch 的实现：先用 HTTP 拿到状态码与内容类型，HTML 再交给隐藏的 WebView2 执行 JS 并转成 Markdown，
/// 最终把状态码、最终地址、标题与 Markdown 以 JSON 形式回传给模型；超长时完整内容落盘并返回路径。
/// </summary>
internal sealed class WebFetcher : IDisposable
{
    /// <summary>等待页面加载与 JS 渲染完成的默认 / 最小 / 最大秒数。</summary>
    private const int DefaultTimeoutSeconds = 30;
    private const int MinTimeoutSeconds = 1;
    private const int MaxTimeoutSeconds = 120;

    /// <summary>回传给模型的正文上限；DOM 往往比普通文本大得多，超出截断并标记。</summary>
    private const int MaxContentChars = 32768;

    /// <summary>没有显式指定 User-Agent 时使用：部分站点会拒绝 HttpClient 的默认 UA。</summary>
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) SoufflePet/1.0";

    /// <summary>结果 JSON 保留中文原文，避免回传给模型时变成 \uXXXX。</summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string? _outputDirectory;
    private readonly WebPageFetcher _renderer = new();
    private readonly HttpClient _httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <param name="outputDirectory">正文超长时保存完整结果（Markdown / 文本）的目录；为 null 时只截断。</param>
    public WebFetcher(string? outputDirectory = null) => _outputDirectory = outputDirectory;

    public Task<string> FetchAsync(
        string url,
        int? timeoutSeconds,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken cancellationToken) =>
        FetchPageAsync(
            _httpClient, _renderer, url, timeoutSeconds, headers, _outputDirectory, cancellationToken);

    /// <summary>
    /// 抓取编排（内部静态，便于单测注入假的 HttpClient 与渲染器）：
    /// 先发 GET 拿状态码与 content-type，HTML 再交给渲染器等 JS 执行完取 Markdown。
    /// </summary>
    internal static async Task<string> FetchPageAsync(
        HttpClient httpClient,
        IBrowserPageRenderer? renderer,
        string url,
        int? timeoutSeconds,
        IReadOnlyDictionary<string, string>? headers,
        string? outputDirectory,
        CancellationToken cancellationToken)
    {
        if (!TryCreateWebUri(url, out var uri))
            return Json(0, url, null, null, false, null, null, false, null,
                "URL 无效：请提供 http/https 开头的完整地址。");

        var timeout = TimeSpan.FromSeconds(Math.Clamp(
            timeoutSeconds ?? DefaultTimeoutSeconds, MinTimeoutSeconds, MaxTimeoutSeconds));
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        var sentHeaders = BuildHeaders(headers);
        var status = 0;
        string? contentType = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            foreach (var (name, value) in sentHeaders)
                request.Headers.TryAddWithoutValidation(name, value);

            // 只读响应头：HTML 交给浏览器重新加载并渲染，无需再把正文下载一遍
            using var response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token)
                .ConfigureAwait(false);
            status = (int)response.StatusCode;
            contentType = response.Content.Headers.ContentType?.ToString();
            var finalUrl = response.RequestMessage?.RequestUri?.ToString() ?? uri.ToString();

            if (LooksLikeHtml(contentType) && renderer is not null)
            {
                try
                {
                    var rendered = await renderer
                        .RenderAsync(uri, sentHeaders, timeoutSource.Token)
                        .ConfigureAwait(false);
                    var (markdown, truncated, savedPath, saveError) =
                        PrepareContent(rendered.Markdown, outputDirectory, "md");
                    return Json(
                        rendered.StatusCode > 0 ? rendered.StatusCode : status,
                        uri.ToString(),
                        string.IsNullOrWhiteSpace(rendered.FinalUrl) ? finalUrl : rendered.FinalUrl,
                        contentType,
                        rendered: true,
                        rendered.Title,
                        markdown,
                        truncated,
                        savedPath,
                        saveError);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return Json(status, uri.ToString(), finalUrl, contentType, false, null, null, false, null,
                        $"页面渲染失败：{DescribeException(ex)}");
                }
            }

            if (!IsTextContent(contentType))
            {
                return Json(status, uri.ToString(), finalUrl, contentType, false, null, null, false, null,
                    $"非文本内容（{contentType ?? "未知类型"}），已返回状态码但不读取正文。");
            }

            var body = await response.Content.ReadAsStringAsync(timeoutSource.Token).ConfigureAwait(false);
            var (content, bodyTruncated, bodySavedPath, bodySaveError) =
                PrepareContent(body, outputDirectory, LooksLikeHtml(contentType) ? "html" : "txt");
            return Json(status, uri.ToString(), finalUrl, contentType, false, null, content, bodyTruncated,
                bodySavedPath, bodySaveError);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Json(status, url, null, contentType, false, null, null, false, null, "抓取已取消。");
        }
        catch (OperationCanceledException)
        {
            return Json(status, url, null, contentType, false, null, null, false, null,
                $"抓取超时（{timeout.TotalSeconds:0} 秒）：页面未在限定时间内加载或渲染完成。");
        }
        catch (Exception ex)
        {
            return Json(status, url, null, contentType, false, null, null, false, null,
                $"网络请求失败：{ex.Message}");
        }
    }

    /// <summary>只接受 http/https 绝对地址；其他协议（file、javascript 等）直接拒绝。</summary>
    private static bool TryCreateWebUri(string url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;
        uri = parsed;
        return true;
    }

    /// <summary>合并调用方请求头并补上默认 User-Agent；键名按不区分大小写处理。</summary>
    private static Dictionary<string, string> BuildHeaders(IReadOnlyDictionary<string, string>? headers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers is not null)
        {
            foreach (var (name, value) in headers)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                result[name.Trim()] = value?.Trim() ?? string.Empty;
            }
        }

        if (!result.ContainsKey("User-Agent")) result["User-Agent"] = DefaultUserAgent;
        return result;
    }

    /// <summary>HTML / XHTML 才需要浏览器渲染；content-type 缺失时按 HTML 处理。</summary>
    private static bool LooksLikeHtml(string? contentType) =>
        contentType is null
        || contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("application/xhtml", StringComparison.OrdinalIgnoreCase);

    /// <summary>只有文本类响应才读正文；图片、PDF 等只回报状态码与类型。</summary>
    private static bool IsTextContent(string? contentType) =>
        contentType is null
        || contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("xml", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("javascript", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 正文超长时把完整内容写入 outputDirectory，返回前 MaxContentChars 个字符用于回传：
    /// 截断只影响模型看到的部分，完整结果始终落盘并在 savedPath 里给出路径。
    /// </summary>
    private static (string Content, bool Truncated, string? SavedPath, string? Error) PrepareContent(
        string? text, string? outputDirectory, string extension)
    {
        var full = text ?? string.Empty;
        if (full.Length <= MaxContentChars) return (full, false, null, null);

        string? savedPath = null;
        string? error = null;
        if (!string.IsNullOrWhiteSpace(outputDirectory))
        {
            try
            {
                Directory.CreateDirectory(outputDirectory);
                var name = $"web-fetch-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.{extension}";
                savedPath = Path.Combine(outputDirectory, name);
                File.WriteAllText(savedPath, full, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                savedPath = null;
                error = $"完整内容保存失败：{ex.Message}";
            }
        }

        return (full[..MaxContentChars], true, savedPath, error);
    }

    private static string DescribeException(Exception ex) => ex switch
    {
        TimeoutException => "页面加载超时。",
        OperationCanceledException => "页面加载被取消。",
        _ => ex.Message,
    };

    /// <summary>统一的结果 JSON：无论成功失败都带 statusCode / content / error 字段。</summary>
    private static string Json(
        int statusCode,
        string url,
        string? finalUrl,
        string? contentType,
        bool rendered,
        string? title,
        string? content,
        bool truncated,
        string? savedPath,
        string? error) =>
        JsonSerializer.Serialize(new
        {
            statusCode,
            url,
            finalUrl,
            contentType,
            rendered,
            title,
            truncated,
            content = content ?? string.Empty,
            savedPath,
            error,
        }, JsonOptions);

    public void Dispose()
    {
        _httpClient.Dispose();
        _renderer.Dispose();
    }
}
