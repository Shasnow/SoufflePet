// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.NapCat.Contracts;

namespace SoufflePet.Plugins.NapCat.Support;

/// <summary>下载消息里的图片/文件到本地缓存目录，供模型读取。</summary>
internal sealed class NapCatAttachmentDownloader
{
    /// <summary>单个附件允许下载的最大字节数。</summary>
    private const long MaxAttachmentBytes = 20 * 1024 * 1024;

    /// <summary>单个附件的下载超时。</summary>
    private static readonly TimeSpan AttachmentDownloadTimeout = TimeSpan.FromSeconds(60);

    /// <summary>附件缓存保留天数；启动时清理超过这个天数的文件。</summary>
    private const int RetentionDays = 7;

    /// <summary>已下载路径的缓存条目上限：只用于避免重复下载，超出后淘汰最早的记录。</summary>
    private const int MaxCachedDownloads = 1000;

    /// <summary>下载附件用的 HTTP 客户端（插件内共享）；IPv4 优先建连的实现收敛在 Sdk。</summary>
    private static readonly HttpClient Http = Ipv4HttpClient.Create();

    private readonly ILogger _logger;
    private readonly string _attachmentCacheDir;
    private readonly CancellationToken _shutdownToken;

    /// <summary>URL / 图片文件标识 → 已下载的本地路径；同一张图片被引用时直接复用，避免重复下载。</summary>
    private readonly Lock _cacheSync = new();
    private readonly Dictionary<string, string> _downloaded = new(StringComparer.Ordinal);
    private readonly Queue<string> _downloadOrder = new();

    public NapCatAttachmentDownloader(
        ILogger logger,
        string attachmentCacheDir,
        CancellationToken shutdownToken)
    {
        _logger = logger;
        _attachmentCacheDir = attachmentCacheDir;
        _shutdownToken = shutdownToken;
    }

