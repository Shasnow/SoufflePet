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
    /// <summary>下载单个附件到缓存目录，成功返回本地绝对路径，失败或超限返回 null。</summary>
    private Task<string?> DownloadAttachmentAsync(
        string url,
        string? fileName,
        string? contentType)
        => PluginAttachmentDownloader.DownloadAsync(
            _http,
            Context.Logger,
            _attachmentCacheDir,
            url,
            fileName,
            contentType,
            "qq",
            "QQ 附件",
            _cts.Token);
}
