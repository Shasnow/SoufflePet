// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Runtime.ExceptionServices;
using Microsoft.Extensions.AI;
using Serilog;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Core.Services.Plugins;

/// <summary>
/// 通用工具拦截管道：把所有暴露给模型的工具（本地 / 插件 / MCP）按插件顺序套上 <see cref="IToolInterceptor" />。
/// 宿主只负责串联与异常兜底，不理解拦截器的业务语义。
/// </summary>
internal static class ToolInterceptorPipeline
{
    private static readonly ILogger Logger = Log.ForContext(typeof(ToolInterceptorPipeline));

    /// <summary>用启用的拦截器包装工具集合；没有拦截器时原样返回，保持排序与元数据。</summary>
    public static IReadOnlyList<AITool> Wrap(IReadOnlyList<AITool> tools, IReadOnlyList<IToolInterceptor> interceptors)
    {
        if (interceptors.Count == 0) return tools;

        var wrapped = new List<AITool>(tools.Count);
        foreach (var tool in tools)
        {
            wrapped.Add(tool is AIFunction function
                ? new InterceptedAIFunction(function, interceptors)
                : tool);
        }

        return wrapped;
    }

    /// <summary>包装从拦截器 next 向下传播的工具异常，用于区分拦截器自身异常与工具异常。</summary>
    private sealed class DownstreamToolException(Exception inner)
        : Exception("downstream tool invocation failed", inner);

    private sealed class InterceptedAIFunction(AIFunction inner, IReadOnlyList<IToolInterceptor> interceptors)
        : DelegatingAIFunction(inner)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken)
        {
            var sessionId = ToolInvocationContext.CurrentSessionId;
            var callId = ToolInvocationContext.CurrentCallId;
            var call = new ToolCallInfo(
                Name,
                arguments,
                string.IsNullOrWhiteSpace(sessionId) ? null : sessionId,
                string.IsNullOrWhiteSpace(callId) ? null : callId);

            return await InvokeAtAsync(0, call, arguments, cancellationToken).ConfigureAwait(false);
        }

        private async Task<object?> InvokeAtAsync(
            int index,
            ToolCallInfo call,
            AIFunctionArguments arguments,
            CancellationToken cancellationToken)
        {
            if (index >= interceptors.Count)
                return await InvokeInnerAsync(arguments, cancellationToken).ConfigureAwait(false);

            var interceptor = interceptors[index];

            async Task<object?> Next(CancellationToken token)
            {
                try
                {
                    return await InvokeAtAsync(index + 1, call, arguments, token).ConfigureAwait(false);
                }
                catch (DownstreamToolException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    throw new DownstreamToolException(ex);
                }
            }

            try
            {
                return await interceptor.InvokeAsync(call, Next, cancellationToken).ConfigureAwait(false);
            }
            catch (DownstreamToolException ex)
            {
                // 工具自身的异常（含超时/取消）原样交还给上层工具循环，不按拦截器故障处理
                ExceptionDispatchInfo.Capture(ex.InnerException!).Throw();
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "tool interceptor failed tool={Tool} interceptor={Interceptor}",
                    call.ToolName, interceptor.GetType().FullName);
                return $"工具拦截器处理失败：{ex.Message}";
            }
        }

        private ValueTask<object?> InvokeInnerAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
            => base.InvokeCoreAsync(arguments, cancellationToken);
    }
}
