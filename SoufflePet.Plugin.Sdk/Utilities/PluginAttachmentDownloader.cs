// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace SoufflePet.Plugin.Sdk;

/// <summary>
/// 消息附件下载：两个 QQ 平台插件原本各写一份「限长 + 上限 + 缓存命名」的下载循环，
/// 这里收敛成同一份实现。缓存去重、占位符替换等平台差异仍留在各自插件。
/// </summary>
public static class PluginAttachmentDownloader
{
    /// <summary>单个附件允许下载的最大字节数。</summary>
    public const long MaxBytes = 20 * 1024 * 1024;

    /// <summary>单个附件的下载超时。</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 下载到缓存目录，成功返回本地绝对路径，失败或超限返回 null。
    /// contentType 是调用方已知的类型提示，取不到时回退响应头；label 只用于日志。
    /// </summary>
    public static async Task<string?> DownloadAsync(
        HttpClient http,
        ILogger logger,
        string cacheDirectory,
        string url,
        string? fileName,
        string? contentType,
        string prefix,
        string label,
        CancellationToken shutdownToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            timeout.CancelAfter(Timeout);

            using var response = await http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "下载{Label}失败：{Url} 返回 {Status}",
                    label,
                    url,
                    (int)response.StatusCode);
                return null;
            }

            if (response.Content.Headers.ContentLength is > MaxBytes)
            {
                logger.LogWarning("跳过{Label}：{Url} 超过 {Limit} 字节", label, url, MaxBytes);
                return null;
            }

            Directory.CreateDirectory(cacheDirectory);
            var path = Path.Combine(
                cacheDirectory,
                BuildFileName(
                    url,
                    fileName,
                    contentType ?? response.Content.Headers.ContentType?.MediaType,
                    prefix));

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
                    if (total > MaxBytes)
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
                logger.LogWarning("跳过{Label}：{Url} 超过 {Limit} 字节", label, url, MaxBytes);
                return null;
            }

            logger.LogInformation("已保存{Label}到 {Path}", label, path);
            return path;
        }
        catch (OperationCanceledException) when (!shutdownToken.IsCancellationRequested)
        {
            logger.LogWarning("下载{Label}超时：{Url}", label, url);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "下载{Label}失败：{Url}", label, url);
            return null;
        }
    }

    /// <summary>按地址哈希生成稳定的缓存文件名，尽量沿用原文件扩展名。</summary>
    public static string BuildFileName(string url, string? fileName, string? contentType, string prefix)
    {
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..12];

        var extension = Path.GetExtension(fileName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(extension) && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            extension = Path.GetExtension(uri.AbsolutePath);

        if (string.IsNullOrWhiteSpace(extension) || extension.Length > 10)
        {
            extension = contentType?.ToLowerInvariant() switch
            {
                "image/png" => ".png",
                "image/jpeg" => ".jpg",
                "image/gif" => ".gif",
                "image/webp" => ".webp",
                _ => ".bin",
            };
        }

        return $"{prefix}-{hash}{extension.ToLowerInvariant()}";
    }
}
