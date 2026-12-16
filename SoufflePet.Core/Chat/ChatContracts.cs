// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json.Serialization;

namespace SoufflePet.Core.Chat;

/// <summary>消息种类常量：与 .agents/skills/soufflepet-ui-contract 的 <c>ChatMessageKind</c> 一一对应。</summary>
public static class ChatMessageKinds
{
    public const string User = "user";
    public const string Assistant = "assistant";
    public const string Reasoning = "reasoning";
    public const string Tool = "tool";
    public const string Notice = "notice";

    /// <summary>轮内过程提示（自动压缩等内部进度）：属于本轮过程，界面折叠过程时一并收起。</summary>
    public const string Progress = "progress";

    /// <summary>上下文压缩摘要：气泡里摊开模型写出的摘要正文（Markdown），便于回看被折叠的内容。</summary>
    public const string Summary = "summary";

    public const string Attachment = "attachment";
    public const string Approval = "approval";
}

/// <summary>审批规则字符串：与契约里的 <c>ApprovalMode</c> 一致。</summary>
public static class ChatApprovalModes
{
    public const string Manual = "manual";
    public const string Full = "full";
}

/// <summary>会话内附件投影。宿主负责把图片路径换成 /local-file token URL。</summary>
public sealed record ChatAttachmentState(
    string Id,
    string Name,
    string Path,
    bool IsImage,
    string? Url = null,
    long? Size = null);

/// <summary>一条消息的 token 用量。</summary>
public sealed record ChatUsageState(
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    string? Model = null,
    DateTimeOffset? Time = null);

/// <summary>模型选择项。</summary>
public sealed record ChatModelState(string Key, string Provider, string Name, string ModelId);

/// <summary>
/// 当前上下文占用：服务端最近一次响应报告的实际输入 token 数（系统提示词 + 工具定义 + 历史）、
/// 所用模型的窗口大小，以及触发自动压缩的 token 数 —— 界面按后者变色，与后端同一口径。
/// <see cref="InputTokens" /> 为 null 表示还没有可用的实测值（新会话 / 刚压缩 / 接口未回传 usage）。
/// </summary>
/// <param name="Tokens">
/// 界面显示口径：实测值与当前这一版请求对得上时就是实测值（此时 <paramref name="Counted" /> = true），
/// 否则是「上次实测 + 估算增量」的锚定值或纯估算（<paramref name="Counted" /> = false，界面加 ≈）。
/// </param>
/// <param name="Counted">显示值是否来自服务端实测。</param>
/// <param name="Parts">同一口径下的来源明细；刚重启、分项还没重建时为 null。</param>
public sealed record ChatContextUsageState(
    int? InputTokens,
    int WindowTokens,
    int TriggerTokens,
    int? Tokens = null,
    bool Counted = false,
    IReadOnlyList<PromptPart>? Parts = null);

/// <summary>工作区。</summary>
public sealed record ChatWorkspaceState(string Path, string Name);

/// <summary>提问面板的一个预设选项。</summary>
public sealed record ChatAskOptionState(string Text, string? Description = null);

/// <summary>提问面板的一道问题。</summary>
public sealed record ChatAskQuestionState(string Text, IReadOnlyList<ChatAskOptionState> Options);

/// <summary>当前待回答的提问。</summary>
public sealed record ChatAskState(string RequestId, IReadOnlyList<ChatAskQuestionState> Questions);

/// <summary>差异中的一行：kind 为 add / del / ctx。</summary>
public sealed record ChatDiffLineState(string Kind, string Text);

/// <summary>一个差异块（hunk）。行号从 1 开始；oldLines / newLines 是本块在两侧占的行数。</summary>
public sealed record ChatDiffHunkState(
    int OldStart,
    int OldLines,
    int NewStart,
    int NewLines,
    IReadOnlyList<ChatDiffLineState> Lines);

/// <summary>一个文件的编辑差异；Truncated 表示文件过大或差异过多，只展示了一部分。</summary>
public sealed record ChatFileDiffState(
    string Path,
    int Added,
    int Removed,
    bool Truncated,
    IReadOnlyList<ChatDiffHunkState> Hunks);

