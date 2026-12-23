// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Microsoft.Extensions.AI;

namespace SoufflePet.Core.Agent;

/// <summary>
/// 一次请求可用的全部工具：本地内置 + 已启用插件 + 已连接 MCP 服务器。
/// 负责重名去重、固定排序（保住工具段的请求前缀缓存）与包上插件拦截器；
/// 插件或 MCP 失败不影响其余工具。
/// </summary>
public sealed class ToolsetBuilder(
    ChatTools chatTools,
    IMcpToolService mcp,
    IPluginService plugins)
{
    public async Task<IReadOnlyList<AITool>> GetToolsAsync(CancellationToken cancellationToken)
    {
        var local = chatTools.LocalTools;
        var pluginTools = await plugins.GetToolsAsync(chatTools.LocalToolNames, cancellationToken)
            .ConfigureAwait(false);
        var mcpTools = await mcp.GetToolsAsync(cancellationToken).ConfigureAwait(false);

        var tools = new List<AITool>(local.Count + pluginTools.Count + mcpTools.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tool in local.Concat(pluginTools).Concat(mcpTools))
        {
            if (seen.Add(tool.Name)) tools.Add(tool);
        }

        // tools 数组同样属于请求前缀的一部分：按名称固定排序，避免插件 / MCP 服务器的
        // 枚举顺序变化导致每轮 tools 段不同、服务端前缀缓存整段失效。
        tools.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        return ToolInterceptorPipeline.Wrap(tools, plugins.GetToolInterceptors());
    }
}
