// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Collections.Generic;
using System.ComponentModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SoufflePet.Core.Models;

/// <summary>MCP 服务器的传输方式（JSON 中以字符串读写）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum McpTransportType
{
    /// <summary>本地子进程，通过标准输入输出通信。</summary>
    Stdio,

    /// <summary>远程服务，通过 Streamable HTTP / SSE 通信。</summary>
    Http,
}

/// <summary>HTTP 服务器的认证方式（JSON 中以字符串读写）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum McpAuthType
{
    /// <summary>不加认证，或只用 <see cref="McpServerConfig.Headers" /> 里的静态请求头（如 Bearer API Token）。</summary>
    None,

    /// <summary>OAuth 2.1 授权码 + PKCE。首次连接时打开浏览器授权，token 落盘后自动复用与刷新。</summary>
    OAuth,
}

/// <summary>
/// 一个 MCP 服务器的配置。配置单独存放在家目录的 <c>.souffle/mcp.json</c>（见 IMcpConfigStore），
/// 启用的服务器会在首次对话时连接，其工具以「服务器名__工具名」暴露给模型。
/// </summary>
public partial class McpServerConfig : ObservableObject
{
    [ObservableProperty]
    [Description("服务器名称（工具名以此为前缀，建议用英文，如 files）")]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    [Description("是否启用（修改后下一次对话生效）")]
    public partial bool Enabled { get; set; } = true;

    [ObservableProperty]
    [Description("传输方式：Stdio（本地子进程）或 Http（远程服务）")]
    public partial McpTransportType Transport { get; set; } = McpTransportType.Stdio;

    [ObservableProperty]
    [Description("Stdio：启动命令，例如 npx、python 或可执行文件路径")]
    public partial string Command { get; set; } = string.Empty;

    [ObservableProperty]
    [Description("Stdio：命令参数，例如 [\"-y\", \"@modelcontextprotocol/server-filesystem\", \"D:\\\\\"]")]
    public partial List<string> Arguments { get; set; } = [];

    [ObservableProperty]
    [Description("Stdio：子进程工作目录，留空表示应用目录")]
    public partial string WorkingDirectory { get; set; } = string.Empty;

    [ObservableProperty]
    [Description("Stdio：追加的环境变量，例如 {\"API_KEY\": \"...\"}")]
    public partial Dictionary<string, string> Environment { get; set; } = [];

    [ObservableProperty]
    [Description("Http：服务地址，例如 http://localhost:3000/mcp")]
    public partial string Url { get; set; } = string.Empty;

    [ObservableProperty]
    [Description("Http：附加请求头，例如 {\"Authorization\": \"Bearer ...\"}")]
    public partial Dictionary<string, string> Headers { get; set; } = [];

    [ObservableProperty]
    [Description("Http：认证方式。None=静态请求头或无认证；OAuth=授权码 + PKCE，首次连接浏览器授权，token 自动复用刷新")]
    public partial McpAuthType Auth { get; set; } = McpAuthType.None;

    [ObservableProperty]
    [Description("Http + OAuth：客户端 id，留空则由服务端动态注册")]
    public partial string OAuthClientId { get; set; } = string.Empty;

    [ObservableProperty]
    [Description("Http + OAuth：申请的 scope，空格分隔，例如 user:read account:read；留空则按服务端下发的 scope")]
    public partial string OAuthScopes { get; set; } = string.Empty;

    [ObservableProperty]
    [Description("连接与列出工具的超时时间（秒）")]
    public partial int TimeoutSeconds { get; set; } = 30;
}
