// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;
using Serilog;

namespace SoufflePet.Core.Conversation;

/// <summary>
/// 单个会话的对话记录存储（<c>conversation.jsonl</c> + <c>diffs/</c>）：
/// 追加、分页读取、按时间截断。它是对话记录的唯一事实源，不持有任何上下文策略或界面状态。
/// 目录按需创建：草稿会话在发出第一条消息前不落任何东西。
/// </summary>
public sealed class TranscriptStore
{
    /// <summary>单次读取/缓存的轮次记录上限：启动恢复、翻页与尾部缓存共用。</summary>
    public const int MaxTurnsInMemory = 2000;

    private static readonly ILogger Logger = Log.ForContext<TranscriptStore>();

    private readonly Lock _gate = new();
    private string _root;
    private string _conversationsPath;
    private readonly List<Turn> _turns = [];
    private (int MessageCount, string? LastUserText)? _summaryCache;

    /// <param name="sessionDirectory">会话目录（conversation.jsonl / diffs 都在这里）。</param>
    /// <param name="conversationFileName">对话文件名，默认 <c>conversation.jsonl</c>。</param>
    public TranscriptStore(string sessionDirectory, string conversationFileName = "conversation.jsonl")
    {
        _root = Path.GetFullPath(sessionDirectory);
        _conversationsPath = Path.Combine(_root, conversationFileName);
    }

