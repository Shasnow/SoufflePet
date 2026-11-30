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

/// <summary>附件下载与本地文件名生成。</summary>
public sealed partial class QqBotPlugin
{
    /// <summary>下载单个附件到缓存目录，成功返回本地绝对路径，失败或超限返回 null。</summary>
    private async Task<string?> DownloadAttachmentAsync(
        string url,
        string? fileName,
        string? contentType)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeout.CancelAfter(AttachmentDownloadTimeout);

            using var response = await _http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                Context.Logger.LogWarning(
                    "下载 QQ 附件失败：{Url} 返回 {Status}",
                    url,
                    (int)response.StatusCode);
                return null;
            }

            if (response.Content.Headers.ContentLength is > MaxAttachmentBytes)
            {
                Context.Logger.LogWarning("跳过 QQ 附件：{Url} 超过 {Limit} 字节", url, MaxAttachmentBytes);
                return null;
            }

            Directory.CreateDirectory(_attachmentCacheDir);
            var path = Path.Combine(
                _attachmentCacheDir,
                BuildAttachmentFileName(url, fileName, contentType));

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
                Context.Logger.LogWarning("跳过 QQ 附件：{Url} 超过 {Limit} 字节", url, MaxAttachmentBytes);
                return null;
            }

            Context.Logger.LogInformation("已保存 QQ 附件到 {Path}", path);
            return path;
        }
        catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
        {
            Context.Logger.LogWarning("下载 QQ 附件超时：{Url}", url);
            return null;
        }
        catch (Exception ex)
        {
            Context.Logger.LogWarning(ex, "下载 QQ 附件失败：{Url}", url);
            return null;
        }
    }

    /// <summary>按地址哈希生成稳定的缓存文件名，尽量沿用原文件扩展名。</summary>
    private static string BuildAttachmentFileName(string url, string? fileName, string? contentType)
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

        return $"qq-{hash}{extension.ToLowerInvariant()}";
    }

}
