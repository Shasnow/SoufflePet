// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Authentication;
using Serilog;
using SoufflePet.Core.Infrastructure;

namespace SoufflePet.Core.Services.Mcp;

/// <summary>
/// MCP OAuth token 的落盘缓存：写到 <c>~/.souffle/mcp-oauth/&lt;服务器&gt;.json</c>，
/// 进程重启后可复用 access token，并在过期时用 refresh token 自动刷新。
/// <para>文件里含 refresh token，等同凭据，不要提交或分享。</para>
/// </summary>
internal sealed class McpOAuthTokenCache : ITokenCache
{
    private static readonly ILogger Logger = Log.ForContext<McpOAuthTokenCache>();

    private readonly object _gate = new();
    private readonly string _path;

    public McpOAuthTokenCache(string serverName)
    {
        _path = Path.Combine(SoufflePaths.LiteralHome, "mcp-oauth", ToFileName(serverName));
    }

    /// <summary>token 文件的完整路径（诊断用）。</summary>
    public string FilePath => _path;

    public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
    {
        // 框架可能并发调用（请求热路径），用锁保证文件读写一致
        lock (_gate)
        {
            if (!File.Exists(_path)) return ValueTask.FromResult<TokenContainer?>(null);

            try
            {
                var text = File.ReadAllText(_path);
                var token = JsonSerializer.Deserialize(text, McpOAuthJsonContext.Default.TokenContainer);
                return ValueTask.FromResult(token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Logger.Warning(ex, "read MCP OAuth token failed path={Path}", _path);
                return ValueTask.FromResult<TokenContainer?>(null);
            }
        }
    }

    public ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            try
            {
                if (tokens is null || string.IsNullOrEmpty(tokens.AccessToken))
                {
                    if (File.Exists(_path)) File.Delete(_path);
                    return ValueTask.CompletedTask;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var temp = _path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(tokens, McpOAuthJsonContext.Default.TokenContainer));
                File.Move(temp, _path, overwrite: true);
                Logger.Debug("MCP OAuth token stored path={Path}", _path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 写盘失败不影响当前进程内的授权，下次启动重新授权即可
                Logger.Warning(ex, "store MCP OAuth token failed path={Path}", _path);
            }

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>服务器名 → 安全的文件名；附带名字哈希，避免净化后重名撞文件。</summary>
    internal static string ToFileName(string serverName)
    {
        var sb = new StringBuilder(serverName.Length);
        foreach (var c in serverName.Trim())
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_');

        var safe = sb.ToString().Trim('_');
        if (safe.Length == 0) safe = "server";

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serverName)))[..8].ToLowerInvariant();
        return $"{safe}-{hash}.json";
    }
}

/// <summary><see cref="TokenContainer" /> 的源生成序列化元数据，避免依赖运行时反射。</summary>
[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TokenContainer))]
internal sealed partial class McpOAuthJsonContext : JsonSerializerContext;
