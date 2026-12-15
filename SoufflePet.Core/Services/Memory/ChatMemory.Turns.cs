// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;

namespace SoufflePet.Core.Services.Memory;

/// <summary>轮次写入、窗口水位与摘要状态的持久化。</summary>
public sealed partial class ChatMemory
{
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
            }
            catch (Exception ex)
            {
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
            // 记录按时间顺序追加：本轮第一条记录的下标
            var first = _turns.FindLastIndex(turn => turn.Time < since) + 1;
            if (first >= _turns.Count) return;

            // 优先挂到最近一条助手正文（用量胶囊就在它下方），只有工具记录时退而挂到本轮最后一条
            var index = -1;
            for (var i = _turns.Count - 1; i >= first; i--)
            {
                if (IsUserRole(_turns[i].Role) || IsToolRole(_turns[i].Role)) continue;
                index = i;
                break;
            }

            if (index < 0) index = _turns.Count - 1;

            var turn = _turns[index];
            turn.InputTokens = inputTokens;
            turn.OutputTokens = outputTokens;
            turn.CachedInputTokens = cachedInputTokens;
            turn.Model = string.IsNullOrWhiteSpace(model) ? null : model;

            try
            {
                if (!File.Exists(_conversationsPath)) return;
                // conversations.jsonl 是追加写的，内存里的 _turns 对应文件末尾若干行：
                // 定位到这一条改写后原样写回（只在个别收尾场景补记，不会频繁发生）。
                var lines = File.ReadAllLines(_conversationsPath);
                var fileIndex = lines.Length - (_turns.Count - index);
                if (fileIndex < 0 || fileIndex >= lines.Length) return;
                lines[fileIndex] = JsonSerializer.Serialize(turn, SouffleJson.LinePascal);
                File.WriteAllLines(_conversationsPath, lines);
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "attach usage to conversation failed");
            }
        }
    }

    /// <summary>
    /// 读取指定时间范围内的对话记录；includeTools 为 true 时一并返回工具调用记录。
    /// 用于按日期查看会话历史，时间区间为 [start, end)。
    /// </summary>
    public IReadOnlyList<MemoryTurn> TurnsBetween(
        DateTimeOffset start,
        DateTimeOffset end,
        bool includeTools = false)
    {
        lock (_gate)
        {
            return _turns
                .Where(turn => turn.Time >= start && turn.Time < end)
                .Where(turn => includeTools || !IsToolRole(turn.Role))
                .Select(ToMemoryTurn)
                .ToList();
        }
    }

    /// <summary>
    /// 最近若干轮对话（用于界面恢复与上下文重建）；includeTools 为 true 时一并返回工具调用记录。
    /// 一轮以用户提问为边界，包含该提问及其后的助手回复与工具记录；不足 maxTurns 轮时返回全部。
    /// </summary>
    public IReadOnlyList<MemoryTurn> RecentTurns(int maxTurns, bool includeTools = false)
    {
        lock (_gate)
        {
            // 从后往前数到第 maxTurns 个用户提问，窗口从这里开始，
            // 避免按条数取窗口时把一轮对话截成半截（工具链尤其容易超长）
            var start = 0;
            var userTurns = 0;
            for (var i = _turns.Count - 1; i >= 0; i--)
            {
                if (!IsUserRole(_turns[i].Role)) continue;
                if (++userTurns != maxTurns) continue;
                start = i;
                break;
            }

            var turns = _turns.Skip(start)
                .Where(t => includeTools || !IsToolRole(t.Role))
                .Select(ToMemoryTurn)
                .ToList();

            Logger.Debug("recent turns requested={Max} returned={Count}", maxTurns, turns.Count);
            return turns;
        }
    }

    /// <summary>
    /// 按用户消息时间取该轮的展示文本（命令面板的回滚候选用）；找不到返回 null。
    /// 与 <see cref="CutFromTime" /> 一致，优先用 <c>Display</c>（平台消息才有可读标签）。
    /// </summary>
    public string? FindUserTurnText(DateTimeOffset turnTime)
    {
        lock (_gate)
        {
            var turn = _turns.FirstOrDefault(item => IsUserRole(item.Role) && item.Time == turnTime);
            return turn is null ? null : turn.Display ?? turn.Text;
        }
    }

    /// <summary>
    /// 删除 <paramref name="turnTime" /> 那一轮用户提问及其后的全部记录（含工具记录与 diff 文件），
    /// 原子重写 <c>conversation.jsonl</c> 并同步内存缓存。
    /// 只按用户消息时间做精确匹配（DateTimeOffset 按 UTC 瞬间比较），找不到时 <see cref="MemoryCutResult.NotFound" /> 为 true。
    /// </summary>
    public MemoryCutResult CutFromTime(DateTimeOffset turnTime)
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_conversationsPath)) return new MemoryCutResult(0, null, true);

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

                if (cutIndex < 0) return new MemoryCutResult(0, null, true);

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
                ReloadFromDiskLocked();

                // 对话文件已成功重写后再删 diff：写失败时不会留下“diff 已删、对话未截断”的状态
                foreach (var file in diffFiles) DeleteDiffFileLocked(file);
                var remainingUserTurns = turns.Take(cutIndex)
                    .Count(turn => turn is not null && IsUserRole(turn.Role));
                return new MemoryCutResult(removed, userText, false, remainingUserTurns);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warning(ex, "cut conversation from turn failed turnTime={TurnTime}", turnTime);
                return new MemoryCutResult(0, null, true);
            }
        }
    }

    /// <summary>重新读取 <c>conversation.jsonl</c>，覆盖内存缓存（回滚恢复对话后使用）。</summary>
    public void ReloadFromDisk()
    {
        lock (_gate) ReloadFromDiskLocked();
    }

    private void ReloadFromDiskLocked()
    {
        _turns.Clear();
        LoadTurns();

        // 回滚恢复对话时会整体覆盖 summary.md：同时刷新摘要，界面重建历史时才能挂回正确的前缀
        _summary = null;
        LoadSummary();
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

    /// <summary>
    /// 上次会话最后一次请求使用的窗口轮数（0 表示没有记录）。
    /// 重启后按同一轮数恢复历史窗口，第一次请求才能和上次请求的前缀对上、继续命中服务端缓存；
    /// 若固定按最大窗口恢复，首轮请求会把窗口裁短、前缀全变，缓存直接失效。
    /// </summary>
    public int WindowTurns => _windowTurns;

    /// <summary>记录当前请求窗口的轮数（每次对话结束时写盘；窗口只在收到新提问 / 裁剪时变化）。</summary>
    public void SaveWindowTurns(int turns)
    {
        if (turns <= 0 || turns == _windowTurns) return;

        _windowTurns = turns;
        SessionStateFile.Update(_root, state => state.WindowTurns = turns);
    }

    /// <summary>从会话目录的 state.json 恢复窗口轮数、上下文水位、分项与摘要覆盖范围。</summary>
    private void LoadState()
    {
        var state = SessionStateFile.Read(_root);
        _windowTurns = state.WindowTurns ?? 0;
        _contextInputTokens = state.ContextInputTokens;
        _contextEstimateAtCount = state.ContextEstimateAtCount;
        _contextParts = state.ContextParts;
        _summaryCoveredTurns = state.SummaryCoveredTurns;
    }

    /// <summary>
    /// 之前压缩出的上下文摘要（带 <c>&lt;conversation_summary&gt;</c> 标记的整块文本，可直接挂进请求历史）；
    /// 重启后据此重建请求历史的前缀，避免摘要丢失。落盘的是纯 Markdown 正文，标记在读写时补上。
    /// </summary>
    public string? Summary => _summary;

    /// <summary>
    /// 当前摘要覆盖的用户轮次数（从会话开头数起）；null 表示未知（旧版本摘要）。
    /// </summary>
    public int? SummaryCoveredTurns => _summaryCoveredTurns;

    /// <summary>记录/清除摘要的覆盖轮次；null 表示未知，回滚时按需要清除摘要处理。</summary>
    public void SaveSummaryCoverage(int? coveredTurns)
    {
        if (_summaryCoveredTurns == coveredTurns) return;

        _summaryCoveredTurns = coveredTurns;
        SessionStateFile.Update(_root, state => state.SummaryCoveredTurns = coveredTurns);
    }

    /// <summary>
    /// 回滚后是否仍可保留摘要：摘要覆盖的是会话开头连续的若干个用户轮次，
    /// 只有回滚后剩下的轮次数不少于覆盖范围，被摘要的前缀才没有被删掉。
    /// </summary>
    public bool SummarySurvivesRollback(int remainingUserTurns) =>
        !string.IsNullOrWhiteSpace(_summary)
        && _summaryCoveredTurns is { } covered
        && remainingUserTurns >= covered;

    /// <summary>
    /// 写入/覆盖压缩摘要（<c>summary.md</c>）：传模型写出的正文，文件里存的就是这段 Markdown 原文
    /// （不带 <c>&lt;conversation_summary&gt;</c> 标记，直接用编辑器看/改都行）；空文本等同于清除。
    /// </summary>
    public void SaveSummary(string summary)
    {
        summary = summary?.Trim() ?? string.Empty;
        if (summary.Length == 0)
        {
            ClearSummary();
            return;
        }

        lock (_gate) _summary = ContextCompaction.WrapSummary(summary);
        try
        {
            EnsureDirectory();
            File.WriteAllText(_summaryPath, summary);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "save context summary failed");
        }
    }

    /// <summary>清除压缩摘要（同时删除 summary.md 与摘要覆盖范围）。</summary>
    public void ClearSummary()
    {
        lock (_gate) _summary = null;
        SaveSummaryCoverage(null);
        try
        {
            if (File.Exists(_summaryPath)) File.Delete(_summaryPath);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "clear context summary failed");
        }
    }

    private void LoadSummary()
    {
        try
        {
            if (!File.Exists(_summaryPath)) return;
            var text = File.ReadAllText(_summaryPath).Trim();
            if (text.Length > 0) _summary = ContextCompaction.WrapSummary(text);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "load context summary failed");
        }
    }

    /// <summary>
    /// 回滚时把窗口轮数与实际输入 token 恢复成检查点记录的值（0 / null 表示当时没有记录），
    /// 让历史窗口与界面水位都回到该轮开始前的状态。
    /// </summary>
    public void RestoreContextWindow(int windowTurns, int? contextInputTokens)
    {
        lock (_gate)
        {
            _windowTurns = windowTurns;
            _contextInputTokens = contextInputTokens;
            _contextEstimateAtCount = null;
            _contextParts = null;
        }

        SessionStateFile.Update(_root, state =>
        {
            state.WindowTurns = windowTurns > 0 ? windowTurns : null;
            state.ContextInputTokens = contextInputTokens;
            state.ContextEstimateAtCount = null;
            state.ContextParts = null;
        });
    }

    /// <summary>
    /// 服务端实测的上下文占用 token 数（会话目录的 <c>state.json</c>）：重启后恢复水位，界面不再显示 <c>—</c>。
    /// 只记录响应回报的实际输入量——回滚后的本地估算不入库，避免重启后把估算当成精确值展示。
    /// 历史被压缩或按轮数丢弃后它就不再对应现有上下文，由会话负责清除。
    /// </summary>
    public int? ContextInputTokens
    {
        get
        {
            lock (_gate) return _contextInputTokens;
        }
    }

    /// <summary>
    /// 记录上下文水位：服务端实测值、产生它时那一版请求的估算总量与同源分项一起写。
    /// 三者都在同一份 <c>state.json</c> 里，一次读改写完成（每轮响应都会调用，避免翻倍写盘）；
    /// 两个值都为 null 表示清空，与已有值完全相同时不重复写盘。
    /// </summary>
    /// <param name="parts">
    /// 与实测值对齐后的分项；为 null 或空表示没有可展示的构成（重启后「上下文构成」不显示）。
    /// 分项只在有实测值时才成立，没有实测值时会连同估算基线一起被丢弃。
    /// </param>
    public void SaveContextUsage(int? tokens, int? estimateAtCount, IReadOnlyList<PromptPart>? parts = null)
    {
        var input = tokens is > 0 ? tokens : null;
        // 估算基线只在有实测值时才成立：没有实测值时它没有对应关系，必须一起清掉
        var estimate = input is not null && estimateAtCount is > 0 ? estimateAtCount : null;
        // 分项同理：它对齐的是这个实测值，没有实测值时展示不了，也不入库
        var savedParts = input is not null && parts is { Count: > 0 } ? parts : null;

        lock (_gate)
        {
            if (_contextInputTokens == input && _contextEstimateAtCount == estimate
                && PartsEqual(_contextParts, savedParts)) return;
            _contextInputTokens = input;
            _contextEstimateAtCount = estimate;
            _contextParts = savedParts;
        }

        SessionStateFile.Update(_root, state =>
        {
            state.ContextInputTokens = input;
            state.ContextEstimateAtCount = estimate;
            state.ContextParts = savedParts is null ? null : [.. savedParts];
        });
    }

    /// <summary>
    /// 产生已落盘实测值时同一版请求的本地估算总量（会话目录的 <c>state.json</c>）：
    /// 重启后据此判断实测值是否仍对应现在这一版请求，不对应时按估算增量锚定。
    /// </summary>
    public int? ContextEstimateAtCount
    {
        get
        {
            lock (_gate) return _contextEstimateAtCount;
        }
    }

    /// <summary>
    /// 与已落盘实测值同源的上下文分项（会话目录的 <c>state.json</c>）：
    /// 重启后据此恢复「上下文构成」明细，不必等下一次请求重新组装。
    /// </summary>
    public IReadOnlyList<PromptPart>? ContextParts
    {
        get
        {
            lock (_gate) return _contextParts;
        }
    }

    /// <summary>分项是否完全相同：落盘前据此避免每轮重复改写 state.json。</summary>
    private static bool PartsEqual(IReadOnlyList<PromptPart>? left, IReadOnlyList<PromptPart>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Count != right.Count) return false;

        for (var i = 0; i < left.Count; i++)
        {
            if (left[i] is not { } a || right[i] is not { } b) return false;
            if (a.Kind != b.Kind || a.Tokens != b.Tokens || a.Items.Count != b.Items.Count) return false;
            for (var j = 0; j < a.Items.Count; j++)
                if (a.Items[j] != b.Items[j]) return false;
        }

        return true;
    }

}
