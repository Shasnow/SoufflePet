// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Serilog;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SoufflePet.Core.Chat;

/// <summary>会话层可预期的业务错误；宿主映射为桥的 error.code。</summary>
public sealed class ChatSessionException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>上下文压缩的结果种类。</summary>
public enum CompactionStatus
{
    /// <summary>历史已替换成「摘要块 + 保留预算内的最近原文」。</summary>
    Compacted,

    /// <summary>没有可摘要的部分：整段历史都在保留预算内，或只剩一个提问。</summary>
    NothingToCompact,

    /// <summary>摘要请求抛错或返回空摘要，历史保持原样。</summary>
    Failed,

    /// <summary>被 <see cref="ChatSession.StopAsync" /> 或调用方的取消令牌中断，历史保持原样。</summary>
    Cancelled,
}

/// <summary>压缩结果：<see cref="Status" /> 说明有没有真的压，<see cref="Message" /> 是给用户看的文案。</summary>
public sealed record CompactionOutcome(CompactionStatus Status, string Message)
{
    public bool Compacted => Status == CompactionStatus.Compacted;
}

/// <summary>
/// 单会话状态机（替代旧 ChatViewModel 的状态部分）：
/// 消息/草稿/附件/模型/审批/工作区/用量/Ask 全部由本类持有，界面只镜像 <see cref="ChatOp" /> 事件。
/// 内部用锁保护状态、单一生成任务串行执行一轮对话；不引用 Avalonia/Dispatcher，也不使用 async void。
/// </summary>
public sealed partial class ChatSession : IAsyncDisposable, IChatSession
{
    private static readonly ILogger Logger = Log.ForContext<ChatSession>();

    private const string BlankText = "（空白内容）";
    private const string DefaultTitle = "新会话";
    private const int ToolResultMaxLength = 300;
    private const int ToolArgumentsPreviewLength = 400;
    private const int PlatformNoticePreviewLength = 80;
    private const int MaxPendingTurns = 3;
    private const int TitleLength = 30;
    private const int WorkspaceNameLength = 40;

    /// <summary>系统信息用 XML 标记包裹：当前时间等附加内容追加在用户消息末尾。</summary>
    private const string SystemInfoOpen = "<system_reminder>";
    private const string SystemInfoClose = "</system_reminder>";

    private static readonly string AttachmentDirectory = SoufflePaths.Attachments;

    /// <summary>拖拽 / 粘贴落盘的附件保留天数；每次新增附件时顺手清理过期文件。</summary>
    private static readonly TimeSpan AttachmentRetention = TimeSpan.FromDays(7);

    /// <summary>
    /// 当前正在跑一轮对话的会话。工具线程发起审批/提问/展示文件时，按它路由到正确的会话，
    /// 多会话并行时不会串到别的窗口。
    /// </summary>
    private static readonly AsyncLocal<ChatSession?> CurrentTurn = new();

    private readonly Lock _gate = new();
    private readonly List<MessageState> _messages = [];
    private readonly List<AttachmentEntry> _attachments = [];
    private readonly List<ChatMessage> _history = [];
    /// <summary>恢复历史时暂存的预览工具结果：等真正要发请求前再按引用重读完整正文。</summary>
    private readonly List<PendingToolResult> _pendingToolResults = [];
    private readonly Queue<PendingTurn> _pendingTurns = new();
    /// <summary>工具执行期间产生的文件差异：先按 callId 缓冲，等工具结束事件到达时并入气泡。</summary>
    private readonly Dictionary<string, IReadOnlyList<ChatFileDiffState>> _pendingDiffs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    private readonly SouffleSettings _settings;
    private readonly ILlmChatService _llm;
    private readonly ChatToolAccess _toolAccess;
    private readonly UserQuestionService _questions;
    private readonly ChatFileService _files;
    private readonly IStatisticsService _statistics;
    private readonly ChatMemory _memory;

