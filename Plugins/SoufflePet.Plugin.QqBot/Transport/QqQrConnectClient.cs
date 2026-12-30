// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace SoufflePet.Plugins.QqBot.Transport;

/// <summary>QQ 机器人扫码绑定任务状态。</summary>
internal enum QqQrBindStatus
{
    None = 0,
    Pending = 1,
    Completed = 2,
    Expired = 3,
}

/// <summary>一次扫码绑定任务：task_id 与本地生成的 AES-256-GCM 密钥（base64）。</summary>
internal sealed record QqQrBindTask(string TaskId, string Key);

/// <summary>扫码轮询结果。</summary>
internal sealed record QqQrBindResult(
    QqQrBindStatus Status,
    string? AppId,
    string? EncryptedSecret,
    string? UserOpenId);

/// <summary>
/// QQ 官方机器人扫码连接协议：创建绑定任务 → 展示二维码 → 轮询结果 → 解密机器人凭据。
/// 协议与官方 @tencent-connect/qqbot-connector 保持一致。
/// </summary>
internal sealed class QqQrConnectClient
{
    public const string DefaultBaseUrl = "https://q.qq.com";

    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly string _baseUrl;

    public QqQrConnectClient(HttpClient http, ILogger logger, string? baseUrl = null)
    {
        _http = http;
        _logger = logger;
        _baseUrl = (string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl).TrimEnd('/');
    }

    /// <summary>创建绑定任务：生成一次性密钥并请求 task_id。</summary>
    public async Task<QqQrBindTask> CreateBindTaskAsync(CancellationToken cancellationToken)
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var root = await PostAsync(
                "/lite/create_bind_task",
                new Dictionary<string, object?> { ["key"] = key },
                "创建扫码任务",
                cancellationToken)
            .ConfigureAwait(false);

        var taskId = root.TryGetProperty("data", out var data)
            ? QqJson.GetString(data, "task_id")
            : null;
        if (string.IsNullOrWhiteSpace(taskId))
            throw new InvalidOperationException($"QQ 机器人扫码创建任务缺少 task_id：{Truncate(root.GetRawText())}");

        _logger.LogDebug("QQ 机器人扫码任务已创建：{TaskId}", taskId);
        return new QqQrBindTask(taskId, key);
    }

    /// <summary>手机 QQ 扫码确认页地址。</summary>
    public string BuildConnectUrl(string taskId, string source = "")
        => $"{_baseUrl}/qqbot/openclaw/connect.html"
           + $"?task_id={Uri.EscapeDataString(taskId)}"
           + $"&source={Uri.EscapeDataString(source)}&_wv=2";

    /// <summary>轮询绑定结果。</summary>
    public async Task<QqQrBindResult> PollBindResultAsync(string taskId, CancellationToken cancellationToken)
    {
        var root = await PostAsync(
                "/lite/poll_bind_result",
                new Dictionary<string, object?> { ["task_id"] = taskId },
                "查询扫码结果",
                cancellationToken)
            .ConfigureAwait(false);

        var data = root.TryGetProperty("data", out var value) ? value : default;
        var status = QqJson.GetInt(data, "status") ?? (int)QqQrBindStatus.None;
        return new QqQrBindResult(
            status switch
            {
                1 => QqQrBindStatus.Pending,
                2 => QqQrBindStatus.Completed,
                3 => QqQrBindStatus.Expired,
                _ => QqQrBindStatus.None,
            },
            QqJson.GetString(data, "bot_appid"),
            QqJson.GetString(data, "bot_encrypt_secret"),
            QqJson.GetString(data, "user_openid"));
    }

    /// <summary>
    /// 解密扫码返回的机器人 Secret：密文为 base64([12 字节 nonce][密文][16 字节 GCM tag])，
    /// 密钥为创建任务时本地生成的 32 字节 base64 密钥。
    /// </summary>
    public static string DecryptSecret(string encryptedSecret, string key)
    {
        var keyBytes = Convert.FromBase64String(key);
        if (keyBytes.Length != 32)
            throw new InvalidOperationException("QQ 机器人扫码密钥长度无效");

        var blob = Convert.FromBase64String(encryptedSecret);
        if (blob.Length < 12 + 16)
            throw new InvalidOperationException("QQ 机器人扫码返回的加密 Secret 长度无效");

        var nonce = blob.AsSpan(0, 12);
        var tag = blob.AsSpan(blob.Length - 16, 16);
        var cipher = blob.AsSpan(12, blob.Length - 12 - 16);
        var plain = new byte[cipher.Length];

        using var aes = new AesGcm(keyBytes, 16);
        aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }

    private async Task<JsonElement> PostAsync(
        string path,
        Dictionary<string, object?> payload,
        string action,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + path)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"QQ 机器人{action}失败（HTTP {(int)response.StatusCode}）：{Truncate(body)}");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"QQ 机器人{action}返回非 JSON：{Truncate(body)}");
        }

        using (document)
        {
            var root = document.RootElement;
            var retcode = QqJson.GetInt(root, "retcode") ?? 0;
            if (retcode != 0)
            {
                var message = QqJson.GetString(root, "msg") ?? Truncate(body);
                throw new InvalidOperationException($"QQ 机器人{action}失败（retcode={retcode}）：{message}");
            }

            return root.Clone();
        }
    }

    private static string Truncate(string text)
        => text.Length <= 300 ? text : text[..300] + "…";
}
