// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace SoufflePet.Plugins.BrowserUse.Browser;

/// <summary>JS 渲染器：由真实浏览器执行页面脚本后返回 DOM；单元测试可替换成假实现。</summary>
internal interface IBrowserPageRenderer
{
    Task<BrowserPageRenderResult> RenderAsync(
        Uri url,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken);
}

/// <summary>渲染结果：文档响应状态码（浏览器取不到时为 0）、最终地址、标题与转换后的 Markdown。</summary>
internal sealed record BrowserPageRenderResult(
    int StatusCode,
    string FinalUrl,
    string Title,
    string Markdown);

/// <summary>
/// 基于 WebView2 的网页渲染器：每次抓取临时创建一个屏幕外、经 DWM 隐藏的窗口，
/// 导航完成后轮询 DOM 直到内容稳定，取回执行过 JavaScript 的完整 outerHTML 后立即关闭窗口。
/// 与用户可见的 browser_open 窗口互不干扰，也不会留下常驻浏览器窗口。
/// </summary>
internal sealed class WebPageFetcher : IBrowserPageRenderer, IDisposable
{
    /// <summary>DOM 稳定判定：连续两次轮询长度一致并保持该时长后才认为渲染完成。</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan StableWindow = TimeSpan.FromMilliseconds(600);

    /// <summary>单次页面脚本的执行上限：脚本卡住时不能把整次抓取一起拖死。</summary>
    private static readonly TimeSpan ScriptTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// WebView2 用户数据目录：与宿主 React 主窗口、browser_open 窗口共用，
    /// Cookie / 登录态 / 缓存互通（同进程多个 WebView 共用同一目录受支持）。
    /// </summary>
    private static readonly string UserDataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SoufflePet",
        "WebView2");

    /// <summary>串行化闸门：一次只渲染一个页面，隐藏窗口与请求头状态不会互相覆盖。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>DWM 窗口隐藏属性（Windows 8+）：窗口仍在渲染，但不会出现在桌面上。</summary>
    private const int DwmwaCloak = 13;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private Window? _window;
    private NativeWebView? _view;
    private IReadOnlyDictionary<string, string> _requestHeaders = new Dictionary<string, string>();
    private string _requestHost = string.Empty;
    private TaskCompletionSource<bool>? _navigation;
    private bool _disposed;

    public async Task<BrowserPageRenderResult> RenderAsync(
        Uri url,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        // 在排队之前先判关闭：Dispose 不释放 gate（见 Dispose 注释），但已关闭时不能再接新请求。
        // 若放到 WaitAsync 之后，关闭期间排队/在途的操作在 Release 时会撞上已释放的信号量。
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var view = await EnsureViewAsync(cancellationToken).ConfigureAwait(false);
            _requestHeaders = headers;
            _requestHost = url.Host;

            var navigation = BeginNavigation(cancellationToken);
            await Dispatcher.UIThread.InvokeAsync(() => view.Navigate(url));
            if (!await navigation.ConfigureAwait(false))
                throw new InvalidOperationException("页面加载失败：导航未完成或已被拒绝。");

            await WaitForDomStableAsync(view, cancellationToken).ConfigureAwait(false);
            return await ReadPageAsync(view, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // 每次抓取结束（成功、失败或取消）都销毁隐藏窗口，不留下常驻的浏览器窗口
            await CloseWindowAsync().ConfigureAwait(false);
            _gate.Release();
        }
    }

    /// <summary>销毁本次抓取创建的窗口（UI 线程）；下次抓取会重新创建。</summary>
    private async Task CloseWindowAsync()
    {
        var window = _window;
        var view = _view;
        _window = null;
        _view = null;
        _requestHeaders = new Dictionary<string, string>();
        Interlocked.Exchange(ref _navigation, null)?.TrySetResult(false);

        if (window is null) return;

        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => DestroyWindow(window, view));
        }
        catch
        {
            // UI 线程可能正在关闭，忽略即可
        }
    }

    /// <summary>懒创建屏幕外的窗口；创建与显示都在 UI 线程完成。</summary>
    private async Task<NativeWebView> EnsureViewAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_view is { } existing) return existing;

        NativeWebView? created = null;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var window = new Window
            {
                Width = 1280,
                Height = 2000,
                ShowInTaskbar = false,
                ShowActivated = false,
                CanResize = false,
                WindowDecorations = WindowDecorations.None,
                WindowStartupLocation = WindowStartupLocation.Manual,
                // 放到屏幕外：WebView2 需要真实、可见的窗口句柄才能正常导航与执行脚本
                Position = new PixelPoint(-32000, -32000),
            };

            created = new NativeWebView();
            created.EnvironmentRequested += OnEnvironmentRequested;
            created.WebResourceRequested += OnWebResourceRequested;
            created.NavigationCompleted += OnNavigationCompleted;
            window.Content = created;

            try
            {
                window.Show();
                // 有些窗口管理器会把初始位置拉回可见区域，Show 之后再挪一次
                window.Position = new PixelPoint(-32000, -32000);
                CloakWindow(window);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"无法启动网页渲染器：请确认系统已安装 WebView2 运行时（{ex.Message}）。", ex);
            }

            _window = window;
            _view = created;
        });

        return created ?? throw new InvalidOperationException("网页渲染器创建失败。");
    }

    /// <summary>
    /// 用 DWM cloaking 把窗口从桌面隐藏：窗口保持“可见”状态，WebView2 的导航与脚本不受影响，
    /// 但用户看不到窗口，也不会出现在 Alt-Tab / 任务栏里。
    /// </summary>
    private static void CloakWindow(Window window)
    {
        var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero) return;

        var cloak = 1;
        _ = DwmSetWindowAttribute(handle, DwmwaCloak, ref cloak, sizeof(int));
    }

    private static void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        if (e is not WindowsWebView2EnvironmentRequestedEventArgs webView2) return;

        webView2.UserDataFolder = UserDataFolder;
