// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Serilog;

namespace SoufflePet.Core.Services.Memory;

/// <summary>恢复界面用的一轮历史对话；工具记录的 CallId / ToolName / Arguments / Result 用于重建请求上下文。</summary>
public readonly record struct MemoryTurn(
    DateTimeOffset Time,
    string Role,
    string Text,
    string? CallId = null,
    string? ToolName = null,
    string? Arguments = null,
    string? Result = null,
    string? Reasoning = null,
    string? Display = null,
    bool IsPlatformNotice = false,
    string? RequestText = null,
    long? InputTokens = null,
    long? OutputTokens = null,
    long? CachedInputTokens = null,
    string? Model = null,
    string? Label = null,
    IReadOnlyList<ChatFileDiffState>? Diffs = null,
    ChatToolRefState? Ref = null);

/// <summary>截断对话的结果：删除的记录数、目标轮用户文本（回填草稿）、是否未找到与截断后剩余的用户轮数。</summary>
public readonly record struct MemoryCutResult(
    int RemovedCount,
    string? UserText,
    bool NotFound,
    int RemainingUserTurns = 0);

/// <summary>
/// 长期记忆：对话落盘与用户档案。
/// 用户级数据统一保存在 <c>~/.souffle</c> 下（不随安装目录变化）：
/// 会话目录里的 conversation.jsonl 记录每轮问答与工具调用，memory.json 保存模型用 remember 写入的事实。
/// </summary>
public sealed partial class ChatMemory
{
    /// <summary>用户角色。</summary>
    public const string UserRole = "user";

    /// <summary>助手角色。</summary>
    public const string AssistantRole = "assistant";

    /// <summary>工具调用记录（参与检索；启动时按标准 tool 消息重建请求上下文）。</summary>
    public const string ToolRole = "tool";

    /// <summary>内存里保留的最大历史轮数，也是启动时读取的行数。</summary>
    private const int MaxTurnsInMemory = 2000;

    /// <summary>档案条数上限，超出丢弃最久未更新的。</summary>
    private const int MaxProfileEntries = 30;

    private static readonly ILogger Logger = Log.ForContext<ChatMemory>();

    private readonly Lock _gate = new();
    private readonly SouffleSettings _settings;
    private string _root;
    private string _conversationsPath;
    private string _profilePath;
    private string _summaryPath;
    private readonly List<Turn> _turns = [];
    private List<MemoryEntry> _profile = [];
    private int _windowTurns;
    private string? _summary;
    private int? _summaryCoveredTurns;
    private int? _contextInputTokens;
    private int? _contextEstimateAtCount;
    /// <summary>与实测值同源的上下文分项（落盘在 state.json）：重启后据此恢复「上下文构成」。</summary>
    private IReadOnlyList<PromptPart>? _contextParts;

    /// <summary>
    /// 用户级数据根目录：默认 <c>%USERPROFILE%\.souffle</c>。
    /// 统一由 <see cref="SoufflePaths.Root"/> 提供，支持 <c>SOUFFLEPET_DATA_DIR</c> 重定向。
    /// </summary>
    public static string SouffleHome => SoufflePaths.Root;

    public ChatMemory(SouffleSettings settings)
        : this(settings, SouffleHome, "conversations.jsonl", SoufflePaths.MemoryFile)
    {
    }

    /// <summary>测试用：把会话/档案/窗口状态写到指定根目录，避免污染用户数据。</summary>
    internal ChatMemory(SouffleSettings settings, string root)
        : this(settings, root, "conversations.jsonl", Path.Combine(root, "memory.json"))
    {
    }

    /// <summary>
    /// 会话级记忆：对话文件放在会话目录里（默认 conversation.jsonl），档案仍指向全局 memory.json，
    /// 这样每个会话有独立上下文，而 remember 写入的长期档案对所有会话共享。
    /// </summary>
    internal ChatMemory(SouffleSettings settings, string root, string conversationFileName, string profilePath)
    {
        _settings = settings;

        // 目录按需创建：草稿会话在发出第一条消息前不应该在磁盘上留下任何东西。
        _root = root;
        _conversationsPath = Path.Combine(root, conversationFileName);
        _profilePath = profilePath;
        _summaryPath = Path.Combine(root, "summary.md");

        LoadProfile();
        LoadTurns();
        LoadState();
        LoadSummary();
    }

