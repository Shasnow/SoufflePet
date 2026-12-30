// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Plugins.QqBot.Transport;

/// <summary>QQ 官方机器人会话类型：群聊或单聊（C2C）。</summary>
internal enum QqConversationKind
{
    Group,
    Private,
}

/// <summary>会话目标：群聊用 group_openid，单聊用 user_openid。</summary>
internal readonly record struct QqConversationTarget(QqConversationKind Kind, string OpenId);

/// <summary>一条被动回复：消息 id 与同一消息下递增的序号。</summary>
internal sealed record QqPassiveReply(string MessageId, int Sequence);

/// <summary>群成员条目：openid、昵称、角色与是否机器人。</summary>
internal sealed record QqGroupMember(string MemberOpenId, string Username, string Role, bool Bot);

/// <summary>群成员列表的一页：成员与下一页游标（空串表示末页）。</summary>
internal sealed record QqGroupMemberPage(IReadOnlyList<QqGroupMember> Members, string NextCursor);

/// <summary>JSON 读取辅助，兼容 QQ 接口里字符串/数字混用的情况。</summary>
internal static class QqJson
{
    public static string? GetString(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    public static string? GetString(JsonElement element, string outer, string inner)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(outer, out var nested))
            return null;

        return GetString(nested, inner);
    }

    public static int? GetInt(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null,
        };
    }

    public static int? GetInt(JsonElement element, string outer, string inner)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(outer, out var nested))
            return null;

        return GetInt(nested, inner);
    }
}

