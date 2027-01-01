// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text;
using Microsoft.Extensions.AI;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SoufflePet.Core.Chat;

/// <summary>用辅助模型为会话生成标题：只在首轮完成后尝试一次，失败或未配置时保留原本的截断标题。</summary>
public sealed partial class ChatSession
{
    /// <summary>生成标题的长度上限（字符）：标题要短，超出部分截断。</summary>
    private const int GeneratedTitleLength = 20;

    /// <summary>单次辅助模型尝试的超时：超时即回退下一个，避免连得上但不返回时一直等到全局 10 分钟超时。</summary>
    private static readonly TimeSpan TitleAttemptTimeout = TimeSpan.FromSeconds(30);

    private const string TitleInstruction =
        "请阅读下面的对话，用一句话概括它的主题，作为这个会话的标题。" +
        "要求：不超过 12 个汉字，不使用引号与标点符号，只输出标题本身。";

    /// <summary>
    /// 首轮成功后触发一次标题生成（后台进行，不阻塞回合）：只在启用了标题生成、配置了可用的辅助模型、
    /// 且标题仍是本次自动截断值时执行；用户已手动改名的会话不会被覆盖。
    /// </summary>
    private void KickOffTitleGeneration()
    {
        List<ChatMessage> excerpt;
        string baseline;
        List<ChatModelConfig> models;
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed || _titleGenerationAttempted) return;
            if (!_settings.TitleGenerationEnabled) return;
            // 只在标题还是本次自动截断值时生成，用户手动改名后不再改动
            if (_autoTitle is null || !string.Equals(_title, _autoTitle, StringComparison.Ordinal)) return;
            if (BuildTitleExcerptLocked() is not { } built) return;
            models = ResolveAuxiliaryModelsLocked();
            if (models.Count == 0) return;