/// <summary>
/// 工具结果的引用：read_file 这类「结果就是某个文件的一段内容」的调用只记引用与预览，
/// 完整正文按路径 + 行范围 + 文件指纹重新读取；气泡渲染成文件链接，界面不再取回全文。
/// </summary>
/// <param name="Path">被读取文件的绝对路径。</param>
/// <param name="Offset">起始行号（从 1 开始），与工具参数一致。</param>
/// <param name="Limit">本次读取的行数上限。</param>
/// <param name="Size">读取时的文件字节数，用于快速判断长度是否变化。</param>
/// <param name="ContentHash">读取正文的 SHA-256 摘要，重读时据此判断内容是否被改动（不依赖时间戳精度）。</param>
public sealed record ChatToolRefState(
    string Path,
    int Offset,
    int Limit,
    long Size,
    string ContentHash);

/// <summary>工具调用明细（气泡展开后显示）；Label 是气泡标题，Diffs 是编辑工具产生的文件差异。</summary>
public sealed record ChatToolState(
    string Name,
    string Args,
    string Result,
    string? Label = null,
    IReadOnlyList<ChatFileDiffState>? Diffs = null,
    ChatToolRefState? Ref = null);

/// <summary>审批气泡状态。</summary>
public sealed record ChatApprovalState(string ToolName, string Detail, bool Pending, string? Outcome = null);

/// <summary>聊天消息投影（只用于界面展示，不写回历史文件）。</summary>
public sealed record ChatMessageState(
    string Id,
    string Kind,
    string Text,
    DateTimeOffset Time,
    bool? Expanded = null,
    bool? Pending = null,
    bool? ReasoningDone = null,
    ChatToolState? Tool = null,
    ChatUsageState? Usage = null,
    ChatAttachmentState? Attachment = null,
    ChatApprovalState? Approval = null,
    string? RawText = null);

/// <summary>一个会话的完整快照：页面刷新或切回会话时据此重建界面。</summary>
public sealed record ChatSessionSnapshot(
    string SessionId,
    IReadOnlyList<ChatMessageState> Messages,
    string Draft,
    IReadOnlyList<ChatAttachmentState> Attachments,
    bool Generating,
    IReadOnlyList<ChatModelState> Models,
    string? SelectedModelKey,
    string ApprovalMode,
    ChatWorkspaceState? Workspace,
    IReadOnlyList<ChatWorkspaceState> Workspaces,
    ChatUsageState? Usage,
    ChatAskState? Ask,
    ChatContextUsageState? ContextUsage = null,
    bool HasOlderMessages = false);

/// <summary>一页更早的界面消息，以及该方向是否还有更早内容。</summary>
public sealed record ChatHistoryPage(IReadOnlyList<ChatMessageState> Messages, bool HasMore);

/// <summary>会话索引里的一条摘要。</summary>
public sealed record SessionRecord(
    string Id,
    string Title,
    string? WorkspacePath,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    int MessageCount,
    string? LastUserText,
    string? ModelKey,
    /// <summary>父会话 id：非空表示这是子代理会话（子会话），侧栏不列出，只在父会话的面包屑里进入。</summary>
    string? ParentSessionId = null,
    /// <summary>定时任务 id：非空表示这是某个定时任务的独立会话。</summary>
    string? ScheduledTaskId = null);

/// <summary>
/// 后台收件箱的固定标题：标题即身份，普通会话不能占用，否则平台消息会认错会话或反复新建。
/// 定时任务会话按任务标题命名，不再使用固定标题。
/// </summary>
internal static class DedicatedSessionTitles
{
    public const string PlatformInbox = "平台消息";

    public static bool IsReserved(string title) =>
        string.Equals(title, PlatformInbox, StringComparison.Ordinal);
}

/// <summary>会话摘要变化（重命名/首条消息生成标题/一轮结束）。</summary>
public sealed record ChatSessionSummary(
    string Title,
    string? WorkspacePath,
    DateTimeOffset UpdatedAt,
    int MessageCount,
    string? LastUserText,
    string? ModelKey);