    private string _title;
    private string? _workspacePath;
    private string? _selectedModelKey;
    private string _draft = string.Empty;
    private string _approvalMode;
    private volatile bool _generating;
    /// <summary>最近一次活动时间（Environment.TickCount64），供管理器判断闲置会话是否可卸载。</summary>
    private long _lastActivityMilliseconds = Environment.TickCount64;
    private bool _processingPending;
    /// <summary>正在压缩上下文：期间的发送/排队轮次一律延后，避免与历史替换交错。</summary>
    private bool _compacting;
    /// <summary>正在回滚：期间禁止发送与启动排队轮次，避免与历史截断/重建交错。</summary>
    private bool _rollingBack;
    /// <summary>手动压缩的取消源：压缩期间没有活动 turn，`/stop` 要靠它才能中断摘要生成。</summary>
    private CancellationTokenSource? _compactCts;
    private bool _disposed;
    private ChatUsageState? _usage;
    /// <summary>界面当前已加载的消息之前是否还有更早的磁盘历史（供前端决定是否继续翻页）。</summary>
    private bool _hasOlderMessages;
    /// <summary>服务端最近一次返回的实际输入 token（最后一段请求）；null 表示还没有可用数据或已被清空。</summary>
    private int? _contextTokensFromUsage;
    /// <summary>产生上面那个实测值时，同一版请求的估算总量：与当前估算相等，说明实测值对应的就是现在这一版请求。</summary>
    private int? _contextEstimateAtCount;
    /// <summary>最近一次组装请求的估算分项（内存，不落盘）：请求在途时界面用它显示「≈ 估算」。</summary>
    private IReadOnlyList<PromptPart> _contextPartsEstimate = [];
    /// <summary>与实测值对齐后的分项（按实测值等比缩放）；实测值被清空后同时失效。随实测值落盘，重启时恢复。</summary>
    private IReadOnlyList<PromptPart>? _contextPartsCounted;
    private ChatAskState? _ask;
    private UserQuestionRequest? _askRequest;
    private ToolApprovalRequest? _approvalRequest;
    private string? _approvalMessageId;
    private CancellationTokenSource? _cts;
    private MessageState? _reply;
    private TaskCompletionSource? _idle;
    private Task? _turnTask;
    private Task? _pendingTask;
    /// <summary>会话目录解析器：草稿切换工作区时按新工作区重新指向落盘目录。</summary>
    private readonly Func<string?, string>? _directoryResolver;

    internal ChatSession(
        string id,
        string directory,
        string profilePath,
        string title,
        string? workspacePath,
        string? modelKey,
        SouffleSettings settings,
        ILlmChatService llm,
        ChatToolAccess toolAccess,
        UserQuestionService questions,
        ChatFileService files,
        IStatisticsService statistics,
        Func<string?, string>? directoryResolver = null)
    {
        Id = id;
        _directoryResolver = directoryResolver;
        _title = string.IsNullOrWhiteSpace(title) ? DefaultTitle : title;
        _workspacePath = workspacePath;
        _selectedModelKey = string.IsNullOrWhiteSpace(modelKey) ? settings.ChatModelKey : modelKey;
        _settings = settings;
        _llm = llm;
        _toolAccess = toolAccess;
        _questions = questions;
        _files = files;
        _statistics = statistics;
        _approvalMode = ApprovalModeString(settings.ToolApproval);

        _memory = new ChatMemory(settings, directory, "conversation.jsonl", profilePath);

        _toolAccess.ApprovalRequested += OnApprovalRequested;
        _questions.QuestionAsked += OnQuestionAsked;
        _files.FileShown += OnFileShown;
        _files.FileEdited += OnFileEdited;

        LoadRecentHistory();

        // 恢复上次记录的上下文占用，重启后底部水位条不会退回 —；
        // 压缩 / 按轮数丢弃时已经清过落盘缓存，这里直接读回可用值。
        // 估算基线与分项一并恢复：重启后分项还没重建，但实测值仍是权威总量，
        // 恢复同源分项才能继续展示「上下文构成」，而不是等下一次请求重新组装。
        _contextTokensFromUsage = _memory.ContextInputTokens;
        _contextEstimateAtCount = _memory.ContextEstimateAtCount;
        _contextPartsCounted = _memory.ContextParts;
    }

