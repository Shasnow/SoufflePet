// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SoufflePet.Core.Agent;

/// <summary>请求响应追踪：日志摘要与 JSON 往返存档（按会话目录隔离，没会话时退回 logs/latest_request.json）。</summary>
public sealed partial class AgentTurn
{
    /// <summary>LLM 请求/响应存档的序列化选项：缩进、中文原样、省略空字段，方便直接阅读。</summary>
    private static readonly JsonSerializerOptions TraceJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>请求摘要：完整内容见本次对话的 JSON 存档。</summary>
    private static void LogRequest(
        string endpoint,
        ChatModelConfig model,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<AITool> tools) =>
        Logger.Debug("LLM request {Endpoint} model={Model} messages={Messages} tools={Tools}",
            endpoint, model.ModelId, messages.Count, tools.Count);

    /// <summary>
    /// 存档路径：有会话时写进会话目录的 <c>llm-trace.json</c>（多会话并发互不覆盖，随会话删除清理）；
    /// 没有会话时退回进程级 <c>logs/latest_request.json</c>（每次覆盖）。
    /// </summary>
    private static string BuildTracePath(IChatSession? session)
    {
        if (session?.PromptSnapshotDirectory is { Length: > 0 } sessionDirectory)
        {
            try
            {
                Directory.CreateDirectory(sessionDirectory);
                return Path.Combine(sessionDirectory, "llm-trace.json");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warning(ex, "prepare session trace directory failed path={Path}", sessionDirectory);
            }
        }

        var directory = Path.Combine(AppContext.BaseDirectory, "logs");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "latest_request.json");
    }

    /// <summary>整份存档覆盖写入：每轮追加后重写，失败只记日志，不影响对话。</summary>
    private static void WriteTrace(string path, LlmTraceDocument trace)
    {
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(trace, TraceJsonOptions));
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "write LLM trace {Path} failed", path);
        }
    }

    private static LlmTraceRequest CaptureRequest(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<AITool> tools) => new()
        {
            Messages = [.. messages.Select(CaptureMessage)],
            Tools = [.. tools.Select(tool => new LlmTraceTool
            {
                Name = tool.Name,
                Description = tool.Description,
                Schema = tool is AIFunction function ? function.JsonSchema.Clone() : null
            })]
        };

    private static LlmTraceResponse CaptureResponse(ChatResponse response) => new()
    {
        Messages = [.. response.Messages.Select(CaptureMessage)],
        FinishReason = response.FinishReason?.ToString(),
        Usage = response.Usage is { } usage
            ? new LlmTraceUsage
            {
                InputTokens = usage.InputTokenCount ?? 0,
                OutputTokens = usage.OutputTokenCount ?? 0,
                CachedInputTokens = usage.CachedInputTokenCount ?? 0
            }
            : null
    };

    /// <summary>展开单条消息；媒体只记录类型、大小与链接，避免 base64 把存档撑爆。</summary>
    private static LlmTraceMessage CaptureMessage(ChatMessage message) => new()
    {
        Role = message.Role.Value,
        Contents = [.. message.Contents.Select(CaptureContent)]
    };

    private static LlmTraceContent CaptureContent(AIContent content) => content switch
    {
        TextContent text => new LlmTraceContent { Type = "text", Text = text.Text },
        TextReasoningContent reasoning => new LlmTraceContent { Type = "reasoning", Text = reasoning.Text },
        FunctionCallContent call => new LlmTraceContent
        {
            Type = "toolCall",
            Name = call.Name,
            Arguments = call.Arguments is null
                ? null
                : JsonSerializer.SerializeToElement(call.Arguments, ToolRunner.ToolJsonOptions)
        },
        FunctionResultContent result => new LlmTraceContent
        {
            Type = "toolResult",
            Result = result.Result is null
                ? null
                : JsonSerializer.SerializeToElement(result.Result, ToolRunner.ToolJsonOptions)
        },
        DataContent data => new LlmTraceContent
        {
            Type = "media",
            MediaType = data.MediaType,
            Bytes = data.Data.Length
        },
        UriContent uri => new LlmTraceContent { Type = "mediaLink", Uri = uri.Uri.ToString() },
        ErrorContent error => new LlmTraceContent { Type = "error", Error = error.Message },
        _ => new LlmTraceContent { Type = content.GetType().Name }
    };

    /// <summary>一次对话（从用户提问到最终回复）的完整 LLM 往返存档，工具循环的每轮都在 Rounds 里。</summary>
    private sealed class LlmTraceDocument
    {
        public DateTimeOffset Timestamp { get; init; }
        public string Endpoint { get; init; } = string.Empty;
        public string Model { get; init; } = string.Empty;
        public string? ReasoningEffort { get; init; }
        public List<LlmTraceRound> Rounds { get; } = [];
    }

    private sealed class LlmTraceRound
    {
        public int Round { get; init; }
        public LlmTraceRequest Request { get; init; } = new();
        public LlmTraceResponse? Response { get; set; }
    }

    private sealed class LlmTraceRequest
    {
        public List<LlmTraceMessage> Messages { get; init; } = [];
        public List<LlmTraceTool> Tools { get; init; } = [];
    }

    private sealed class LlmTraceResponse
    {
        public List<LlmTraceMessage> Messages { get; init; } = [];
        public string? FinishReason { get; init; }
        public LlmTraceUsage? Usage { get; init; }
    }

    private sealed class LlmTraceUsage
    {
        public long InputTokens { get; init; }
        public long OutputTokens { get; init; }
        public long CachedInputTokens { get; init; }
    }

    private sealed class LlmTraceTool
    {
        public string Name { get; init; } = string.Empty;
        public string? Description { get; init; }
        public JsonElement? Schema { get; init; }
    }

    private sealed class LlmTraceMessage
    {
        public string Role { get; init; } = string.Empty;
        public List<LlmTraceContent> Contents { get; init; } = [];
    }

    /// <summary>消息内容：按类型只填相关字段，其余为 null 不落盘。</summary>
    private sealed class LlmTraceContent
    {
        public string Type { get; init; } = string.Empty;
        public string? Text { get; init; }
        public string? Name { get; init; }
        public JsonElement? Arguments { get; init; }
        public JsonElement? Result { get; init; }
        public string? MediaType { get; init; }
        public long? Bytes { get; init; }
        public string? Uri { get; init; }
        public string? Error { get; init; }
    }
}