    /// <summary>清理缓存目录里超过保留期的附件；启动时调用，由插件放到后台执行。</summary>
    public void CleanupExpired()
    {
        try
        {
            if (!Directory.Exists(_attachmentCacheDir))
            {
                _logger.LogInformation("NapCat 附件缓存目录不存在，跳过清理：{Dir}", _attachmentCacheDir);
                return;
            }

            var cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
            var scanned = 0;
            var removed = 0;
            foreach (var path in Directory.EnumerateFiles(_attachmentCacheDir))
            {
                scanned++;
                try
                {
                    if (File.GetLastWriteTimeUtc(path) >= cutoff) continue;

                    File.Delete(path);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(ex, "清理过期附件失败：{Path}", path);
                }
            }

            _logger.LogInformation(
                "NapCat 附件缓存清理完成：扫描 {Scanned} 个文件，删除 {Removed} 个超过 {Days} 天的附件（目录 {Dir}）",
                scanned,
                removed,
                RetentionDays,
                _attachmentCacheDir);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "清理 NapCat 附件缓存失败");
        }
    }

    /// <summary>把正文里的附件占位符替换成「[图片 本地路径]」；下载失败时退回「[图片]」。</summary>
    public async Task<string> HydrateAsync(string line, IReadOnlyList<NapCatPendingAttachment> attachments)
    {
        foreach (var attachment in attachments)
        {
            var path = await DownloadAsync(attachment).ConfigureAwait(false);
            var replacement = path is null
                ? attachment.Fallback
                : $"[{attachment.Label} {path}]";
            line = line.Replace(attachment.Placeholder, replacement, StringComparison.Ordinal);
        }

        return line;
    }

    /// <summary>
    /// 下载单个附件到缓存目录，成功返回本地绝对路径，失败或超限返回 null。
    /// 本次运行期间下载过的附件直接复用缓存路径：引用一张已经收到过的图片时不会再下载一次。
    /// </summary>
    private async Task<string?> DownloadAsync(NapCatPendingAttachment attachment)
    {
        var cacheKey = CacheKey(attachment);
        lock (_cacheSync)
        {
            // 缓存文件被人为清理时视为未下载，重新拉取一次
            if (_downloaded.TryGetValue(cacheKey, out var cached) && File.Exists(cached)) return cached;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken);
            timeout.CancelAfter(AttachmentDownloadTimeout);

            using var response = await Http
                .GetAsync(attachment.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "下载{Label}失败：{Url} 返回 {Status}",
                    attachment.Label,
                    attachment.Url,
                    (int)response.StatusCode);
                return null;
            }

            if (response.Content.Headers.ContentLength is > MaxAttachmentBytes)
            {
                _logger.LogWarning(
                    "跳过{Label}：{Url} 超过 {Limit} 字节",
                    attachment.Label,
                    attachment.Url,
                    MaxAttachmentBytes);
                return null;
            }

            var path = Path.Combine(
                _attachmentCacheDir,
                BuildFileName(attachment, response.Content.Headers.ContentType?.MediaType));
            Directory.CreateDirectory(_attachmentCacheDir);

            var tooLarge = false;
            await using (var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
            await using (var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                long total = 0;
                while (true)
                {
                    var read = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                    if (read == 0) break;

                    total += read;
                    if (total > MaxAttachmentBytes)
                    {
                        tooLarge = true;
                        break;
                    }

                    await target.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                }
            }

            if (tooLarge)
            {
                File.Delete(path);
                _logger.LogWarning(
                    "跳过{Label}：{Url} 超过 {Limit} 字节",
                    attachment.Label,
                    attachment.Url,
                    MaxAttachmentBytes);
                return null;
            }

            _logger.LogInformation("已保存{Label}到 {Path}", attachment.Label, path);
            Remember(cacheKey, path);
            return path;
        }
        catch (OperationCanceledException) when (!_shutdownToken.IsCancellationRequested)
        {
            _logger.LogWarning("下载{Label}超时：{Url}", attachment.Label, attachment.Url);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "下载{Label}失败：{Url}", attachment.Label, attachment.Url);
            return null;
        }
    }

    /// <summary>
    /// 去重键：图片优先用平台给的 file 标识——它指向同一张图，且不随地址里的时效令牌变化；
    /// 文件等其它附件仍按 URL 去重，避免不同文件恰好重名时互相误用。
    /// </summary>
    internal static string CacheKey(NapCatPendingAttachment attachment)
    {
        var fileName = attachment.FileName?.Trim();
        if (attachment.Prefix == "image" && !string.IsNullOrEmpty(fileName))
            return "image:" + fileName;

        return "url:" + attachment.Url;
    }

    /// <summary>记住下载结果；超过上限时淘汰最早的记录（只影响去重，不会删除磁盘上的文件）。</summary>
    private void Remember(string cacheKey, string path)
    {
        lock (_cacheSync)
        {
            if (!_downloaded.TryAdd(cacheKey, path))
            {
                _downloaded[cacheKey] = path;
                return;
            }

            _downloadOrder.Enqueue(cacheKey);
            while (_downloadOrder.Count > MaxCachedDownloads)
                _downloaded.Remove(_downloadOrder.Dequeue());
        }
    }

    /// <summary>按地址哈希生成稳定的缓存文件名，尽量沿用原文件扩展名。</summary>
    private static string BuildFileName(NapCatPendingAttachment attachment, string? contentType)
    {
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(attachment.Url)))[..12];

        var extension = Path.GetExtension(attachment.FileName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(extension) && Uri.TryCreate(attachment.Url, UriKind.Absolute, out var uri))
            extension = Path.GetExtension(uri.AbsolutePath);

        if (string.IsNullOrWhiteSpace(extension) || extension.Length > 10)
        {
            extension = contentType switch
            {
                "image/png" => ".png",
                "image/jpeg" => ".jpg",
                "image/gif" => ".gif",
                "image/webp" => ".webp",
                _ => ".bin",
            };
        }

        return $"{attachment.Prefix}-{hash}{extension.ToLowerInvariant()}";
    }
}
