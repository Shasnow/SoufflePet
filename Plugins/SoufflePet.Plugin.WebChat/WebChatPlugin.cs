// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;

using SoufflePet.Plugins.WebChat.Transport;
using SoufflePet.Plugins.WebChat.History;
namespace SoufflePet.Plugins.WebChat;

/// <summary>
/// 浏览器聊天页插件：在本地起一个极简 HTTP 服务，网页里输入的文本作为平台消息唤醒桌宠，
/// 桌宠通过 <c>send_platform_message</c> 发出的回复由 <see cref="SendMessageAsync" /> 写回网页。
/// 留空 accessToken 时只监听 127.0.0.1；填写令牌后监听 0.0.0.0 供局域网访问。
/// </summary>
public sealed class WebChatPlugin : PluginBase, IMessagePlatform
{
    internal const string ConversationId = "web:main";
    internal const string ConversationName = "浏览器聊天";

    private WebChatHistory? _history;
    private WebChatServer? _server;
    private string _senderName = "浏览器用户";
    private bool _allowCommands;

    /// <summary>平台 id，供工具里的 platform 参数使用。</summary>
    public string Id => "web-chat";

    /// <summary>告诉模型这条消息来自网页聊天页；回复规则由宿主统一注入。</summary>
    public string? PlatformPrompt => "用户正在浏览器的网页聊天页里与你对话，你的回复会显示在网页上。";

    public event EventHandler<PlatformIncomingMessage>? OnMentioned;

    /// <summary>网页访问本身已由令牌保护，启用后在网页里也可以执行平台命令。</summary>
    public bool AllowsPlatformCommands(string? senderId) => _allowCommands;

    protected override Task OnInitializedAsync(CancellationToken cancellationToken)
    {
        var port = ReadInt(Context.Configuration, "port", 18766);
        if (port is < 1 or > 65535)
        {
            Context.Logger.LogWarning("web-chat 端口 {Port} 无效，改用 18766", port);
            port = 18766;
        }

        var accessToken = ReadString(Context.Configuration, "accessToken", string.Empty);
        _senderName = ReadString(Context.Configuration, "senderName", "浏览器用户");
        _allowCommands = ReadBool(Context.Configuration, "allowCommands", false);

        string? historyPath = null;
        try
        {
            var dataDirectory = Path.Combine(Context.DataDirectory, "web-chat");
            Directory.CreateDirectory(dataDirectory);
            historyPath = Path.Combine(dataDirectory, "history.jsonl");
        }
        catch (Exception ex)
        {
            Context.Logger.LogWarning(ex, "创建 web-chat 数据目录失败，本次不落盘历史");
        }

        _history = new WebChatHistory(historyPath, Context.Logger);

        var bindAddress = accessToken.Length > 0 ? IPAddress.Any : IPAddress.Loopback;
        _server = new WebChatServer(
            port,
            bindAddress,
            accessToken,
            LoadPage(),
            _history,
            OnBrowserMessage,
            Context.Logger);

        try
        {
            _server.Start();
        }
        catch (SocketException ex)
        {
            Context.Logger.LogError(ex, "web-chat 无法监听 {Address}:{Port}", bindAddress, port);
            _server = null;
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            Context.Logger.LogError(ex, "web-chat 启动失败");
            _server = null;
            return Task.CompletedTask;
        }

        if (accessToken.Length == 0)
        {
            Context.Logger.LogInformation("web-chat 已启动（仅本机）：http://127.0.0.1:{Port}/", port);
        }
        else
        {
            Context.Logger.LogInformation("web-chat 已启动（局域网，需令牌）：http://<本机IPv4>:{Port}/", port);
            foreach (var address in GetLanAddresses())
                Context.Logger.LogInformation("web-chat 访问地址：http://{Address}:{Port}/", address, port);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PlatformConversation>> GetConversationsAsync()
        => Task.FromResult<IReadOnlyList<PlatformConversation>>(
            [new PlatformConversation(ConversationId, ConversationName)]);

    /// <summary>读取网页聊天最近的消息，供 get_platform_messages 使用。</summary>
    public Task<string> GetMessagesAsync(string conversationId, int limit = 20)
    {
        if (_history is null) return Task.FromResult(string.Empty);

        var messages = _history.GetRecent(Math.Clamp(limit, 1, 200));
        var text = string.Join('\n', messages.Select(message =>
            $"{(message.Role == WebChatHistory.AssistantRole ? "桌宠" : "用户")}：{message.Text}"));
        return Task.FromResult(text);
    }

    /// <summary>桌宠通过 send_platform_message 回复网页会话。</summary>
    public Task SendMessageAsync(string conversationId, string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
            _history?.Add(WebChatHistory.AssistantRole, message);
        return Task.CompletedTask;
    }

    /// <summary>网页端不下载附件，只显示一条附件提示。</summary>
    public Task SendAttachmentAsync(string conversationId, PlatformAttachment attachment)
    {
        var name = string.IsNullOrWhiteSpace(attachment.DisplayName)
            ? Path.GetFileName(attachment.FilePath)
            : attachment.DisplayName;
        _history?.Add(WebChatHistory.AssistantRole, $"[附件] {name}");
        return Task.CompletedTask;
    }

    public override async Task ShutdownAsync(CancellationToken cancellationToken)
    {
        if (_server is null) return;

        await _server.DisposeAsync().ConfigureAwait(false);
        _server = null;
    }

    /// <summary>网页发来一条消息：记录后交给宿主唤醒桌宠。</summary>
    private void OnBrowserMessage(string text)
    {
        var handler = OnMentioned;
        if (handler is null) return;

        try
        {
            handler(this, new PlatformIncomingMessage(
                Id,
                text,
                _senderName,
                Guid.NewGuid().ToString("N"),
                null,
                "browser",
                ConversationId,
                MentionsSelf: true,
                Quote: null,
                ConversationName: ConversationName));
        }
        catch (Exception ex)
        {
            Context.Logger.LogWarning(ex, "向宿主转发网页消息失败");
        }
    }

    private static string LoadPage()
    {
        var assembly = typeof(WebChatPlugin).Assembly;
        using var stream = assembly.GetManifestResourceStream("SoufflePet.Plugins.WebChat.Web.index.html");
        if (stream is null)
            return "<!doctype html><meta charset=\"utf-8\"><title>web-chat</title><h1>web-chat 页面资源缺失</h1>";

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static IEnumerable<string> GetLanAddresses()
    {
        try
        {
            return Dns.GetHostAddresses(Dns.GetHostName())
                .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
                .Select(address => address.ToString())
                .Distinct()
                .ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static int ReadInt(JsonElement? config, string key, int fallback)
    {
        if (config is { ValueKind: JsonValueKind.Object } root
            && root.TryGetProperty(key, out var value)
            && value.TryGetInt32(out var number))
            return number;

        return fallback;
    }

    private static string ReadString(JsonElement? config, string key, string fallback)
    {
        if (config is { ValueKind: JsonValueKind.Object } root
            && root.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }

        return fallback;
    }

    private static bool ReadBool(JsonElement? config, string key, bool fallback)
    {
        if (config is { ValueKind: JsonValueKind.Object } root
            && root.TryGetProperty(key, out var value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return value.GetBoolean();

        return fallback;
    }
}
