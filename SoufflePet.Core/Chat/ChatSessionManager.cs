// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Serilog;

namespace SoufflePet.Core.Chat;

/// <summary>
/// 会话工厂：把无 UI 的会话状态机与 Core 服务装配到一起。每个会话独立对话文件与窗口状态，
/// 用户档案（memory.json）在所有会话之间共享。
/// </summary>
public sealed class ChatSessionFactory(
    SouffleSettings settings,
    ILlmChatService llm,
    PluginUiService pluginUi,
    ChatFileService files,
    IStatisticsService statistics,
    IPluginService? plugins = null)
{
    internal ChatSession Create(SessionRecord record, ChatSessionStore store) => new(
        record.Id,
        store.ResolveSessionDirectory(record.Id, record.WorkspacePath),
        record.Title,
        record.WorkspacePath,
        record.ModelKey,
        settings,
        llm,
        pluginUi,
        files,
        statistics,
        // 草稿切换工作区时只需要换落盘目标；已落盘会话始终指向自己现有的目录
        workspacePath => store.ResolveSessionDirectory(record.Id, workspacePath),
        plugins,
        record.ParentSessionId);

    internal IPluginService? Plugins => plugins;
}

/// <summary>
/// 多会话管理：按工作区分组的会话元数据（每个会话目录一个 meta.json）、新建/打开/重命名/删除/搜索，并把所有会话的事件汇聚成一个出口。
/// 打开会话不阻塞 UI（读取历史放到线程池）；活动会话在构造时同步预载，保证首个快照就有内容。
/// </summary>
public sealed partial class ChatSessionManager : IAsyncDisposable, IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<ChatSessionManager>();
    private const string PlatformInboxTitle = DedicatedSessionTitles.PlatformInbox;

    private readonly Lock _gate = new();
    /// <summary>会话元数据落盘串行化：同一会话并发表述时只留最后一次（新的）写入，锁顺序固定为 _saveGate → _gate。</summary>
    private readonly Lock _saveGate = new();
    private readonly ChatSessionStore _store;
    private readonly ChatSessionFactory _factory;
    private readonly SouffleSettings _settings;
    private readonly IPluginService? _plugins;
    private readonly Dictionary<string, ChatSession> _open = new(StringComparer.Ordinal);
    private readonly List<SessionRecord> _records;

    /// <summary>非活动会话闲置多久后卸载，释放内存；历史仍在磁盘，重新打开即可恢复。</summary>
    private static readonly TimeSpan DefaultIdleUnloadTimeout = TimeSpan.FromMinutes(10);
    private readonly TimeSpan _idleUnloadTimeout;
    private readonly Timer? _idleTimer;

    /// <summary>
    /// 草稿会话 id：已创建但还没有发出任何消息。它们留在 <see cref="_records" /> 里以便
    /// 重命名/打开，但既不写会话元数据，也不出现在侧栏列表，首条消息发出后才转正。
    /// </summary>
    private readonly HashSet<string> _drafts = new(StringComparer.Ordinal);

    private string? _activeId;
    private bool _disposed;

    public ChatSessionManager(SouffleSettings settings, ChatSessionFactory factory)
        : this(settings, factory, ChatSessionStore.CreateDefault())
    {
    }

    internal ChatSessionManager(SouffleSettings settings, ChatSessionFactory factory, ChatSessionStore store,
        TimeSpan? idleUnloadTimeout = null)
    {
        _settings = settings;
        _factory = factory;
        _store = store;
        _plugins = factory.Plugins;

        // 闲置卸载：定期扫描已打开会话，关闭既非活动又长时间没有交互的实例
        _idleUnloadTimeout = idleUnloadTimeout ?? DefaultIdleUnloadTimeout;
        var sweepInterval = TimeSpan.FromTicks(Math.Clamp(
            _idleUnloadTimeout.Ticks / 2,
            TimeSpan.FromSeconds(1).Ticks,
            TimeSpan.FromMinutes(1).Ticks));
        _idleTimer = new Timer(OnIdleTimerTick, null, sweepInterval, sweepInterval);

        // 扫描各会话目录的 meta.json 还原记录：只读，不创建目录、不回写任何文件
        _records = _store.LoadSessions().ToList();

        if (_records.Count == 0)
        {
            // 首次启动 / 所有会话都被删掉：先只开一个内存草稿，等第一条消息再落盘
            var draft = CreateAsync(null, CancellationToken.None).GetAwaiter().GetResult();
            _open.TryGetValue(draft.Id, out var draftSession);
            draftSession?.Activate();
            Logger.Information("no persisted sessions; draft created id={Id}", draft.Id);
            return;
        }

        // 活动会话优先沿用界面上次停留的会话；没有记录时取最近更新的普通会话（子会话不作为默认入口）
        var roots = _records.Where(record => record.ParentSessionId is null).ToList();
        if (roots.Count == 0) roots = _records;
        var preferred = !string.IsNullOrWhiteSpace(settings.UiLastSessionId)
            && _records.Any(record => string.Equals(record.Id, settings.UiLastSessionId, StringComparison.Ordinal))
                ? settings.UiLastSessionId
                : roots.OrderByDescending(record => record.UpdatedAt).First().Id;

        _activeId = _records.Any(record => string.Equals(record.Id, preferred, StringComparison.Ordinal))
            ? preferred
            : roots.OrderByDescending(record => record.UpdatedAt).First().Id;

        // 首个快照必须有聊天内容：活动会话在构造期同步预载（只读一次最近窗口）
        var active = OpenCore(_activeId!);
        active?.Activate();
        PersistActive();
    }

    public string Root => _store.Root;

    public string? ActiveSessionId
    {
        get
        {
            lock (_gate) return _activeId;
        }
    }

    public IReadOnlyList<SessionRecord> Sessions
    {
        get
        {
            lock (_gate) return PersistedLocked();
        }
    }

    /// <summary>是否存在该 id 的会话（含尚未落盘的草稿）；设置页据此校验定时任务投递目标。</summary>
    public bool ContainsSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        lock (_gate) return _records.Any(record => string.Equals(record.Id, sessionId, StringComparison.Ordinal));
    }

    /// <summary>已落盘会话（草稿不出现在侧栏/搜索结果里）。</summary>
    private List<SessionRecord> PersistedLocked() =>
        [.. _records.Where(record => !_drafts.Contains(record.Id))];

    /// <summary>当前活动会话；第一个快照与没有指定 sessionId 的命令都用它。</summary>
    public ChatSession? ActiveSession
    {
        get
        {
            string? id;
            lock (_gate)
            {
                if (_activeId is not null && _open.TryGetValue(_activeId, out var session)) return session;
                id = _activeId;
            }

            return id is null ? null : OpenCore(id);
        }
    }

    /// <summary>当前正在生成回复的会话 id 快照，供侧栏显示加载图标。</summary>
    public HashSet<string> GeneratingSessionIds()
    {
        lock (_gate)
        {
            return _open
                .Where(pair => pair.Value.IsGenerating)
                .Select(pair => pair.Key)
                .ToHashSet(StringComparer.Ordinal);
        }
    }

    /// <summary>正卡在提问或插件 UI 上等用户处理的会话；子代理会话的提示不在当前页面，界面据此提醒。</summary>
    public HashSet<string> WaitingForUserSessionIds()
    {
        lock (_gate)
        {
            return _open
                .Where(pair => pair.Value.IsWaitingForUser)
                .Select(pair => pair.Key)
                .ToHashSet(StringComparer.Ordinal);
        }
    }

    public event Action<ChatOpBatch>? OpsProduced;

    public event Action<ChatSessionListPayload>? SessionsChanged;

}