    public string Id { get; }

    /// <summary>
    /// 会话落盘目录：检查点、tool-results 等会话级数据都写在这里，
    /// 与轮次内 <c>ToolInvocationContext.SessionDirectory</c> 指向的目录一致。
    /// </summary>
    internal string SessionDirectory => _memory.SessionDirectory;

    /// <summary>系统提示词快照跟着会话目录走：每个会话各自一份，随会话删除一起清理。</summary>
    string? IChatSession.PromptSnapshotDirectory => SessionDirectory;

    /// <summary>系统提示词快照已落盘的内容哈希；同一会话同一时刻只有一轮生成，无需加锁。</summary>
    private string? _promptSnapshotHash;

    string? IChatSession.PromptSnapshotHash
    {
        get => _promptSnapshotHash;
        set => _promptSnapshotHash = value;
    }

    public string Title
    {
        get
        {
            lock (_gate) return _title;
        }
    }

    /// <summary>一个有序的会话增量批次；宿主给整个事件加全局 rev 后推给页面。</summary>
    public event Action<ChatOpBatch>? OpsProduced;

    /// <summary>标题/消息数/最后一条用户消息/模型/工作区变化，供会话索引落盘。</summary>
    public event Action<ChatSessionSummary>? SummaryChanged;

    public ChatSessionSnapshot Snapshot
    {
        get
        {
            lock (_gate) return BuildSnapshotLocked();
        }
    }

    /// <summary>
    /// 打开会话时校验工作区目录是否仍然存在，不存在就让会话回落到默认分组。
    /// 这里只做校验：会话的工作区是逻辑工作目录，不改变进程的物理 cwd。
    /// </summary>
    public void Activate()
    {
        if (_workspacePath is not { } path || NormalizeDirectory(path) is not null) return;
        _workspacePath = null;
        Logger.Warning("workspace no longer exists, fallback to default id={Session} path={Path}", Id, path);
    }

    internal void SetTitle(string title)
    {
        lock (_gate) _title = string.IsNullOrWhiteSpace(title) ? DefaultTitle : title.Trim();
    }

    /// <summary>发送一条用户消息；校验通过后立即返回，回复通过事件流式推送。</summary>
    public async Task SendAsync(string text, IReadOnlyList<string>? attachmentIds, CancellationToken cancellationToken)
    {
        text = text.Trim();
        cancellationToken.ThrowIfCancellationRequested();

        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ChatModelConfig model;
            List<AttachmentEntry> selected;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_generating) throw new ChatSessionException("conflict", "正在生成回复，请先停止当前回复");
                if (_compacting) throw new ChatSessionException("conflict", "正在压缩上下文，请稍候再发送");
                if (_rollingBack) throw new ChatSessionException("conflict", "正在回滚会话，请稍候再发送");
                if (SelectedModelLocked() is not { } found)
                    throw new ChatSessionException("invalid_argument", "请先选择模型");
                if (!IsUsable(found))
                    throw new ChatSessionException("invalid_argument", "当前模型的标识或接口地址无效，请在模型设置里检查");

