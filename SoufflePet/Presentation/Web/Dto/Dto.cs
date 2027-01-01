// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Presentation.Web.Dto;

/// <summary>
/// React UI 的 v1 DTO（与 web/src/bridge/contracts.ts 对齐；方法 / 事件白名单由 pnpm check:contract 校验）。
/// 记录类型只用于桥接投影，不参与业务状态；字段名统一走 camelCase。
/// </summary>
public sealed record PetDto(string Name, string Initial);

public sealed record ThemeDto(
    string Mode,
    string ModePreference,
    string Accent,
    double AccentL,
    double AccentC,
    double AccentH,
    bool FollowSystem,
    string BackgroundType,
    string? BackgroundUrl,
    double BackgroundOpacity,
    double BackgroundBlur);

/// <summary>壁纸库中的一张壁纸（backgrounds/ 下的文件，类型由扩展名决定）。</summary>
public sealed record BackgroundEntryDto(string FileName, string Type, string Url, bool Active);

public sealed record GlobalUsageDto(
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    long ConversationCount,
    long PokeCount,
    long HeadPatCount,
    long RunSeconds);

public sealed record AttachmentDto(
    string Id,
    string Name,
    string Path,
    bool IsImage,
    string? Url = null,
    long? Size = null);

public sealed record UsageDto(
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    string? Model = null,
    string? Time = null);

public sealed record ChatModelDto(
    string Key,
    string Provider,
    string Name,
    string ModelId,
    bool SupportsReasoning = false);

public sealed record DataExportResultDto(bool Cancelled, string? FileName = null);

public sealed record DataImportResultDto(bool Cancelled, bool Restarting = false);

public sealed record WorkspaceDto(string Path, string Name);

public sealed record DiffLineDto(string Kind, string Text);

public sealed record DiffHunkDto(
    int OldStart,
    int OldLines,
    int NewStart,
    int NewLines,
    IReadOnlyList<DiffLineDto> Lines);

public sealed record FileDiffDto(
    string Path,
    int Added,
    int Removed,
    bool Truncated,
    IReadOnlyList<DiffHunkDto> Hunks);

/// <summary>
/// 工具结果的引用（read_file）：气泡不持有正文，本身作为文件链接交给系统查看器打开。
/// </summary>
public sealed record ToolRefDto(
    string Path,
    int Offset,
    int Limit,
    long Size,
    string ContentHash);

public sealed record ToolDetailDto(
    string Name,
    string Args,
    string Result,
    string? Label = null,
    IReadOnlyList<FileDiffDto>? Diffs = null,
    ToolRefDto? Ref = null);

/// <summary>插件 UI 消息：所属插件与声明式组件树，前端用通用渲染器绘制。</summary>
public sealed record PluginUiStateDto(string UiId, string PluginId, PluginUiView View);

/// <summary>注册在宿主界面插槽里的常驻插件 UI 项；sessionId 非空表示只属于该会话。</summary>
public sealed record PluginUiSlotDto(
    string EntryId,
    string PluginId,
    string Slot,
    PluginUiView View,
    string? Id = null,
    string? SessionId = null);

public sealed record ChatMessageDto(
    string Id,
    string Kind,
    string Text,
    string Time,
    bool? Expanded = null,
    bool? Pending = null,
    bool? ReasoningDone = null,
    ToolDetailDto? Tool = null,
    UsageDto? Usage = null,
    AttachmentDto? Attachment = null,
    PluginUiStateDto? PluginUi = null,
    string? RawText = null);

/// <summary>
/// 上下文占用：<paramref name="InputTokens" /> 是服务端报告的实际输入 token（没有实测时为 null），
/// <paramref name="Tokens" /> 是界面显示口径（未实测时为估算），<paramref name="Counted" /> 说明显示值是否来自实测，
/// <paramref name="Parts" /> 是同一口径下的来源明细。
/// </summary>
public sealed record ChatContextUsageDto(
    int? InputTokens,
    int WindowTokens,
    int TriggerTokens,
    int? Tokens = null,
    bool Counted = false,
    IReadOnlyList<ChatContextPartDto>? Parts = null);

/// <summary>上下文分项：某个来源占了多少 token，以及占用最多的几条明细。</summary>
public sealed record ChatContextPartDto(string Kind, int Tokens, IReadOnlyList<ChatContextPartItemDto> Items);

