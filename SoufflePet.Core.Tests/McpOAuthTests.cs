// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.IO;
using System.Text.Json;
using ModelContextProtocol.Authentication;

namespace SoufflePet.Core.Tests;

/// <summary>MCP OAuth 相关：mcp.json 的 auth/oauth 扩展键读写、token 文件名与序列化往返。</summary>
public sealed class McpOAuthTests
{
    private static string CreateTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "souffle-mcp-oauth-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void ConfigStore_ReadsOAuthExtensionKeys()
    {
        var dir = CreateTempDirectory();
        var file = Path.Combine(dir, "mcp.json");
        File.WriteAllText(file, """
            {
              "mcpServers": {
                "cloudflare": {
                  "type": "http",
                  "url": "https://mcp.cloudflare.com/mcp",
                  "auth": "oauth",
                  "oauth": { "clientId": "cid-123", "scopes": "user:read account:read" },
                  "unknownKey": 42
                }
              }
            }
            """);

        try
        {
            var store = new McpConfigStore(file);
            var server = Assert.Single(store.Load());

            Assert.Equal(McpTransportType.Http, server.Transport);
            Assert.Equal(McpAuthType.OAuth, server.Auth);
            Assert.Equal("cid-123", server.OAuthClientId);
            Assert.Equal("user:read account:read", server.OAuthScopes);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ConfigStore_WritesOAuthKeysAndKeepsUnknownOnes()
    {
        var dir = CreateTempDirectory();
        var file = Path.Combine(dir, "mcp.json");
        File.WriteAllText(file, """
            { "mcpServers": { "cloudflare": { "type": "http", "url": "https://mcp.cloudflare.com/mcp", "unknownKey": 42 } } }
            """);

        try
        {
            var store = new McpConfigStore(file);
            var server = Assert.Single(store.Load());
            server.Auth = McpAuthType.OAuth;
            server.OAuthClientId = "cid-123";
            server.OAuthScopes = "user:read";

            store.Save([server]);
            var text = File.ReadAllText(file);

            Assert.Contains("\"auth\": \"oauth\"", text);
            Assert.Contains("\"clientId\": \"cid-123\"", text);
            Assert.Contains("\"scopes\": \"user:read\"", text);
            Assert.Contains("\"unknownKey\"", text);

            // 再读一遍，字段保持不变
            var reloaded = Assert.Single(store.Load());
            Assert.Equal(McpAuthType.OAuth, reloaded.Auth);
            Assert.Equal("cid-123", reloaded.OAuthClientId);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ConfigStore_IgnoresOAuthOnStdioServer()
    {
        var dir = CreateTempDirectory();
        var file = Path.Combine(dir, "mcp.json");
        File.WriteAllText(file, """
            {
              "mcpServers": {
                "local": {
                  "type": "stdio",
                  "command": "npx",
                  "auth": "oauth",
                  "oauth": { "clientId": "cid-123" }
                }
              }
            }
            """);

        try
        {
            var store = new McpConfigStore(file);
            var server = Assert.Single(store.Load());

            Assert.Equal(McpTransportType.Stdio, server.Transport);
            Assert.Equal(McpAuthType.None, server.Auth);
            Assert.Equal(string.Empty, server.OAuthClientId);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OAuthCallback_BindsLoopbackPortAndReleases()
    {
        var callback = McpOAuthCallback.Create();
        try
        {
            Assert.True(callback.RedirectUri.IsLoopback);
            Assert.StartsWith("http://127.0.0.1:", callback.RedirectUri.AbsoluteUri);
        }
        finally
        {
            callback.Dispose();
        }
    }

    [Fact]
    public void ConfigStore_OmitsAuthForPlainHttpServer()
    {
        var dir = CreateTempDirectory();
        var file = Path.Combine(dir, "mcp.json");

        try
        {
            var store = new McpConfigStore(file);
            store.Save([new McpServerConfig { Name = "plain", Transport = McpTransportType.Http, Url = "https://example.com/mcp" }]);

            var text = File.ReadAllText(file);
            Assert.DoesNotContain("\"auth\"", text);
            Assert.DoesNotContain("\"oauth\"", text);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TokenFileName_IsStableAndSanitized()
    {
        var name = McpOAuthTokenCache.ToFileName("cloudflare");

        Assert.StartsWith("cloudflare-", name);
        Assert.EndsWith(".json", name);
        Assert.Equal(name, McpOAuthTokenCache.ToFileName("cloudflare"));
        Assert.NotEqual(name, McpOAuthTokenCache.ToFileName("cloud flare"));
        Assert.DoesNotContain('/', name);
        Assert.DoesNotContain(':', name);
    }

    [Fact]
    public void TokenContainer_RoundTripsThroughJson()
    {
        var token = new TokenContainer
        {
            TokenType = "Bearer",
            AccessToken = "access-abc",
            RefreshToken = "refresh-xyz",
            ExpiresIn = 3600,
            Scope = "user:read",
            ClientId = "cid-123",
            ObtainedAt = DateTimeOffset.UtcNow,
        };

        var json = JsonSerializer.Serialize(token, McpOAuthJsonContext.Default.TokenContainer);
        var restored = JsonSerializer.Deserialize(json, McpOAuthJsonContext.Default.TokenContainer);

        Assert.NotNull(restored);
        Assert.Equal(token.AccessToken, restored.AccessToken);
        Assert.Equal(token.RefreshToken, restored.RefreshToken);
        Assert.Equal(token.TokenType, restored.TokenType);
        Assert.Equal(token.ClientId, restored.ClientId);
    }
}
