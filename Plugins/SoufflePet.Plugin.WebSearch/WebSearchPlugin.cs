// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Plugins.WebSearch;

/// <summary>
/// 联网搜索插件：把关键词交给百度千帆 AI 搜索，汇总返回网页的标题、链接与摘要。
/// API Key 从插件配置 apiKey 读取；摘要与总量都做截断，避免一次调用把上下文撑爆。
/// </summary>
public sealed class WebSearchPlugin : PluginBase
{
    /// <summary>联网搜索接口（百度千帆 AI 搜索）：POST + Bearer API Key。</summary>
    private const string Endpoint = "https://qianfan.baidubce.com/v2/ai_search/web_search";

    /// <summary>单次搜索请求的超时时间。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    /// <summary>单条搜索摘要回传给模型的最大长度，超出截断。</summary>
    private const int SearchSnippetMaxLength = 400;

    /// <summary>搜索结果整体回传给模型的最大长度，超出截断。</summary>
    private const int SearchOutputMaxLength = 6000;

    private readonly HttpClient _httpClient = new(WebSearchHttpClient.CreatePrimaryHandler())
    {
        Timeout = RequestTimeout,
    };

    private string _apiKey = string.Empty;

    protected override Task OnInitializedAsync(CancellationToken cancellationToken)
    {
        _apiKey = PluginConfigReader.GetString(Context.Configuration, "apiKey", string.Empty).Trim();
        Context.Logger.LogInformation(
            "联网搜索已就绪，API Key {State}",
            string.IsNullOrWhiteSpace(_apiKey) ? "未配置" : "已配置");
        return Task.CompletedTask;
    }

    protected override void OnToolsBuilding(ICollection<AIFunction> tools)
    {
        tools.Add(AIFunctionFactory.Create(
            WebSearch,
            new AIFunctionFactoryOptions
            {
                Name = "web_search",
                Description = "Search the web for current information",
                AdditionalProperties = new Dictionary<string, object?>
                {
                    ["display"] = "搜索 · {query}",
                },
            }));
    }

    /// <summary>禁用或退出时释放 HTTP 连接资源。</summary>
    public override Task ShutdownAsync(CancellationToken cancellationToken)
    {
        _httpClient.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// 联网搜索：把关键词交给百度千帆 AI 搜索，汇总返回网页的标题、链接与摘要。
    /// 摘要与总量都做截断，避免一次调用把上下文撑爆。
    /// </summary>
    private async Task<string> WebSearch(
        [Description("Search keywords; Baidu only uses the first 72 characters")]
        string query,
        [Description("Time range: week, month, semiyear, year; omitted means no limit")]
        string? recency = null,
        CancellationToken cancellationToken = default)
    {
        var apiKey = _apiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
            return "联网搜索未配置：请在「插件」页配置 web-search 插件的百度千帆 API Key（apiKey）。";

        query = query.Trim();
        if (query.Length == 0) return "搜索关键词不能为空。";

        var payload = new Dictionary<string, object?>
        {
            ["messages"] = new[] { new { role = "user", content = query } },
            ["search_source"] = "baidu_search_v2",
            ["edition"] = "standard",
            ["resource_type_filter"] = new[] { new { type = "web", top_k = 10 } },
        };
        if (!string.IsNullOrWhiteSpace(recency)) payload["search_recency_filter"] = recency.Trim();

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return $"联网搜索失败（HTTP {(int)response.StatusCode}）：{Truncate(body, 300)}";

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.TryGetProperty("code", out var code) && code.ValueKind != JsonValueKind.Null)
            return $"联网搜索失败（{code.GetRawText()}）：{ReadString(root, "message")}".Trim();

        if (!root.TryGetProperty("references", out var references) || references.ValueKind != JsonValueKind.Array)
            return "联网搜索没有返回结果。";

        var builder = new StringBuilder("联网搜索结果：");
        var count = 0;
        foreach (var item in references.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            // 本次只请求网页，视频/图片等结果直接跳过
            if (ReadString(item, "type") is { } type &&
                !string.Equals(type, "web", StringComparison.OrdinalIgnoreCase)) continue;

            var url = ReadString(item, "url");
            if (string.IsNullOrWhiteSpace(url)) continue;

            var title = ReadString(item, "title") ?? ReadString(item, "web_anchor") ?? "(无标题)";
            var snippet = ReadString(item, "snippet") ?? ReadString(item, "content") ?? string.Empty;
            var date = ReadString(item, "date");
            var site = ReadString(item, "website");

            builder.Append("\n\n").Append(++count).Append(". ").Append(title);
            if (!string.IsNullOrEmpty(date)) builder.Append("（").Append(date).Append("）");
            builder.Append('\n').Append(url);
            if (!string.IsNullOrWhiteSpace(site)) builder.Append("\n来源：").Append(site);
            if (snippet.Length > 0) builder.Append('\n').Append(Truncate(snippet.Trim(), SearchSnippetMaxLength));

            if (builder.Length >= SearchOutputMaxLength)
            {
                builder.Append("\n…（结果过多，已截断）");
                break;
            }
        }

        return count == 0 ? "联网搜索没有返回网页结果。" : builder.ToString();
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