            _titleGenerationAttempted = true;
            excerpt = built;
            baseline = _title;
            cts = new CancellationTokenSource();
            _titleCts = cts;
        }

        // 后台任务：不等待、不占用回合状态；异常在内部吞掉并记日志
        var task = GenerateTitleCoreAsync(models, excerpt, baseline, cts);
        lock (_gate)
        {
            _titleTask = task;
            // 任务若已同步跑完并清掉/释放了取消源，就不再碰它
            if (_disposed && ReferenceEquals(_titleCts, cts)) cts.Cancel();
        }
    }

    /// <summary>最近一次后台标题生成任务（测试等待用）；没有发起过时为 null。</summary>
    internal Task? TitleTask
    {
        get
        {
            lock (_gate) return _titleTask;
        }
    }

    private async Task GenerateTitleCoreAsync(
        IReadOnlyList<ChatModelConfig> models,
        IReadOnlyList<ChatMessage> excerpt,
        string baseline,
        CancellationTokenSource cts)
    {
        try
        {
            var raw = await CompleteTitleAsync(models, excerpt, cts.Token).ConfigureAwait(false);
            if (raw is null) return;

            var title = SanitizeTitle(raw);
            // 空标题不覆盖；后台收件箱的标题即身份，普通会话绝不能占用（否则平台消息会认错会话）
            if (title.Length == 0 || DedicatedSessionTitles.IsReserved(title)) return;

            lock (_gate)
            {
                // 生成期间用户可能已手动改名或会话已关闭：只在标题仍是自动值时覆盖
                if (_disposed || !string.Equals(_title, baseline, StringComparison.Ordinal)) return;
                _title = title;
            }

            RaiseSummary();
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_titleCts, cts)) _titleCts = null;
            }

            cts.Dispose();
        }
    }

    /// <summary>
    /// 按配置顺序依次尝试辅助模型：前一个不可用（调用失败、超时或没有产出文本）时回退下一个；
    /// 全部失败或会话被停止/关闭时返回 null，保留原截断标题。
    /// </summary>
    private async Task<string?> CompleteTitleAsync(
        IReadOnlyList<ChatModelConfig> models,
        IReadOnlyList<ChatMessage> excerpt,
        CancellationToken cancellationToken)
    {
        foreach (var model in models)
        {
            if (cancellationToken.IsCancellationRequested) return null;

            var builder = new StringBuilder();
            // 单次尝试设上限：超时或取消后不再继续等这个模型，直接尝试下一个
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptCts.CancelAfter(TitleAttemptTimeout);
            try
            {
                await foreach (var evt in _llm
                               .SummarizeAsync(model, excerpt, TitleInstruction, attemptCts.Token)
                               .ConfigureAwait(false))
                {
                    if (evt is LlmTextDelta delta) builder.Append(delta.Text);
                    // 标题生成同样消耗 token：计入会话用量与全局统计，与压缩摘要口径一致
                    else if (evt is LlmUsageEvent usage) RecordUsage(model, usage, bubble: null);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 会话关闭 / 用户停止：立即结束，不再尝试其它辅助模型
                return null;
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "辅助模型 {Model} 生成标题失败或超时，尝试下一个 id={Session}", model.ModelId, Id);
                continue;
            }

            var text = builder.ToString();
            if (!string.IsNullOrWhiteSpace(text)) return text;
            Logger.Warning("辅助模型 {Model} 生成标题为空，尝试下一个 id={Session}", model.ModelId, Id);
        }

        return null;
    }

    /// <summary>取对话开头（首条用户消息 + 首个助手回复）作为生成标题的素材。</summary>
    private List<ChatMessage>? BuildTitleExcerptLocked()
    {
        string? user = null;
        string? assistant = null;
        foreach (var message in _history)
        {
            if (user is null)
            {
                if (message.Role == ChatRole.User && StripSystemInfo(message.Text) is { Length: > 0 } text)
                    user = text;
            }
            else if (message.Role == ChatRole.Assistant && message.Text is { Length: > 0 } reply)
            {
                assistant = reply;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(user)) return null;
        var excerpt = new List<ChatMessage> { new(ChatRole.User, user) };
        if (!string.IsNullOrWhiteSpace(assistant))
            excerpt.Add(new ChatMessage(ChatRole.Assistant, assistant));
        return excerpt;
    }

    /// <summary>按辅助模型配置顺序取出可用的辅助模型列表（去重；不包含主对话模型的选择）。</summary>
    private List<ChatModelConfig> ResolveAuxiliaryModelsLocked()
    {
        var models = new List<ChatModelConfig>();
        foreach (var key in _settings.AuxiliaryModelKeys)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            var model = _settings.ChatModels.FirstOrDefault(item =>
                string.Equals(item.Key, key, StringComparison.Ordinal));
            if (model is null || !IsUsable(model)) continue;
            if (models.Any(item => string.Equals(item.Key, model.Key, StringComparison.Ordinal))) continue;
            models.Add(model);
        }

        return models;
    }

    /// <summary>去掉附加在用户消息末尾的全部系统信息块（时间、插件提醒等），避免把提醒文本带进标题素材。</summary>
    private static string StripSystemInfo(string text)
    {
        var result = text;
        while (true)
        {
            var open = result.IndexOf(SystemInfoOpen, StringComparison.Ordinal);
            if (open < 0) break;
            var close = result.IndexOf(SystemInfoClose, open + SystemInfoOpen.Length, StringComparison.Ordinal);
            if (close < 0) break;
            result = result[..open] + result[(close + SystemInfoClose.Length)..];
        }

        return result.Trim();
    }

    /// <summary>清理模型输出：去掉换行、引号与首尾标点，截到长度上限。</summary>
    private static string SanitizeTitle(string raw)
    {
        var line = raw.ReplaceLineEndings(" ").Trim();
        line = line.Trim('"', '\'', '“', '”', '‘', '’', '「', '」', '《', '》', ' ', '\t');
        line = line.TrimEnd('。', '！', '？', '!', '?', '.', '，', ',', '；', ';', '：', ':');
        if (line.Length == 0) return string.Empty;
        return line.Length <= GeneratedTitleLength ? line : line[..GeneratedTitleLength] + "…";
    }
}
