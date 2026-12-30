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

/// <summary>附件下载：上限、超时与缓存命名由 SDK 统一实现。</summary>
public sealed partial class QqBotPlugin
{
    /// <summary>附件缓存保留天数；启动时清理超过这个天数的文件。</summary>
    private const int AttachmentRetentionDays = 7;

    private readonly Lock _attachmentSync = new();

    /// <summary>
    /// 下载单个附件到缓存目录，成功返回本地绝对路径，失败或超限返回 null。
    /// 本次运行期间下载过的同一地址直接复用缓存路径，避免重复下载。
    /// </summary>
    private async Task<string?> DownloadAttachmentAsync(
        string url,
        string? fileName,
        string? contentType)
    {
        lock (_attachmentSync)
        {
            // 缓存文件被人为清理时视为未下载，重新拉取一次
            if (_downloadedAttachments.TryGetValue(url, out var cached) && File.Exists(cached))
                return cached;
        }

        var path = await PluginAttachmentDownloader.DownloadAsync(
                _http,
                Context.Logger,
                _attachmentCacheDir,
                url,
                fileName,
                contentType,
                "qq",
                "QQ 附件",
                _cts.Token)
            .ConfigureAwait(false);

        if (path is null) return null;

        lock (_attachmentSync)
        {
            if (_downloadedAttachments.TryAdd(url, path))
            {
                _downloadedAttachmentOrder.Enqueue(url);
                while (_downloadedAttachmentOrder.Count > MaxCachedAttachments)
                    _downloadedAttachments.Remove(_downloadedAttachmentOrder.Dequeue());
            }
            else
            {
                _downloadedAttachments[url] = path;
            }
        }

        return path;
    }

    /// <summary>清理缓存目录里超过保留期的附件；启动时后台调用。</summary>
    private void CleanupExpiredAttachments()
    {
        try
        {
            if (!Directory.Exists(_attachmentCacheDir))
            {
                Context.Logger.LogInformation("QQ 附件缓存目录不存在，跳过清理：{Dir}", _attachmentCacheDir);
                return;
            }

            var cutoff = DateTime.UtcNow.AddDays(-AttachmentRetentionDays);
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
                    Context.Logger.LogDebug(ex, "清理过期 QQ 附件失败：{Path}", path);
                }
            }

            Context.Logger.LogInformation(
                "QQ 附件缓存清理完成：扫描 {Scanned} 个文件，删除 {Removed} 个超过 {Days} 天的附件（目录 {Dir}）",
                scanned,
                removed,
                AttachmentRetentionDays,
                _attachmentCacheDir);
        }
        catch (Exception ex)
        {
            Context.Logger.LogWarning(ex, "清理 QQ 附件缓存失败");
        }
    }
}
