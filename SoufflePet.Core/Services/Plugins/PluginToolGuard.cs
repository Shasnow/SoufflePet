// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Serilog;
using SoufflePet.Plugin.Sdk;
using ILoggerFactory = Microsoft.Extensions.Logging.ILoggerFactory;

namespace SoufflePet.Core.Services.Plugins;

/// <summary>
/// 插件工具守卫：透传工具名与参数 schema，负责审批、超时与异常兜底——
/// 清单声明需要审批的工具按 <c>ToolApproval</c> 规则询问用户；插件工具挂起或抛异常时
/// 返回错误文本给模型，并把失败计数记到插件上，不影响主程序。
/// </summary>
internal sealed class PluginToolGuard(
    AIFunction inner,
    string name,
    PluginService owner,
    string pluginId,
    TimeSpan timeout,
    ChatToolAccess toolAccess,
    bool requiresApproval)
    : DelegatingAIFunction(inner)
{
    /// <summary>审批气泡里参数预览的最大长度。</summary>
    private const int ApprovalDetailMaxLength = 2000;

    private static readonly JsonSerializerOptions ApprovalDetailJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>实际暴露给模型的工具名（冲突时带插件前缀）。</summary>
    public override string Name => name;

    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        if (requiresApproval
            && !await toolAccess.RequestApprovalAsync(
                name, FormatApprovalDetail(pluginId, arguments), cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return $"用户未允许调用 {name}，工具未执行。";
        }

        // 用可取消的派生 token 调用插件：超时后必须真正取消底层操作，
        // 否则它可能继续持有自己的锁（例如 browser-use 的串行闸门），拖住下一次调用。
        var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var task = base.InvokeCoreAsync(arguments, timeoutCts.Token).AsTask();

        var finished = await Task.WhenAny(task, Task.Delay(timeout, cancellationToken)).ConfigureAwait(false);

        if (finished != task)
        {
            await timeoutCts.CancelAsync().ConfigureAwait(false);
            // 等底层任务结束后再释放 token 源：立刻 Dispose 会让仍在运行的插件注册回调时抛异常。
            // 同时观察后续异常，避免未观察的任务异常。
            _ = task.ContinueWith(
                completed =>
                {
                    _ = completed.Exception;
                    timeoutCts.Dispose();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            cancellationToken.ThrowIfCancellationRequested();
            owner.RecordFailure(pluginId, $"{name} 执行超时");
            return $"工具 {name} 执行超时（{timeout.TotalSeconds:0} 秒），已取消执行。";
        }

        timeoutCts.Dispose();
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            owner.RecordFailure(pluginId, $"{name} 执行失败：{ex.Message}");
            return $"插件 {pluginId} 的工具 {name} 执行失败：{ex.Message}";
        }
    }

    /// <summary>审批气泡里展示的调用参数：插件 id + 参数 JSON，过长截断。</summary>
    private static string FormatApprovalDetail(string pluginId, AIFunctionArguments arguments)
    {
        string body;
        try
        {
            body = JsonSerializer.Serialize(
                arguments.ToDictionary(pair => pair.Key, pair => pair.Value),
                ApprovalDetailJsonOptions);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException)
        {
            body = string.Join(", ", arguments.Select(pair => $"{pair.Key}={pair.Value}"));
        }

        if (body.Length == 0) body = "（无参数）";
        if (body.Length > ApprovalDetailMaxLength) body = body[..ApprovalDetailMaxLength] + "…";
        return $"插件：{pluginId}\n参数：{body}";
    }
}

