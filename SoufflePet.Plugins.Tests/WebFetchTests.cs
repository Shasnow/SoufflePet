// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoufflePet.Plugins.BrowserUse.Browser;
using SoufflePet.Plugins.BrowserUse.Web;
using Xunit;

namespace SoufflePet.Plugins.Tests;

/// <summary>浏览器插件 web_fetch 的抓取编排：静态页、SPA 渲染、请求头透传与各类错误的结构化返回。</summary>
public sealed class WebFetchTests
{
    private const string PageUrl = "https://example.com/page";

    [Fact]
    public async Task FetchesStaticPageWithoutRenderer()
    {
        var handler = new StubHandler(_ => Html("<html><body><h1>静态页面</h1></body></html>"));

        var result = await FetchAsync(handler, renderer: null);

        Assert.Equal(200, result.GetProperty("statusCode").GetInt32());
        Assert.False(result.GetProperty("rendered").GetBoolean());
        Assert.Contains("静态页面", result.GetProperty("content").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("error").ValueKind);
    }

    [Fact]
    public async Task ReturnsRenderedMarkdownForSpa()
    {
        var handler = new StubHandler(_ => Html("<html><body><div id=\"app\"></div></body></html>"));
        var renderer = new StubRenderer((_, _) => new BrowserPageRenderResult(
            200,
            "https://example.com/app",
            "渲染后的标题",
            "# 标题\n\nJavaScript 动态内容"));

        var result = await FetchAsync(handler, renderer);

        Assert.True(result.GetProperty("rendered").GetBoolean());
        Assert.Equal("渲染后的标题", result.GetProperty("title").GetString());
        Assert.Equal("https://example.com/app", result.GetProperty("finalUrl").GetString());
        Assert.Contains("JavaScript 动态内容", result.GetProperty("content").GetString());
        Assert.DoesNotContain("<html", result.GetProperty("content").GetString());
    }

    [Fact]
    public async Task ForwardsCustomHeadersToHttpAndBrowser()
    {
        string? sentAuthorization = null;
        var handler = new StubHandler(request =>
        {
            sentAuthorization = request.Headers.TryGetValues("Authorization", out var values)
                ? values.Single()
                : null;
            return Html("<html><body>ok</body></html>");
        });
        var renderer = new StubRenderer((_, _) => new BrowserPageRenderResult(200, PageUrl, "ok", "ok"));

        var result = await FetchAsync(handler, renderer, new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer token",
        });

        Assert.Equal("Bearer token", sentAuthorization);
        Assert.Equal("Bearer token", renderer.LastHeaders!["Authorization"]);
        Assert.True(result.GetProperty("rendered").GetBoolean());
    }

    [Fact]
    public async Task ReadsJsonWithoutStartingBrowser()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json"),
        });
        var renderer = new StubRenderer((_, _) => throw new InvalidOperationException("不应调用渲染器"));

        var result = await FetchAsync(handler, renderer);

        Assert.False(result.GetProperty("rendered").GetBoolean());
        Assert.Contains("\"ok\":true", result.GetProperty("content").GetString());
        Assert.False(renderer.Called);
    }

    [Fact]
    public async Task ReturnsStructuredErrorWhenNetworkFails()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("连接被拒绝"));

        var result = await FetchAsync(handler, renderer: null);

        Assert.Equal(0, result.GetProperty("statusCode").GetInt32());
        var error = result.GetProperty("error").GetString();
        Assert.NotNull(error);
        Assert.Contains("网络请求失败", error);
        Assert.Contains("连接被拒绝", error);
    }

    [Fact]
    public async Task ReturnsStructuredErrorWhenRenderTimesOut()
    {
        var handler = new StubHandler(_ => Html("<html><body>loading</body></html>"));
        var renderer = new StubRenderer((_, _) => throw new TimeoutException());

        var result = await FetchAsync(handler, renderer);

        Assert.Equal(200, result.GetProperty("statusCode").GetInt32());
        var error = result.GetProperty("error").GetString();
        Assert.NotNull(error);
        Assert.Contains("页面渲染失败", error);
        Assert.Contains("页面加载超时", error);
    }

    [Fact]
    public async Task ReportsHttpStatusForNotFoundPage()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("<html><body>not found</body></html>", Encoding.UTF8, "text/html"),
        });

        var result = await FetchAsync(handler, renderer: null);

        Assert.Equal(404, result.GetProperty("statusCode").GetInt32());
        Assert.Contains("not found", result.GetProperty("content").GetString());
    }

    [Fact]
    public async Task SavesFullMarkdownWhenTruncated()
    {
        var longMarkdown = "# 标题\n\n" + new string('x', 40000);
        var handler = new StubHandler(_ => Html("<html><body>page</body></html>"));
        var renderer = new StubRenderer((_, _) => new BrowserPageRenderResult(200, PageUrl, "长文", longMarkdown));
        var directory = Path.Combine(Path.GetTempPath(), "souffle-web-fetch-tests", Guid.NewGuid().ToString("N"));

        try
        {
            var result = await FetchAsync(handler, renderer, outputDirectory: directory);

            Assert.True(result.GetProperty("truncated").GetBoolean());
            Assert.Equal(32768, result.GetProperty("content").GetString()!.Length);
            var savedPath = result.GetProperty("savedPath").GetString();
            Assert.NotNull(savedPath);
            Assert.True(File.Exists(savedPath));
            Assert.Equal(longMarkdown, File.ReadAllText(savedPath));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RendererRejectsNewRequestsAfterDispose()
    {
        // 关闭后新请求必须在排队前就快速失败（ObjectDisposedException），
        // 不能等到 Release 时撞上已释放的信号量、被上层误报成"渲染/网络失败"。
        var renderer = new WebPageFetcher();
        renderer.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            renderer.RenderAsync(new Uri(PageUrl), new Dictionary<string, string>(), CancellationToken.None));
    }

    private static Task<JsonElement> FetchAsync(
        HttpMessageHandler handler,
        IBrowserPageRenderer? renderer,
        IReadOnlyDictionary<string, string>? headers = null,
        string? outputDirectory = null) =>
        FetchCoreAsync(handler, renderer, headers, outputDirectory);

    private static async Task<JsonElement> FetchCoreAsync(
        HttpMessageHandler handler,
        IBrowserPageRenderer? renderer,
        IReadOnlyDictionary<string, string>? headers,
        string? outputDirectory)
    {
        using var client = new HttpClient(handler);
        var json = await WebFetcher.FetchPageAsync(
            client,
            renderer,
            PageUrl,
            timeoutSeconds: 5,
            headers,
            outputDirectory,
            CancellationToken.None);
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private static HttpResponseMessage Html(string html) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(html, Encoding.UTF8, "text/html"),
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }

    private sealed class StubRenderer(
        Func<Uri, IReadOnlyDictionary<string, string>, BrowserPageRenderResult> render) : IBrowserPageRenderer
    {
        public bool Called { get; private set; }

        public IReadOnlyDictionary<string, string>? LastHeaders { get; private set; }

        public Task<BrowserPageRenderResult> RenderAsync(
            Uri url,
            IReadOnlyDictionary<string, string> headers,
            CancellationToken cancellationToken)
        {
            Called = true;
            LastHeaders = headers;
            return Task.FromResult(render(url, headers));
        }
    }
}