                selected = SelectAttachmentsLocked(attachmentIds);
                if (text.Length == 0 && selected.Count == 0)
                    throw new ChatSessionException("invalid_argument", "消息不能为空");
                model = found;
            }

            selected = await Task.Run(() => PersistPendingImages(selected), cancellationToken).ConfigureAwait(false);

            string requestText;
            string displayText;
            DateTimeOffset turnTime;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_generating) throw new ChatSessionException("conflict", "正在生成回复，请先停止当前回复");
                if (_compacting) throw new ChatSessionException("conflict", "正在压缩上下文，请稍候再发送");
                if (_rollingBack) throw new ChatSessionException("conflict", "正在回滚会话，请稍候再发送");

                // 附件气泡列出文件名；发给模型的正文统一附加 @绝对路径
                var attachmentLines = string.Join("\n", selected.Select(a => $"[附件] {a.Name}"));
                displayText = text.Length == 0
                    ? attachmentLines
                    : selected.Count == 0
                        ? text
                        : $"{text}\n{attachmentLines}";

                turnTime = DateTimeOffset.Now;
                var userMessage = NewMessage(ChatMessageKinds.User, displayText, time: turnTime);
                _messages.Add(userMessage);

                // 选中的附件随消息消费；未选中的（理论上页面上没有）继续留在草稿区
                var ids = selected.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
                _attachments.RemoveAll(a => ids.Contains(a.Id));
                _draft = string.Empty;
                MaybeUpdateTitleLocked(text);

                var pathReferences = selected.Select(a => $"@{a.Path}");
                requestText = string.Join("\n", new[] { text }.Concat(pathReferences).Where(line => line.Length > 0));

                BeginTurnLocked();
                EmitLocked(new ChatOpMessageAdd(userMessage.ToState()));
                EmitLocked(new ChatOpAttachments(SnapshotAttachmentsLocked()));
            }

            _statistics.AddConversation();
            StartTurn(model, requestText, displayText, isPlatformNotice: false, turnTime);
            RaiseSummary();
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>排入一轮由桌宠自主发起的对话（平台消息 / 定时任务 / 戳一戳 / 摸头）。</summary>
    public Task EnqueueSystemTurnAsync(string prompt, string display, bool isPlatformNotice)
    {
        if (_disposed) return Task.CompletedTask;

        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
            if (_pendingTurns.Count >= MaxPendingTurns)
            {
                var oldest = _pendingTurns.Dequeue();
                prompt = $"{oldest.Prompt}\n{prompt}";
                display = $"{oldest.Display}\n{display}";
            }

            _pendingTurns.Enqueue(new PendingTurn(prompt, display, isPlatformNotice));
        }

        StartPendingTurns();
        return Task.CompletedTask;
    }

    /// <summary>戳一戳：系统消息 + 自主回应。</summary>
    public Task WakeByPokeAsync() => EnqueueSystemTurnAsync(
        $"{SystemInfoOpen}用户戳了你一下。{SystemInfoClose}", "👉 你被戳了一下，回应一下吧。", isPlatformNotice: true);

    /// <summary>摸摸头：系统消息 + 自主回应。</summary>
    public Task WakeByHeadPatAsync() => EnqueueSystemTurnAsync(
        $"{SystemInfoOpen}用户摸了摸你的头。{SystemInfoClose}", "🖐 摸摸头", isPlatformNotice: true);

    /// <summary>是否正在压缩上下文（压缩期间没有活动 turn，`/stop` 与界面据此区分状态）。</summary>
    public bool Compacting
    {
        get
        {
            lock (_gate) return _compacting;
        }
    }

    /// <summary>停止当前生成，或中断正在进行的上下文压缩。</summary>
    public Task StopAsync()
    {
        lock (_gate)
        {
            _cts?.Cancel();
            _compactCts?.Cancel();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 追加一条界面提示气泡（命令的执行结果等）：只出现在当前会话的可见消息里，
    /// 不写进模型上下文，也不改标题。
    /// 注意这些气泡**不落盘**：页面刷新后仍在（会话还在内存里），但会话关闭 / 空闲卸载
    /// 或应用重启后就不会再出现（历史只保存用户/助手消息）。
    /// </summary>
    public Task AddNoticeAsync(string text, string? rawText = null) =>
        AppendBubbleAsync(ChatMessageKinds.Notice, text, rawText: rawText);

    /// <summary>
    /// 追加一条轮内过程提示（自动压缩等内部进度）：属于本轮过程，界面折叠过程时一并收起，
    /// 不像 <see cref="AddNoticeAsync" /> 那样独立成轮。
    /// </summary>
    public Task AddProgressAsync(string text) =>
        AppendBubbleAsync(ChatMessageKinds.Progress, text);

    /// <summary>
    /// 追加一条「上下文摘要」气泡：压缩成功后把模型写出的摘要正文摊在对话里，
    /// 让用户看得见较早的对话被折叠成了什么（正文是 Markdown，由界面渲染）。
    /// 与提示气泡一样不落盘、不进模型上下文；摘要本身另外写进 summary.md，重启后仍会挂回历史。
    /// </summary>
    public Task AddSummaryAsync(string summary) =>
        string.IsNullOrWhiteSpace(summary)
            ? Task.CompletedTask
            : AppendBubbleAsync(ChatMessageKinds.Summary, summary.Trim(), expanded: true);

    private Task AppendBubbleAsync(string kind, string text, bool? expanded = null, string? rawText = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return Task.CompletedTask;

        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
            var message = NewMessage(kind, text, expanded: expanded, rawText: rawText);

            // 自动压缩发生在本轮助手占位气泡创建之后：提示 / 摘要气泡要插在尚未输出的占位气泡前，
            // 否则回复会写到它们上面的气泡里，压缩气泡看起来就「钉」在列表底部。
            if (_reply is { } reply
                && reply.Text.Length == 0
                && _messages.Count > 0
                && ReferenceEquals(_messages[^1], reply))
            {
                var index = _messages.Count - 1;
                _messages.Insert(index, message);
                EmitLocked(new ChatOpMessageInsert(index, message.ToState(), reply.Id));
            }
            else
            {
                _messages.Add(message);
                EmitLocked(new ChatOpMessageAdd(message.ToState()));
            }
        }

        RaiseSummary();
        return Task.CompletedTask;
    }


    private readonly record struct PendingTurn(string Prompt, string Display, bool IsPlatformNotice);

    private sealed record AttachmentEntry(
        string Id,
        string Name,
        string Path,
        bool IsImage,
        byte[]? Data,
        long? Size)
    {
        public ChatAttachmentState ToState() => new(Id, Name, Path, IsImage, null, Size);
    }

    private sealed class MessageState
    {
        public required string Id { get; init; }

        public required string Kind { get; set; }

        public required string Text { get; set; }

        public DateTimeOffset Time { get; init; }

        public bool? Expanded { get; set; }

        public bool? Pending { get; set; }

        public bool? ReasoningDone { get; set; }

        public ChatToolState? Tool { get; set; }

        public ChatUsageState? Usage { get; set; }

        public ChatAttachmentState? Attachment { get; set; }

        public ChatApprovalState? Approval { get; set; }

        /// <summary>展示文本背后的原始内容；界面据此提供「查看原文」。</summary>
        public string? RawText { get; set; }

        public void Apply(ChatMessagePatch patch)
        {
            if (patch.Kind is not null) Kind = patch.Kind;
            if (patch.Text is not null) Text = patch.Text;
            if (patch.Expanded is { } expanded) Expanded = expanded;
            if (patch.Pending is { } pending) Pending = pending;
            if (patch.ReasoningDone is { } reasoningDone) ReasoningDone = reasoningDone;
            if (patch.Tool is not null) Tool = patch.Tool;
            if (patch.Usage is not null) Usage = patch.Usage;
            if (patch.Attachment is not null) Attachment = patch.Attachment;
            if (patch.Approval is not null) Approval = patch.Approval;
        }

        public ChatMessageState ToState() => new(
            Id,
            Kind,
            Text,
            Time,
            Expanded,
            Pending,
            ReasoningDone,
            Tool,
            Usage,
            Attachment,
            Approval,
            RawText);
    }
}