/// <summary>一批会话增量事件；宿主给整个事件加全局 rev。</summary>
public sealed record ChatOpBatch(string SessionId, IReadOnlyList<ChatOp> Ops);

/// <summary>会话列表事件 payload。</summary>
public sealed record ChatSessionListPayload(IReadOnlyList<SessionRecord> Sessions, string? ActiveId);

/// <summary>消息补丁：只允许契约里列出的字段。</summary>
public sealed record ChatMessagePatch(
    string? Kind = null,
    string? Text = null,
    bool? Expanded = null,
    bool? Pending = null,
    bool? ReasoningDone = null,
    ChatToolState? Tool = null,
    ChatUsageState? Usage = null,
    ChatAttachmentState? Attachment = null,
    ChatApprovalState? Approval = null);

/// <summary>会话增量操作（多态序列化的判别字段为 <c>op</c>）。</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "op")]
[JsonDerivedType(typeof(ChatOpMessageAdd), "msg:add")]
[JsonDerivedType(typeof(ChatOpMessageInsert), "msg:insert")]
[JsonDerivedType(typeof(ChatOpMessageRemove), "msg:remove")]
[JsonDerivedType(typeof(ChatOpMessageText), "msg:text")]
[JsonDerivedType(typeof(ChatOpMessagePatchOp), "msg:patch")]
[JsonDerivedType(typeof(ChatOpTurn), "turn")]
[JsonDerivedType(typeof(ChatOpAttachments), "attachments")]
[JsonDerivedType(typeof(ChatOpApproval), "approval")]
[JsonDerivedType(typeof(ChatOpWorkspace), "workspace")]
[JsonDerivedType(typeof(ChatOpModels), "models")]
[JsonDerivedType(typeof(ChatOpAsk), "ask")]
[JsonDerivedType(typeof(ChatOpUsage), "usage")]
[JsonDerivedType(typeof(ChatOpContextUsage), "context")]
[JsonDerivedType(typeof(ChatOpSessionReset), "session:reset")]
public abstract record ChatOp;

public sealed record ChatOpMessageAdd(ChatMessageState Msg) : ChatOp;

/// <summary>
/// 插入一条消息。Index 是宿主完整列表中的绝对下标；BeforeId 是插入后其前一条消息的 id，
/// 前端历史分页后只持有列表后缀，用它定位插入点，找不到时再回退到 Index。
/// </summary>
public sealed record ChatOpMessageInsert(int Index, ChatMessageState Msg, string? BeforeId = null) : ChatOp;

public sealed record ChatOpMessageRemove(string Id) : ChatOp;

public sealed record ChatOpMessageText(string Id, string Mode, string Text) : ChatOp;

public sealed record ChatOpMessagePatchOp(string Id, ChatMessagePatch Patch) : ChatOp;

public sealed record ChatOpTurn(bool Generating) : ChatOp;

public sealed record ChatOpAttachments(IReadOnlyList<ChatAttachmentState> Attachments) : ChatOp;

public sealed record ChatOpApproval(string Mode) : ChatOp;

public sealed record ChatOpWorkspace(ChatWorkspaceState? Workspace, IReadOnlyList<ChatWorkspaceState> Workspaces) : ChatOp;

public sealed record ChatOpModels(IReadOnlyList<ChatModelState> Models, string? SelectedModelKey) : ChatOp;

public sealed record ChatOpAsk(ChatAskState? Ask) : ChatOp;

public sealed record ChatOpUsage(ChatUsageState? Usage) : ChatOp;

/// <summary>上下文占用变化（收到响应用量后、压缩后、切换模型后）。</summary>
public sealed record ChatOpContextUsage(ChatContextUsageState? ContextUsage) : ChatOp;

/// <summary>
/// 整段会话状态被替换（回滚）：界面用这些值整体覆盖消息、草稿、用量与上下文水位，
/// 不再逐条增删消息。
/// </summary>
public sealed record ChatOpSessionReset(
    string Draft,
    IReadOnlyList<ChatMessageState> Messages,
    ChatUsageState? Usage,
    ChatContextUsageState? ContextUsage) : ChatOp;