    /// <summary>会话目录：conversation.jsonl / state.json / summary.md / diffs / checkpoints / tool-results 都在这里。</summary>
    public string SessionDirectory => _root;

    /// <summary>会话目录；首次写入时才真正创建（草稿会话保持在纯内存状态）。</summary>
    private void EnsureDirectory()
    {
        try
        {
            if (!Directory.Exists(_root)) Directory.CreateDirectory(_root);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "create session directory failed path={Path}", _root);
        }
    }

    /// <summary>
    /// 把之后的落盘指向新的会话目录（草稿切换工作区时用）。
    /// 只改写入目标，不搬动已有文件：草稿还没有落盘内容。
    /// </summary>
    public void Repoint(string root)
    {
        string target;
        try
        {
            target = Path.GetFullPath(root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        lock (_gate)
        {
            if (string.Equals(_root, target, StringComparison.OrdinalIgnoreCase)) return;
            _root = target;
            _conversationsPath = Path.Combine(target, Path.GetFileName(_conversationsPath));
            _summaryPath = Path.Combine(target, "summary.md");
        }
    }

    /// <summary>记忆总开关（设置里可关掉注入，已落盘的内容保留）。</summary>
    private bool Enabled => _settings.ChatMemoryEnabled;

    /// <summary>长期记忆文件位置（~/.souffle/memory.json），供设置页展示。</summary>
    public string ProfilePath => _profilePath;

    /// <summary>
    /// 读取长期记忆条目（按更新时间倒序）。先刷新磁盘，保证多会话写入后设置页看到最新内容。
    /// </summary>
    public IReadOnlyList<MemoryEntry> ProfileEntries()
    {
        lock (_gate)
        {
            ReloadProfileFromDisk();
            return [.. _profile.OrderByDescending(e => e.UpdatedAt).Select(CloneEntry)];
        }
    }

    /// <summary>
    /// 设置页写入一条记忆：按 key 覆盖。<paramref name="previousKey" /> 用于改名——
    /// 与原键不同时会先删掉旧条目。与 remember 工具不同，这里不受「长期记忆已关闭」限制，
    /// 用户显式编辑始终落盘；记忆关闭只影响是否注入提示词。
    /// </summary>
    public MemoryEntry UpsertProfileEntry(string key, string value, string? previousKey = null)
    {
        key = key.Trim();
        value = value.Trim();
        var renamedFrom = previousKey?.Trim() ?? string.Empty;
        if (key.Length == 0) throw new ArgumentException("记忆的键不能为空。", nameof(key));
        if (value.Length == 0) throw new ArgumentException("记忆的内容不能为空。", nameof(value));
        if (key.Length > 30) key = key[..30];
        const int maxValueLen = 500;
        if (value.Length > maxValueLen) value = value[..maxValueLen];

        lock (_gate)
        {
            ReloadProfileFromDisk();
            var renamed = renamedFrom.Length > 0
                          && !string.Equals(renamedFrom, key, StringComparison.OrdinalIgnoreCase);
            if (renamed)
                _profile.RemoveAll(e => string.Equals(e.Key, renamedFrom, StringComparison.OrdinalIgnoreCase));

            var entry = _profile.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                entry = new MemoryEntry { Key = key };
                _profile.Add(entry);
            }

            entry.Value = value;
            entry.UpdatedAt = DateTimeOffset.Now;
            // 改名时必须把旧键排除在合并之外，否则磁盘上的旧条目会被原样合并回来。
            SaveProfile(merge: true, excludeKeys: renamed ? [renamedFrom] : null);
            return CloneEntry(entry);
        }
    }

    /// <summary>删除一条长期记忆；不存在时返回 false（删除是幂等的，不算错误）。</summary>
    public bool DeleteProfileEntry(string key)
    {
        key = key.Trim();
        if (key.Length == 0) return false;

        lock (_gate)
        {
            ReloadProfileFromDisk();
            if (_profile.RemoveAll(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase)) == 0)
                return false;
            SaveProfile(merge: false);
            return true;
        }
    }

    /// <summary>清空全部长期记忆。</summary>
    public void ClearProfile()
    {
        lock (_gate)
        {
            _profile = [];
            SaveProfile(merge: false);
        }
    }

    /// <summary>重新从磁盘读取档案，覆盖内存缓存；设置页编辑后让注入提示词立即用上新内容。</summary>
    private void ReloadProfileFromDisk()
    {
        _profile = [];
        LoadProfile();
    }

    private void TrimProfile()
    {
        if (_profile.Count <= MaxProfileEntries) return;
        _profile = _profile
            .OrderByDescending(e => e.UpdatedAt)
            .Take(MaxProfileEntries)
            .ToList();
    }

    private static MemoryEntry CloneEntry(MemoryEntry entry) => new()
    {
        Key = entry.Key,
        Value = entry.Value,
        UpdatedAt = entry.UpdatedAt,
    };

    /// <summary>落盘用的单轮记录。</summary>
    private sealed class Turn
    {
        public DateTimeOffset Time { get; set; }

        public string Role { get; set; } = "user";

        public string Text { get; set; } = string.Empty;

        /// <summary>真正发给模型的正文（含附加的当前时间等上下文）；为空时回退到 <see cref="Text" />。</summary>
        public string? RequestText { get; set; }

        /// <summary>本轮 token 用量：输入（仅记录在本轮最后一条助手消息上，用于重启后恢复气泡底部的用量文案）。</summary>
        public long? InputTokens { get; set; }

        /// <summary>本轮 token 用量：输出。</summary>
        public long? OutputTokens { get; set; }

        /// <summary>本轮 token 用量：缓存命中。</summary>
        public long? CachedInputTokens { get; set; }

        /// <summary>本轮使用的模型（提供方/模型），供气泡的用量浮窗恢复。</summary>
        public string? Model { get; set; }

        /// <summary>工具调用的 id（仅 tool 记录）。</summary>
        public string? CallId { get; set; }

        /// <summary>工具名（仅 tool 记录）。</summary>
        public string? ToolName { get; set; }

        /// <summary>工具参数 JSON（仅 tool 记录）。</summary>
        public string? Arguments { get; set; }

        /// <summary>工具完整结果（仅 tool 记录）；结果来自文件内容时这里为空，正文按 <see cref="Ref" /> 重读。</summary>
        public string? Result { get; set; }

        /// <summary>
        /// 结果正文所在文件的引用（仅 tool 记录）：read_file 的正文不另存一份，
        /// 重启恢复请求历史时按引用重读，文件已改动则返回「无法还原」提示。
        /// </summary>
        public ChatToolRefState? Ref { get; set; }

        /// <summary>工具气泡标题（仅 tool 记录），如「运行命令 · npm test」。</summary>
        public string? Label { get; set; }

        /// <summary>
        /// 工具编辑文件产生的差异文件（仅 tool 记录），位于会话目录的 <c>diffs/</c> 下。
        /// JSONL 只存文件名，完整 hunk 单独落盘，避免会话文件随编辑次数膨胀。
        /// </summary>
        public string? DiffFile { get; set; }

        /// <summary>该轮的思考内容（reasoning_content），用于请求时原样回传给推理模型。</summary>
        public string? Reasoning { get; set; }

        /// <summary>界面上展示的文本；与发给模型的 Text 不同时使用（例如平台消息的紧凑摘要）。</summary>
        public string? Display { get; set; }

        /// <summary>该条是否为平台消息。与 <see cref="Display" /> 相互独立：Display 只表示展示文本不同。</summary>
        public bool IsPlatformNotice { get; set; }
    }
}