/// <summary>
/// QQ 官方机器人 API 客户端：负责 OAuth access_token 的缓存与刷新，以及文本/富媒体消息的发送与文件上传。
/// </summary>
internal sealed class QqApiClient : IDisposable
{
    /// <summary>token 提前刷新的秒数，避免请求边界上刚好过期。</summary>
    private const int TokenRefreshAheadSeconds = 60;

    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly string _appId;
    private readonly string _clientSecret;
    private readonly string _apiBaseUrl;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);

    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public QqApiClient(string appId, string clientSecret, string apiBaseUrl, ILogger logger)
    {
        _appId = appId;
        _clientSecret = clientSecret;
        _apiBaseUrl = apiBaseUrl.TrimEnd('/');
        _logger = logger;
        _http = Ipv4HttpClient.Create();
    }

    /// <summary>返回可用的 access_token：缓存有效时直接复用，否则串行刷新。</summary>
    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (TryGetCachedToken(out var cached)) return cached;

        await _tokenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGetCachedToken(out cached)) return cached;
            return await FetchAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private bool TryGetCachedToken(out string token)
    {
        token = _accessToken ?? string.Empty;
        return token.Length > 0 && DateTimeOffset.UtcNow < _tokenExpiresAt;
    }

    private async Task<string> FetchAccessTokenAsync(CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["appId"] = _appId,
            ["clientSecret"] = _clientSecret,
        };

        var url = _apiBaseUrl + "/app/getAppAccessToken";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"QQ 获取 access_token 失败（HTTP {(int)response.StatusCode}）：{Truncate(body)}");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"QQ 获取 access_token 返回非 JSON：{Truncate(body)}");
        }

        using (document)
        {
            var root = document.RootElement;
            var code = QqJson.GetInt(root, "code");
            if (code is not null && code != 0)
            {
                var message = QqJson.GetString(root, "message")
                              ?? QqJson.GetString(root, "msg")
                              ?? Truncate(body);
                throw new InvalidOperationException($"QQ 获取 access_token 失败（code={code}）：{message}");
            }

            var token = QqJson.GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException($"QQ 获取 access_token 响应缺少 access_token：{Truncate(body)}");

            var expires = 7200;
            if (QqJson.GetInt(root, "expires_in") is { } number)
            {
                expires = number;
            }
            else if (int.TryParse(QqJson.GetString(root, "expires_in"), out var parsed))
            {
                expires = parsed;
            }

            _accessToken = token;
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(
                Math.Max(TokenRefreshAheadSeconds, expires - TokenRefreshAheadSeconds));

            _logger.LogInformation("QQ 机器人 access_token 已刷新，有效期 {Seconds} 秒", expires);
            return token;
        }
    }

    /// <summary>
    /// 发送一条文本消息；passive 为 null 时发送主动消息。
    /// markdown=true 时按 markdown 消息（msg_type=2）发送，群聊 @ 用户必须走 markdown；
    /// referenceMessageId 非空时附带 message_reference 引用。
    /// </summary>
    public async Task<string?> SendTextAsync(
        QqConversationTarget target,
        string content,
        QqPassiveReply? passive,
        CancellationToken cancellationToken,
        string? referenceMessageId = null,
        bool markdown = false)
    {
        var payload = new Dictionary<string, object?>
        {
            ["content"] = content,
            ["msg_type"] = markdown ? 2 : 0,
        };
        if (markdown)
        {
            payload["markdown"] = new Dictionary<string, object?> { ["content"] = content };
        }

        if (!string.IsNullOrWhiteSpace(referenceMessageId))
        {
            payload["message_reference"] = new Dictionary<string, object?>
            {
                ["message_id"] = referenceMessageId,
                ["ignore_get_message_error"] = true,
            };
        }

        AddPassive(payload, passive);

        var root = await PostForJsonAsync(
                BuildMessagesPath(target), payload, "发送消息", cancellationToken)
            .ConfigureAwait(false);
        return QqJson.GetString(root, "id");
    }

    /// <summary>发送已上传的富媒体消息（msg_type=7），返回消息 id。</summary>
    public async Task<string?> SendMediaAsync(
        QqConversationTarget target,
        string fileInfo,
        QqPassiveReply? passive,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["msg_type"] = 7,
            ["media"] = new Dictionary<string, object?> { ["file_info"] = fileInfo },
        };
        AddPassive(payload, passive);

        var root = await PostForJsonAsync(
                BuildMessagesPath(target), payload, "发送富媒体消息", cancellationToken)
            .ConfigureAwait(false);
        return QqJson.GetString(root, "id");
    }

    /// <summary>撤回机器人自己发送的消息（发送超过 2 分钟不可撤回）。</summary>
    public async Task RecallAsync(
        QqConversationTarget target,
        string messageId,
        CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        var path = BuildMessagesPath(target) + "/" + Uri.EscapeDataString(messageId);

        using var request = new HttpRequestMessage(HttpMethod.Delete, _apiBaseUrl + path);
        request.Headers.TryAddWithoutValidation("Authorization", $"QQBot {token}");

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"QQ 撤回消息失败（HTTP {(int)response.StatusCode}）：{Truncate(body)}");

        if (string.IsNullOrWhiteSpace(body)) return;

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var code = QqJson.GetInt(root, "code") ?? QqJson.GetInt(root, "err_code");
            if (code is not null && code != 0)
            {
                var message = QqJson.GetString(root, "message")
                              ?? QqJson.GetString(root, "msg")
                              ?? Truncate(body);
                throw new InvalidOperationException($"QQ 撤回消息失败（code={code}）：{message}");
            }
        }
        catch (JsonException)
        {
            // 非 JSON 成功响应按成功处理
        }
    }

    /// <summary>上传本地图片或文件，返回可用于 media 的 file_info。</summary>
    public async Task<string> UploadAsync(
        QqConversationTarget target,
        string filePath,
        int fileType,
        CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
        var payload = new Dictionary<string, object?>
        {
            ["file_type"] = fileType,
            ["file_data"] = Convert.ToBase64String(bytes),
            ["file_name"] = Path.GetFileName(filePath),
            ["srv_send_msg"] = false,
        };

        var root = await PostForJsonAsync(
                BuildFilesPath(target), payload, "上传文件", cancellationToken)
            .ConfigureAwait(false);

        var fileInfo = QqJson.GetString(root, "file_info");
        if (string.IsNullOrWhiteSpace(fileInfo))
            throw new InvalidOperationException($"QQ 上传文件响应缺少 file_info：{Truncate(root.GetRawText())}");

        return fileInfo;
    }

    /// <summary>获取群成员列表的一页；每次最多返回 30 条，用 next_cursor 翻页。</summary>
    public async Task<QqGroupMemberPage> GetGroupMembersAsync(
        string groupOpenId,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var path = $"/v2/groups/{Uri.EscapeDataString(groupOpenId)}/members";
        if (!string.IsNullOrWhiteSpace(cursor))
            path += "?cursor=" + Uri.EscapeDataString(cursor);

        var root = await GetForJsonAsync(path, "获取群成员列表", cancellationToken).ConfigureAwait(false);
        var members = new List<QqGroupMember>();
        if (root.TryGetProperty("members", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var openId = QqJson.GetString(item, "member_openid")?.Trim();
                if (string.IsNullOrEmpty(openId)) continue;

                var bot = item.TryGetProperty("bot", out var flag) && flag.ValueKind == JsonValueKind.True;
                members.Add(new QqGroupMember(
                    openId,
                    QqJson.GetString(item, "username")?.Trim() ?? string.Empty,
                    QqJson.GetString(item, "member_role")?.Trim() ?? string.Empty,
                    bot));
            }
        }

        return new QqGroupMemberPage(
            members,
            QqJson.GetString(root, "next_cursor")?.Trim() ?? string.Empty);
    }

    /// <summary>
    /// 设置群成员禁言：durationSeconds 为 0 或负数表示解除禁言；
    /// 返回实际生效的秒数（正数已限制在 30 天内）。
    /// </summary>
    public async Task<int> SetMemberMuteAsync(
        string groupOpenId,
        string memberOpenId,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        const int maxBanSeconds = 30 * 24 * 60 * 60;
        var seconds = durationSeconds <= 0 ? 0 : Math.Clamp(durationSeconds, 1, maxBanSeconds);
        var entry = new Dictionary<string, object?>
        {
            ["op"] = seconds == 0 ? "del" : "add",
            ["member_openid"] = memberOpenId,
        };
        if (seconds > 0)
        {
            entry["mute_expire_at"] = DateTimeOffset.Now
                .AddSeconds(seconds)
                .ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        }

        var payload = new Dictionary<string, object?>
        {
            ["members"] = new[] { entry },
        };
        await PostForJsonAsync(
                $"/v2/groups/{Uri.EscapeDataString(groupOpenId)}/restrict_chat_setting",
                payload,
                seconds == 0 ? "解除群成员禁言" : "设置群成员禁言",
                cancellationToken)
            .ConfigureAwait(false);
        return seconds;
    }

    /// <summary>批量移除群成员（单次最多 20 个 openid）。</summary>
    public async Task RemoveGroupMembersAsync(
        string groupOpenId,
        IReadOnlyList<string> memberOpenIds,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["member_openids"] = memberOpenIds,
        };
        var root = await PostForJsonAsync(
                $"/v2/groups/{Uri.EscapeDataString(groupOpenId)}/batch_remove_members",
                payload,
                "移除群成员",
                cancellationToken)
            .ConfigureAwait(false);

        var result = QqJson.GetString(root, "remove_members_result");
        if (!string.IsNullOrWhiteSpace(result)
            && !string.Equals(result, "success", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"QQ 移除群成员失败：{result}");
        }
    }

    /// <summary>审批入群申请：approve=true 同意，否则按 rejectReason 拒绝。</summary>
    public Task ApproveJoinRequestAsync(
        string groupOpenId,
        string memberOpenId,
        string? joinRequestId,
        bool approve,
        string? rejectReason,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["op"] = approve ? "approve" : "decline",
        };
        if (!string.IsNullOrWhiteSpace(joinRequestId))
            payload["join_request_id"] = joinRequestId;
        if (!approve && !string.IsNullOrWhiteSpace(rejectReason))
            payload["reject_reason"] = rejectReason;

        var path = $"/v2/groups/{Uri.EscapeDataString(groupOpenId)}/approval_join_request/"
                   + Uri.EscapeDataString(memberOpenId);
        return PostForJsonAsync(
            path,
            payload,
            approve ? "同意入群申请" : "拒绝入群申请",
            cancellationToken);
    }

    private static void AddPassive(Dictionary<string, object?> payload, QqPassiveReply? passive)
    {
        if (passive is null) return;
        payload["msg_id"] = passive.MessageId;
        payload["msg_seq"] = passive.Sequence;
    }

    private static string BuildMessagesPath(QqConversationTarget target)
        => target.Kind == QqConversationKind.Group
            ? $"/v2/groups/{Uri.EscapeDataString(target.OpenId)}/messages"
            : $"/v2/users/{Uri.EscapeDataString(target.OpenId)}/messages";

    private static string BuildFilesPath(QqConversationTarget target)
        => target.Kind == QqConversationKind.Group
            ? $"/v2/groups/{Uri.EscapeDataString(target.OpenId)}/files"
            : $"/v2/users/{Uri.EscapeDataString(target.OpenId)}/files";

    private Task<JsonElement> PostForJsonAsync(
        string path,
        Dictionary<string, object?> payload,
        string action,
        CancellationToken cancellationToken)
        => SendForJsonAsync(HttpMethod.Post, path, payload, action, cancellationToken);

    private Task<JsonElement> GetForJsonAsync(
        string path,
        string action,
        CancellationToken cancellationToken)
        => SendForJsonAsync(HttpMethod.Get, path, null, action, cancellationToken);

    private async Task<JsonElement> SendForJsonAsync(
        HttpMethod method,
        string path,
        Dictionary<string, object?>? payload,
        string action,
        CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);

        using var request = new HttpRequestMessage(method, _apiBaseUrl + path);
        if (payload is not null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        }

        request.Headers.TryAddWithoutValidation("Authorization", $"QQBot {token}");

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"QQ {action}失败（HTTP {(int)response.StatusCode}）：{Truncate(body)}");

        JsonDocument? document = null;
        try
        {
            try
            {
                document = JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                // 下面统一按非 JSON 处理
            }

            if (document is null)
                throw new InvalidOperationException($"QQ {action}返回非 JSON：{Truncate(body)}");

            var root = document.RootElement;
            var code = QqJson.GetInt(root, "code") ?? QqJson.GetInt(root, "err_code");
            if (code is not null && code != 0)
            {
                var message = QqJson.GetString(root, "message")
                              ?? QqJson.GetString(root, "msg")
                              ?? Truncate(body);
                throw new InvalidOperationException($"QQ {action}失败（code={code}）：{message}");
            }

            return root.Clone();
        }
        finally
        {
            document?.Dispose();
        }
    }

    private static string Truncate(string text)
        => text.Length <= 300 ? text : text[..300] + "…";

    public void Dispose()
    {
        _http.Dispose();
        _tokenGate.Dispose();
    }
}
