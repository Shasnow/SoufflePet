// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace SoufflePet.Plugin.Sdk;

/// <summary>一次即将执行的工具调用：工具名、模型传入的参数，以及所在会话/调用上下文。</summary>
/// <param name="ToolName">实际暴露给模型的工具名（插件工具重名时可能带 <c>插件id__</c> 前缀）。</param>
/// <param name="Arguments">模型传入的工具参数。</param>
/// <param name="SessionId">发起调用的会话 id；非对话轮次内调用时为 null。</param>
/// <param name="CallId">模型为本次工具调用分配的 id；非对话轮次内调用时为 null。</param>
public sealed record ToolCallInfo(
    string ToolName,
    AIFunctionArguments Arguments,
    string? SessionId = null,
    string? CallId = null);

/// <summary>
/// 通用工具调用拦截器：插件实现本接口后，宿主会把所有暴露给模型的工具（本地、插件与 MCP 工具）
/// 经过拦截器管道执行。拦截器可以放行、等待用户操作，或直接返回工具结果而不调用 <paramref name="next" />。
/// </summary>
public interface IToolInterceptor
{
    /// <summary>
    /// 拦截器执行顺序：数值越小越先执行，相同值按插件发现顺序。
    /// 需要先于其它拦截器做拒绝判断的拦截器（如计划模式的只读拦截）可返回负数。
    /// </summary>
    int Order => 0;

    /// <summary>
    /// 执行一次工具调用。<see cref="InvokeAsync" /> 可以调用 <paramref name="next" /> 继续执行后续拦截器与实际工具；
    /// 不调用 <paramref name="next" /> 时返回的内容将直接作为工具结果交给模型。
    /// 拦截器抛出的异常由宿主兜底并返回错误文本，不会继续执行后续工具。
    /// </summary>
    Task<object?> InvokeAsync(
        ToolCallInfo call,
        Func<CancellationToken, Task<object?>> next,
        CancellationToken cancellationToken);
}
