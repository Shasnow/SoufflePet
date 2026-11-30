// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Serilog;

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
        IReadOnlyList<ChatFileDiffState>? diffs = null)
    {
        // 正文统一去空白：纯空白视作无正文，只有存在思考内容时才继续落库
        text = text.Trim();
        if (text.Length == 0 && string.IsNullOrWhiteSpace(reasoning)) return;

        var turn = new Turn
        {
            Time = DateTimeOffset.Now,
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
            Label = string.IsNullOrWhiteSpace(toolLabel) ? null : toolLabel.Trim()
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

    /// <summary>从会话目录的 state.json 恢复窗口轮数与上下文水位。</summary>
    private void LoadState()
    {
        var state = SessionStateFile.Read(_root);
        _windowTurns = state.WindowTurns ?? 0;
        _contextInputTokens = state.ContextInputTokens;
    }

    /// <summary>
    /// 之前压缩出的上下文摘要（带 <c>&lt;conversation_summary&gt;</c> 标记的整块文本，可直接挂进请求历史）；
    /// 重启后据此重建请求历史的前缀，避免摘要丢失。落盘的是纯 Markdown 正文，标记在读写时补上。
    /// </summary>
    public string? Summary => _summary;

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

    /// <summary>清除压缩摘要（同时删除 summary.md）。</summary>
    public void ClearSummary()
    {
        lock (_gate) _summary = null;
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
    /// 上次响应报告的实际输入 token（会话目录的 <c>state.json</c>）：重启后恢复上下文水位，界面不再显示 <c>—</c>。
    /// 历史被压缩或按轮数丢弃后它就不再对应现有上下文，由会话负责清除。
    /// </summary>
    public int? ContextInputTokens
    {
        get
        {
            lock (_gate) return _contextInputTokens;
        }
    }

    /// <summary>记录上次响应的实际输入 token；与已有值相同时不重复写盘。</summary>
    public void SaveContextInputTokens(int tokens)
    {
        if (tokens <= 0) return;

        lock (_gate)
        {
            if (_contextInputTokens == tokens) return;
            _contextInputTokens = tokens;
        }

        SessionStateFile.Update(_root, state => state.ContextInputTokens = tokens);
    }

    /// <summary>清除上下文水位的缓存（历史被替换后它已不对应当前上下文）。</summary>
    public void ClearContextInputTokens()
    {
        lock (_gate) _contextInputTokens = null;

        SessionStateFile.Update(_root, state => state.ContextInputTokens = null);
    }

}