    /// <summary>会话目录。</summary>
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
        }
    }

    // ===== 写入 =====

    /// <summary>
    /// 追加一条记录并落盘；role 为 user / assistant / tool。
    /// tool 记录额外保存调用信息（CallId、工具名、参数、完整结果），供启动时重建请求上下文。
    /// requestText 是真正发给模型的正文（含附加的当前时间等上下文）；与展示用的 text 分开保存，
    /// 重启后按它重建请求历史，第一次请求才能接上上一轮的前缀缓存。
    /// inputTokens / outputTokens / cachedInputTokens 是本轮 token 用量（只记在最后一条助手消息上），
    /// 重启后据此恢复气泡底部的用量文案。
    /// </summary>
    public void AddTurn(
        string role,
        string text,
        string? callId = null,
        string? toolName = null,
        string? arguments = null,
        string? result = null,
        string? reasoning = null,
        string? display = null,
        bool isPlatformNotice = false,
        string? requestText = null,
        long? inputTokens = null,
        long? outputTokens = null,
        long? cachedInputTokens = null,
        string? model = null,
        string? toolLabel = null,
        IReadOnlyList<ChatFileDiffState>? diffs = null,
        ChatToolRefState? reference = null,
        DateTimeOffset? time = null)
    {
        // 正文统一去空白：纯空白视作无正文，只有存在思考内容时才继续落库
        text = text.Trim();
        if (text.Length == 0 && string.IsNullOrWhiteSpace(reasoning)) return;

        var turn = new Turn
        {
            Time = time ?? DateTimeOffset.Now,
            Role = role,
            Text = text,
            RequestText = string.IsNullOrWhiteSpace(requestText) ? null : requestText,
            CallId = callId,
            ToolName = toolName,
            Arguments = arguments,
            Result = result,
            Reasoning = string.IsNullOrWhiteSpace(reasoning) ? null : reasoning.Trim(),
            Display = string.IsNullOrWhiteSpace(display) ? null : display.Trim(),
            IsPlatformNotice = isPlatformNotice,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            CachedInputTokens = cachedInputTokens,
            Model = string.IsNullOrWhiteSpace(model) ? null : model,
            Label = string.IsNullOrWhiteSpace(toolLabel) ? null : toolLabel.Trim(),
            Ref = reference,
        };
        lock (_gate)
        {
            // 完整 diff 单独存文件：JSONL 只留引用，避免多次编辑后会话文件膨胀、拖慢启动
            if (diffs is { Count: > 0 }) turn.DiffFile = SaveDiffFileLocked(diffs);

            _turns.Add(turn);
            if (_turns.Count > MaxTurnsInMemory)
                _turns.RemoveRange(0, _turns.Count - MaxTurnsInMemory);

            try
            {
                EnsureDirectory();
                SouffleFileIo.AppendLine(
                    _conversationsPath,
                    JsonSerializer.Serialize(turn, SouffleJson.LinePascal));
                if (_summaryCache is { } cached)
                {
                    _summaryCache = (cached.MessageCount + 1,
                        IsUserRole(turn.Role) ? turn.Display ?? turn.Text : cached.LastUserText);
                }
            }
            catch (Exception ex)
            {
                _summaryCache = null;
                Logger.Warning(ex, "append conversation failed");
            }
        }
    }

    /// <summary>
    /// 把本轮用量补记到本轮最近一条助手记录上：本轮只以工具调用收尾、没有正文可落库时使用，
    /// 避免已经花掉的 token 在对话记录里留空（重启后气泡下方的用量胶囊也据此恢复）。
    /// since 是本轮开始时间，用来把范围限定在本轮；本轮没有助手正文（只有工具记录）时退而记在本轮最后一条记录上。
    /// </summary>
    public void AttachUsageToLastTurn(
        DateTimeOffset since, long inputTokens, long outputTokens, long cachedInputTokens, string? model)
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_conversationsPath)) return;

                var lines = File.ReadAllLines(_conversationsPath);
                var parsed = new List<Turn?>(lines.Length);
                var assistantIndex = -1;
                var lastIndex = -1;
                for (var i = 0; i < lines.Length; i++)
                {
                    Turn? turn = null;
                    if (!string.IsNullOrWhiteSpace(lines[i]))
                    {
                        try
                        {
                            turn = JsonSerializer.Deserialize<Turn>(lines[i], SouffleJson.LinePascal);
                        }
                        catch (JsonException)
                        {
                            // 损坏行原样保留，不参与匹配
                        }
                    }

                    parsed.Add(turn);
                    if (turn is null || turn.Time < since) continue;
                    lastIndex = i;
                    if (!IsUserRole(turn.Role) && !IsToolRole(turn.Role)) assistantIndex = i;
                }

                // 优先挂到最近一条助手正文（用量胶囊就在它下方），只有工具记录时退而挂到本轮最后一条
                var targetIndex = assistantIndex >= 0 ? assistantIndex : lastIndex;
                if (targetIndex < 0 || parsed[targetIndex] is not { } target) return;

                target.InputTokens = inputTokens;
                target.OutputTokens = outputTokens;
                target.CachedInputTokens = cachedInputTokens;
                target.Model = string.IsNullOrWhiteSpace(model) ? null : model;
                lines[targetIndex] = JsonSerializer.Serialize(target, SouffleJson.LinePascal);
                var content = string.Join(Environment.NewLine, lines) + Environment.NewLine;
                // 只改这一条并原子重写：不再依赖内存缓存与文件行号对齐，也不会写坏半个文件
                SouffleFileIo.WriteAtomic(_conversationsPath, content);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warning(ex, "attach usage to conversation failed");
            }
        }
    }

    /// <summary>
    /// 删除 <paramref name="turnTime" /> 那一轮用户提问及其后的全部记录（含工具记录与 diff 文件），
    /// 原子重写 <c>conversation.jsonl</c> 并同步内存缓存。
    /// 只按用户消息时间做精确匹配（DateTimeOffset 按 UTC 瞬间比较），找不到时 <see cref="TranscriptCutResult.NotFound" /> 为 true。
    /// </summary>
    public TranscriptCutResult CutFromTime(DateTimeOffset turnTime)
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_conversationsPath)) return new TranscriptCutResult(0, null, true);

                var lines = File.ReadAllLines(_conversationsPath);
                var turns = new List<Turn?>(lines.Length);
                var cutIndex = -1;
                for (var i = 0; i < lines.Length; i++)
                {
                    Turn? turn = null;
                    if (!string.IsNullOrWhiteSpace(lines[i]))
                    {
                        try
                        {
                            turn = JsonSerializer.Deserialize<Turn>(lines[i], SouffleJson.LinePascal);
                        }
                        catch (JsonException)
                        {
                            // 损坏行原样保留，不让它影响截断定位
                        }
                    }

                    turns.Add(turn);
                    if (cutIndex < 0 && turn is not null && IsUserRole(turn.Role) && turn.Time == turnTime)
                        cutIndex = i;
                }

                if (cutIndex < 0) return new TranscriptCutResult(0, null, true);

                var userText = turns[cutIndex]?.Display ?? turns[cutIndex]?.Text;
                var removed = 0;
                var diffFiles = new List<string>();
                for (var i = cutIndex; i < turns.Count; i++)
                {
                    if (turns[i] is not { } turn) continue;
                    removed++;
                    if (turn.DiffFile is { Length: > 0 } probe) diffFiles.Add(probe);
                }

                var kept = lines.Take(cutIndex).Where(line => !string.IsNullOrWhiteSpace(line)).ToList();
                var content = kept.Count == 0 ? string.Empty : string.Join(Environment.NewLine, kept) + Environment.NewLine;
                SouffleFileIo.WriteAtomic(_conversationsPath, content);
                _turns.Clear();
                _summaryCache = null;

                // 对话文件已成功重写后再删 diff：写失败时不会留下“diff 已删、对话未截断”的状态
                foreach (var file in diffFiles) DeleteDiffFileLocked(file);
                var remainingUserTurns = turns.Take(cutIndex)
                    .Count(turn => turn is not null && IsUserRole(turn.Role));
                return new TranscriptCutResult(removed, userText, false, remainingUserTurns);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warning(ex, "cut conversation from turn failed turnTime={TurnTime}", turnTime);
                return new TranscriptCutResult(0, null, true);
            }
        }
    }

    // ===== 读取 =====

    /// <summary>
    /// 对话记录的消息数与最后一条用户消息展示文本，供会话索引使用：
    /// 只统计落盘记录，不含 notice / progress / summary 等临时界面气泡。
    /// </summary>
    public (int MessageCount, string? LastUserText) GetSummary()
    {
        lock (_gate)
        {
            if (_summaryCache is { } cached) return cached;

            var count = 0;
            string? lastUser = null;
            foreach (var turn in ReadTurnLines())
            {
                count++;
                if (IsUserRole(turn.Role)) lastUser = turn.Display ?? turn.Text;
            }

            _summaryCache = (count, lastUser);
            return _summaryCache.Value;
        }
    }

    /// <summary>
    /// 读取指定时间范围内的对话记录；includeTools 为 true 时一并返回工具调用记录。
    /// 时间区间为 [start, end)。
    /// </summary>
    public IReadOnlyList<TranscriptEntry> TurnsBetween(
        DateTimeOffset start,
        DateTimeOffset end,
        bool includeTools = false)
    {
        lock (_gate)
        {
            return
            [
                .. ReadTurnLines()
                    .Where(turn => turn.Time >= start && turn.Time < end)
                    .Where(turn => includeTools || !IsToolRole(turn.Role))
                    .Select(ToEntry)
            ];
        }
    }

    /// <summary>
    /// 最近若干轮对话（用于界面恢复）；includeTools 为 true 时一并返回工具调用记录。
    /// 一轮以用户提问为边界，包含该提问及其后的助手回复与工具记录；不足 maxTurns 轮时返回全部。
    /// </summary>
    public IReadOnlyList<TranscriptEntry> RecentTurns(int maxTurns, bool includeTools = false)
    {
        var page = ReadRecentTurns(maxTurns, MaxTurnsInMemory, includeTools);
        Logger.Debug("recent turns requested={Max} returned={Count}", maxTurns, page.Turns.Count);
        return page.Turns;
    }

    /// <summary>
    /// 读取最近 <paramref name="maxUserTurns" /> 个用户轮（不足时返回全部），
    /// 并额外用 <paramref name="maxEntries" /> 限制条目数，避免工具链特别长的轮次撑爆内存。
    /// </summary>
    public TranscriptPage ReadRecentTurns(
        int maxUserTurns,
        int maxEntries,
        bool includeTools = true,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (maxEntries <= 0) return new TranscriptPage([], false);
            if (maxUserTurns <= 0) return new TranscriptPage([], false);

            var window = new List<Turn>();
            var hasMore = false;
            foreach (var turn in ReadTurnLines(cancellationToken))
            {
                window.Add(turn);
                while (window.Count > maxEntries)
                {
                    window.RemoveAt(0);
                    hasMore = true;
                }
            }

            // 按用户轮截断：从队首删到刚移除一个用户轮，保证一页从提问开始
            var userTurns = window.Count(turn => IsUserRole(turn.Role));
            while (userTurns > maxUserTurns && window.Count > 0)
            {
                var removedUser = IsUserRole(window[0].Role);
                window.RemoveAt(0);
                hasMore = true;
                if (removedUser) userTurns--;
            }

            // 条目上限可能把一轮截成半截：页内还有别的提问时继续裁到用户轮边界
            while (window.Count > 1
                   && !IsUserRole(window[0].Role)
                   && window.Skip(1).Any(turn => IsUserRole(turn.Role)))
            {
                window.RemoveAt(0);
                hasMore = true;
            }

            return new TranscriptPage(Project(window, includeTools), hasMore);
        }
    }

    /// <summary>
    /// 读取 <paramref name="cursor" /> 之前最近的一页轮次记录，页首对齐到用户轮。
    /// <see cref="TranscriptPage.HasMore" /> 表示该页之外是否还有更早记录。
    /// </summary>
    public TranscriptPage ReadTurnsBefore(
        DateTimeOffset cursor,
        int maxEntries,
        bool includeTools = true,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (maxEntries <= 0) return new TranscriptPage([], false);

            var window = new List<Turn>();
            var hasMore = false;
            foreach (var turn in ReadTurnLines(cancellationToken))
            {
                if (turn.Time >= cursor) continue;
                window.Add(turn);
                while (window.Count > maxEntries)
                {
                    window.RemoveAt(0);
                    hasMore = true;
                }
            }

            // 页首对齐用户轮；整页都属于同一轮时保留原样，避免返回空页让游标无法前进
            while (window.Count > 1
                   && !IsUserRole(window[0].Role)
                   && window.Skip(1).Any(turn => IsUserRole(turn.Role)))
            {
                window.RemoveAt(0);
                hasMore = true;
            }

            return new TranscriptPage(Project(window, includeTools), hasMore);
        }
    }

    /// <summary>
    /// 按用户消息时间批量取对应轮的展示文本（命令面板的回滚候选用）；未找到的时间不出现在结果里。
    /// 只扫描一次对话文件，避免每个检查点都重新解析整份历史。
    /// 与 <see cref="CutFromTime" /> 一致，优先用 <c>Display</c>（平台消息才有可读标签）。
    /// </summary>
    public IReadOnlyDictionary<DateTimeOffset, string> FindUserTurnTexts(IEnumerable<DateTimeOffset> turnTimes)
    {
        var wanted = new HashSet<DateTimeOffset>(turnTimes);
        var found = new Dictionary<DateTimeOffset, string>();
        if (wanted.Count == 0) return found;

        lock (_gate)
        {
            foreach (var turn in ReadTurnLines())
            {
                if (!IsUserRole(turn.Role) || !wanted.Contains(turn.Time) || found.ContainsKey(turn.Time)) continue;

                found[turn.Time] = turn.Display ?? turn.Text;
                if (found.Count == wanted.Count) break;
            }
        }

        return found;
    }

    /// <summary>对话记录里的用户轮数（按可读记录从会话开头计数）。</summary>
    public int CountUserTurns()
    {
        lock (_gate)
        {
            return ReadTurnLines().Count(turn => IsUserRole(turn.Role));
        }
    }

    /// <summary>
    /// 读取从第 <paramref name="startTurn" /> 个用户轮之后开始的上下文记录（跳过更早的轮次），
    /// 最多返回尾部 <paramref name="maxEntries" /> 条，按用户轮边界对齐。用于模型上下文派生。
    /// </summary>
    public IReadOnlyList<TranscriptEntry> ReadContextTurns(int startTurn, int maxEntries, bool includeTools = true)
    {
        lock (_gate)
        {
            if (maxEntries <= 0) return [];

            var collected = new List<TranscriptEntry>();
            var userIndex = 0;
            foreach (var turn in ReadTurnLines())
            {
                if (IsUserRole(turn.Role)) userIndex++;
                if (userIndex <= startTurn) continue;
                collected.Add(ToEntry(turn));
            }

            if (collected.Count > maxEntries)
                collected.RemoveRange(0, collected.Count - maxEntries);

            // 条目上限可能把一轮截成半截：页内还有别的提问时继续裁到用户轮边界
            while (collected.Count > 1
                   && !IsUserRole(collected[0].Role)
                   && collected.Skip(1).Any(turn => IsUserRole(turn.Role)))
            {
                collected.RemoveAt(0);
            }

            return includeTools ? collected : [.. collected.Where(turn => !IsToolRole(turn.Role))];
        }
    }

    // ===== 行读取与辅助 =====

    private TranscriptEntry ToEntry(Turn turn) => new(
        turn.Time, turn.Role, turn.Text, turn.CallId, turn.ToolName, turn.Arguments, turn.Result,
        turn.Reasoning, turn.Display, turn.IsPlatformNotice, turn.RequestText,
        turn.InputTokens, turn.OutputTokens, turn.CachedInputTokens, turn.Model, turn.Label,
        turn.DiffFile is { Length: > 0 } file ? LoadDiffFile(file) : null, turn.Ref);

    private IReadOnlyList<TranscriptEntry> Project(List<Turn> window, bool includeTools) =>
        [.. window.Where(turn => includeTools || !IsToolRole(turn.Role)).Select(ToEntry)];

    /// <summary>
    /// 逐行流式读取 <c>conversation.jsonl</c>：不把整份历史留在内存里，
    /// 供按需分页与按时间范围检索使用。损坏行直接跳过；文件无法打开或读取中断时
    /// 记录警告并返回已读到的部分，避免一次临时 IO 错误让会话打不开或回滚停在半重建状态。
    /// </summary>
    private IEnumerable<Turn> ReadTurnLines(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_conversationsPath)) yield break;

        if (!TryOpenTurnFile(out var stream, out var reader)) yield break;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var line = ReadLineSafe(reader!, out var readFailed);
                if (readFailed || line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                Turn? turn = null;
                try
                {
                    turn = JsonSerializer.Deserialize<Turn>(line, SouffleJson.LinePascal);
                }
                catch (JsonException)
                {
                    // 跳过损坏行，不让一条坏记录导致整页读取失败
                }

                // 与 AddTurn 的写入规则一致：正文为空但带思考内容或工具记录的行也要能读回，
                // 否则这类记录会「写进去、重启丢」。
                if (turn is not null
                    && (turn.Text.Length > 0 || !string.IsNullOrWhiteSpace(turn.Reasoning) || IsToolRole(turn.Role)))
                    yield return turn;
            }
        }
        finally
        {
            reader?.Dispose();
            stream?.Dispose();
        }
    }

    private bool TryOpenTurnFile(out FileStream? stream, out StreamReader? reader)
    {
        stream = null;
        reader = null;
        try
        {
            // 与写入方共享读写：翻页时宿主可能仍在追加本轮记录
            var file = new FileStream(
                _conversationsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream = file;
            reader = new StreamReader(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "open conversations failed path={Path}", _conversationsPath);
            reader?.Dispose();
            stream?.Dispose();
            reader = null;
            stream = null;
            return false;
        }
    }

    private static string? ReadLineSafe(StreamReader reader, out bool failed)
    {
        try
        {
            failed = false;
            return reader.ReadLine();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "read conversations failed");
            failed = true;
            return null;
        }
    }

    /// <summary>把完整 diff 写到会话目录的 <c>diffs/</c>，返回 JSONL 里保存的文件名（调用方须持有锁）。</summary>
    private string? SaveDiffFileLocked(IReadOnlyList<ChatFileDiffState> diffs)
    {
        try
        {
            EnsureDirectory();
            var directory = Path.Combine(_root, "diffs");
            Directory.CreateDirectory(directory);
            var name = $"{Guid.NewGuid():N}.json";
            File.WriteAllText(Path.Combine(directory, name), JsonSerializer.Serialize(diffs, SouffleJson.LinePascal));
            return name;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "save conversation diff failed");
            return null;
        }
    }

    /// <summary>按文件名加载 diff；文件缺失或损坏时当作没有 diff，不影响会话恢复。</summary>
    private IReadOnlyList<ChatFileDiffState>? LoadDiffFile(string fileName)
    {
        try
        {
            // 文件名来自会话文件，按不可信输入处理，禁止路径穿越
            if (fileName != Path.GetFileName(fileName)
                || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return null;

            var path = Path.Combine(_root, "diffs", fileName);
            if (!File.Exists(path)) return null;

            return JsonSerializer.Deserialize<List<ChatFileDiffState>>(File.ReadAllText(path), SouffleJson.LinePascal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Logger.Warning(ex, "load conversation diff failed file={File}", fileName);
            return null;
        }
    }

    private void DeleteDiffFileLocked(string? fileName)
    {
        if (fileName is not { Length: > 0 } || fileName != Path.GetFileName(fileName)) return;

        try
        {
            var path = Path.Combine(_root, "diffs", fileName);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "delete conversation diff failed file={File}", fileName);
        }
    }

    private static bool IsUserRole(string role) =>
        string.Equals(role, TranscriptRoles.User, StringComparison.OrdinalIgnoreCase);

    private static bool IsToolRole(string role) =>
        string.Equals(role, TranscriptRoles.Tool, StringComparison.OrdinalIgnoreCase);

    /// <summary>落盘用的单轮记录。</summary>
    private sealed class Turn
    {
        public DateTimeOffset Time { get; set; }

        public string Role { get; set; } = TranscriptRoles.User;

        public string Text { get; set; } = string.Empty;

        /// <summary>真正发给模型的正文（含附加的当前时间等上下文）；为空时回退到 <see cref="Text" />。</summary>
        public string? RequestText { get; set; }

        public long? InputTokens { get; set; }

        public long? OutputTokens { get; set; }

        public long? CachedInputTokens { get; set; }

        public string? Model { get; set; }

        public string? CallId { get; set; }

        public string? ToolName { get; set; }

        public string? Arguments { get; set; }

        public string? Result { get; set; }

        public ChatToolRefState? Ref { get; set; }

        public string? Label { get; set; }

        public string? DiffFile { get; set; }

        public string? Reasoning { get; set; }

        public string? Display { get; set; }

        public bool IsPlatformNotice { get; set; }
    }
}