#if DEBUG
        webView2.EnableDevTools = true;
#endif
    }

    /// <summary>把调用方请求头追加到目标站点的请求上；第三方域不携带，避免泄露凭证。</summary>
    private void OnWebResourceRequested(object? sender, WebResourceRequestedEventArgs e)
    {
        if (_requestHeaders.Count == 0) return;
        if (!string.Equals(e.Request.Uri.Host, _requestHost, StringComparison.OrdinalIgnoreCase)) return;

        foreach (var (name, value) in _requestHeaders)
        {
            try
            {
                e.Request.Headers.TrySet(name, value);
            }
            catch
            {
                // 非法头名/头值由底层拒绝即可，不影响这次抓取
            }
        }
    }

    /// <summary>导航完成回调（UI 线程）：只置位等待信号，不做别的。</summary>
    private void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e) =>
        Interlocked.Exchange(ref _navigation, null)?.TrySetResult(e.IsSuccess);

    /// <summary>先登记等待信号再发起导航，避免页面太快加载完、信号在登记前错过。</summary>
    private Task<bool> BeginNavigation(CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _navigation, tcs)?.TrySetResult(false);
        return tcs.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// 轮询 readyState 与 DOM 长度，连续两次一致并保持一小段时间后再回读：
    /// 单页应用的数据请求发生在 load 之后，导航完成时 DOM 往往还是空壳。
    /// </summary>
    private static async Task WaitForDomStableAsync(NativeWebView view, CancellationToken cancellationToken)
    {
        const string stateScript =
            "document.readyState + '|' + (document.documentElement ? document.documentElement.outerHTML.length : 0)";

        var lastLength = -1;
        var stableSince = DateTime.UtcNow;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var raw = await InvokeScriptAsync(view, stateScript, cancellationToken).ConfigureAwait(false);
            var state = UnwrapScriptResult(raw) ?? string.Empty;
            var parts = state.Split('|');
            var ready = parts.Length == 2 && parts[0] == "complete";
            var length = parts.Length == 2 && int.TryParse(parts[1], out var parsed) ? parsed : -1;

            if (ready && length > 0 && length == lastLength)
            {
                if (DateTime.UtcNow - stableSince >= StableWindow) return;
            }
            else
            {
                lastLength = length;
                stableSince = DateTime.UtcNow;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>一次性取回最终地址、标题、文档响应状态码与转换后的 Markdown。</summary>
    private static async Task<BrowserPageRenderResult> ReadPageAsync(
        NativeWebView view, CancellationToken cancellationToken)
    {
        const string resultScript = """
            JSON.stringify((function () {
              function esc(text) {
                return String(text || '').replace(/([\\`*_[\]<>])/g, '\\$1');
              }
              function clean(text) {
                return String(text || '').replace(/\s+/g, ' ').trim();
              }
              var skip = ['script','style','noscript','svg','canvas','iframe','form','input','button',
                          'select','textarea','template','head'];
              function inline(node) {
                var out = '';
                for (var child = node.firstChild; child; child = child.nextSibling) {
                  if (child.nodeType === 3) {
                    out += esc(String(child.nodeValue || '').replace(/\s+/g, ' '));
                    continue;
                  }
                  if (child.nodeType !== 1) continue;
                  var tag = child.tagName.toLowerCase();
                  if (skip.indexOf(tag) >= 0) continue;
                  if (tag === 'br') { out += '  \n'; continue; }
                  if (tag === 'img') {
                    out += '![' + clean(child.alt) + '](' + (child.src || '') + ')';
                    continue;
                  }
                  if (tag === 'a') {
                    var text = inline(child);
                    var href = child.href || '';
                    out += href ? '[' + text + '](' + href + ')' : text;
                    continue;
                  }
                  if (tag === 'strong' || tag === 'b') { out += '**' + inline(child) + '**'; continue; }
                  if (tag === 'em' || tag === 'i') { out += '*' + inline(child) + '*'; continue; }
                  if (tag === 'del' || tag === 's') { out += '~~' + inline(child) + '~~'; continue; }
                  if (tag === 'code') {
                    out += '`' + String(child.textContent || '').replace(/`/g, '\\`') + '`';
                    continue;
                  }
                  out += inline(child);
                }
                return out.trim();
              }
              function table(node) {
                var rows = [];
                node.querySelectorAll('tr').forEach(function (tr) {
                  var cells = [];
                  tr.querySelectorAll('th,td').forEach(function (cell) {
                    cells.push(inline(cell).replace(/\|/g, '\\|').replace(/\n/g, ' '));
                  });
                  if (cells.length) rows.push(cells);
                });
                if (!rows.length) return '';
                var width = 0;
                rows.forEach(function (row) { width = Math.max(width, row.length); });
                function line(cells) {
                  var padded = cells.slice();
                  while (padded.length < width) padded.push('');
                  return '| ' + padded.join(' | ') + ' |';
                }
                var out = [line(rows[0]), '|' + new Array(width + 1).join(' --- |')];
                for (var i = 1; i < rows.length; i++) out.push(line(rows[i]));
                return out.join('\n');
              }
              function block(node, depth) {
                var out = '';
                for (var child = node.firstChild; child; child = child.nextSibling) {
                  if (child.nodeType === 3) {
                    var text = clean(child.nodeValue);
                    if (text) out += text + ' ';
                    continue;
                  }
                  if (child.nodeType !== 1) continue;
                  var tag = child.tagName.toLowerCase();
                  if (skip.indexOf(tag) >= 0) continue;
                  if (/^h[1-6]$/.test(tag)) {
                    out += '\n' + new Array(Number(tag[1]) + 1).join('#') + ' ' + inline(child) + '\n\n';
                  } else if (tag === 'p') {
                    out += inline(child) + '\n\n';
                  } else if (tag === 'pre') {
                    var codeNode = child.querySelector('code');
                    var code = String(child.textContent || '').replace(/\n$/, '');
                    var match = codeNode && codeNode.className
                      ? String(codeNode.className).match(/language-([\w-]+)/)
                      : null;
                    out += '\n```' + (match ? match[1] : '') + '\n' + code + '\n```\n\n';
                  } else if (tag === 'blockquote') {
                    out += block(child, depth)
                      .split('\n')
                      .map(function (line) { return '> ' + line; })
                      .join('\n') + '\n\n';
                  } else if (tag === 'ul' || tag === 'ol') {
                    var index = 1;
                    for (var item = child.firstChild; item; item = item.nextSibling) {
                      if (item.nodeType !== 1 || item.tagName.toLowerCase() !== 'li') continue;
                      var marker = tag === 'ol' ? (index++) + '. ' : '- ';
                      var body = block(item, depth + 1).trim();
                      out += new Array(depth + 1).join('  ') + marker + (body || inline(item)) + '\n';
                    }
                    out += '\n';
                  } else if (tag === 'hr') {
                    out += '\n---\n\n';
                  } else if (tag === 'table') {
                    var md = table(child);
                    if (md) out += '\n' + md + '\n\n';
                  } else if (['div','section','article','header','footer','main','aside','nav','figure','figcaption']
                      .indexOf(tag) >= 0) {
                    out += block(child, depth) + '\n';
                  } else {
                    out += inline(child);
                  }
                }
                return out;
              }
              try {
                var nav = performance.getEntriesByType('navigation')[0];
                return {
                  status: nav && typeof nav.responseStatus === 'number' ? nav.responseStatus : 0,
                  url: location.href,
                  title: document.title,
                  markdown: block(document.body, 0).replace(/\n{3,}/g, '\n\n').trim()
                };
              } catch (e) {
                return { error: String((e && e.message) || e) };
              }
            })())
            """;

        var raw = await InvokeScriptAsync(view, resultScript, cancellationToken).ConfigureAwait(false);
        var payload = UnwrapScriptResult(raw);
        if (string.IsNullOrWhiteSpace(payload))
            throw new InvalidOperationException("页面没有返回正文：可能仍在加载，或系统缺少 WebView2 运行时。");

        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
            throw new InvalidOperationException(error.GetString());

        var status = root.TryGetProperty("status", out var statusValue) && statusValue.ValueKind == JsonValueKind.Number
            ? statusValue.GetInt32()
            : 0;
        return new BrowserPageRenderResult(
            status,
            ReadString(root, "url"),
            ReadString(root, "title"),
            ReadString(root, "markdown"));
    }

    /// <summary>
    /// 在 UI 线程执行页面脚本并把返回值投递回来：用 Post + TaskCompletionSource 显式衔接，
    /// 与 browser_open 的脚本执行方式一致，避免调度器上下文带来的歧义。
    /// </summary>
    private static Task<string?> InvokeScriptAsync(
        NativeWebView view, string script, CancellationToken cancellationToken)
    {
        var source = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() => _ = CompleteScriptAsync(view, script, source));
        return source.Task.WaitAsync(ScriptTimeout, cancellationToken);
    }

    private static async Task CompleteScriptAsync(
        NativeWebView view, string script, TaskCompletionSource<string?> source)
    {
        try
        {
            source.TrySetResult(await view.InvokeScript(script).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            source.TrySetException(ex);
        }
    }

    /// <summary>适配器会把脚本返回的字符串再序列化一层，这里还原成原始 JSON / 文本。</summary>
    private static string? UnwrapScriptResult(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw[0] != '"') return raw;

        try
        {
            return JsonSerializer.Deserialize<string>(raw);
        }
        catch (JsonException)
        {
            return raw;
        }
    }

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var window = _window;
        var view = _view;
        _window = null;
        _view = null;
        _requestHeaders = new Dictionary<string, string>();
        Interlocked.Exchange(ref _navigation, null)?.TrySetResult(false);
        // 不释放 _gate：渲染可能正在线程池上执行（含 DOM 轮询，耗时数秒到数十秒），
        // 而 SemaphoreSlim 在途 WaitAsync / Release 撞上已 Dispose 会抛 ObjectDisposedException，
        // 被上层误报成"渲染/网络失败"。本类从未访问 AvailableWaitHandle，不 Dispose 不会泄漏资源；
        // 新请求由 RenderAsync 入口的 ThrowIfDisposed 拒绝即可。
        if (window is null) return;

        try
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                DestroyWindow(window, view);
            }
            else
            {
                // 退出路径上不阻塞等待 UI 线程：排队销毁，进程随后结束
                Dispatcher.UIThread.Post(() => DestroyWindow(window, view));
            }
        }
        catch
        {
            // UI 线程可能已关闭，忽略即可
        }
    }

    /// <summary>销毁窗口（必须在 UI 线程调用）：控件脱离可视树即销毁 WebView2 适配器。</summary>
    private void DestroyWindow(Window window, NativeWebView? view)
    {
        if (view is not null)
        {
            view.NavigationCompleted -= OnNavigationCompleted;
            view.WebResourceRequested -= OnWebResourceRequested;
            view.EnvironmentRequested -= OnEnvironmentRequested;
        }

        window.Content = null;
        window.Close();
    }
}