/// <summary>分项的一条明细（工具名、文件名、对话轮等）；Count 是这一条合并的同类项数。</summary>
public sealed record ChatContextPartItemDto(string Name, string? Tag, int Tokens, int Count = 1);

public sealed record ChatSnapshotDto(
    string SessionId,
    IReadOnlyList<ChatMessageDto> Messages,
    string Draft,
    IReadOnlyList<AttachmentDto> Attachments,
    bool Generating,
    IReadOnlyList<ChatModelDto> Models,
    string? SelectedModelKey,
    string ReasoningEffort,
    WorkspaceDto? Workspace,
    IReadOnlyList<WorkspaceDto> Workspaces,
    UsageDto? Usage,
    ChatContextUsageDto? ContextUsage = null,
    /// <summary>本页之前还有更早的消息：界面滚动到顶部时用 session.history 继续加载。</summary>
    bool HasMoreMessages = false);

/// <summary>一页更早的历史消息；HasMore 表示往前还有更早的内容。</summary>
public sealed record ChatHistoryPageDto(IReadOnlyList<ChatMessageDto> Messages, bool HasMore);

/// <summary>
/// chat.rewind 的结果：回滚后输入框应回填的草稿与文件/消息统计。
/// </summary>
public sealed record SessionRewindDto(
    string Draft,
    int RemovedMessages,
    int RemovedTurns,
    int RestoredFiles,
    int DeletedFiles,
    bool NoFileChanges,
    IReadOnlyList<string> Failures,
    string Message);

/// <summary>命令参数阶段的一条候选（由宿主 `chat.command.arguments` 统一给出）。</summary>
public sealed record SlashArgumentDto(string Value, string Label, string Detail, bool Selected = false);

/// <summary>某条命令在当前会话下的参数候选列表。</summary>
public sealed record SlashArgumentListDto(IReadOnlyList<SlashArgumentDto> Suggestions);

public sealed record SessionSummaryDto(
    string Id,
    string Title,
    string? WorkspacePath,
    string? WorkspaceName,
    string CreatedAt,
    string UpdatedAt,
    int MessageCount,
    string? LastUserText,
    string? ModelKey,
    bool Generating,
    string? ParentSessionId = null,
    /// <summary>正卡在插件 UI 上等用户处理；子代理会话的提示不在当前页面，界面据此提醒。</summary>
    bool WaitingForUser = false,
    /// <summary>定时任务 id：非空表示这是某个定时任务的独立会话，侧栏显示任务图标。</summary>
    string? ScheduledTaskId = null,
    /// <summary>平台消息专用会话（固定标题识别），侧栏显示平台图标。</summary>
    bool PlatformInbox = false);

public sealed record AppSnapshotDto(
    int ProtocolVersion,
    string Window,
    string? Route,
    PetDto Pet,
    ThemeDto Theme,
    GlobalUsageDto Usage,
    IReadOnlyList<SessionSummaryDto> Sessions,
    string? ActiveSessionId,
    ChatSnapshotDto? Chat,
    IReadOnlyList<WorkspaceDto> Workspaces,
    IReadOnlyList<PluginUiSlotDto>? PluginUiSlots = null);

public sealed record WindowStateDto(bool Visible, bool Maximized, bool AlwaysOnTop);

/// <summary>一条命令的定义。<c>ArgumentKind</c> 为 none / model / text，界面据此决定参数补全来源。</summary>
public sealed record SlashCommandDto(
    string Name,
    string Usage,
    string Summary,
    string Description,
    string ArgumentKind,
    string? ArgumentLabel,
    IReadOnlyList<string> Aliases);

/// <summary>斜杠面板里的一条技能候选：只给名称与描述，执行时由模型按需读取技能正文。</summary>
public sealed record SlashSkillDto(string Name, string Description);

/// <summary>命令的执行结果；<c>Ok</c> 为 false 时 <c>Message</c> 是可直接展示的原因。</summary>
public sealed record SlashCommandResultDto(bool Ok, string Command, string Message, string? ModelKey = null, bool Skipped = false);

/// <summary>响应 / 事件的统一序列化选项。</summary>
public static class WebJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static string Serialize(object value) => JsonSerializer.Serialize(value, Options);
}