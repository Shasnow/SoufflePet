// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Microsoft.Extensions.AI;
using SoufflePet.Core.Models;

namespace SoufflePet.Core.Chat;

/// <summary>
/// 上下文压缩的纯逻辑：水位判断、按 token 预算确定拆分点、摘要包装、把摘要挂回历史、压缩指令的生成。
/// 除引用设置里的默认水位常量（<see cref="SouffleSettings.DefaultCompactionTriggerPercent" />）外，
/// 只依赖静态的 <see cref="TokenEstimator" />（同样无状态），便于单测；
/// 真正的模型调用与历史替换由 <c>ChatSession</c> 负责。
/// </summary>
public static class ContextCompaction
{
    /// <summary>
    /// 默认触发水位：直接取自设置里的默认百分比（<see cref="SouffleSettings.DefaultCompactionTriggerPercent" />），
    /// 保证默认值只有单一来源。运行时实际水位由设置项 <c>ContextCompactionTriggerPercent</c> 决定。
    /// </summary>
    private const double DefaultTriggerRatio = SouffleSettings.DefaultCompactionTriggerPercent / 100.0;

    /// <summary>为模型输出预留的 token：避免请求本身把窗口顶满、拿不到回复。</summary>
    public const int ReservedOutputTokens = 4096;

    /// <summary>
    /// 水位来自本地估算时触发线的收紧系数：估算与真实分词器的偏差可能很大，
    /// 压缩是破坏性操作，宁可晚一点压，也不要因估算虚高而误压。
    /// </summary>
    public const double EstimateTriggerRatio = 0.9;

    /// <summary>压缩后保留原文的预算：约占窗口的 10%，其余留给摘要、系统提示词与本轮回复。</summary>
    public const double OriginalKeepRatio = 0.1;

    /// <summary>保留原文预算的下限：窗口很小时也留出一段最近的原文，避免历史只剩一段摘要。</summary>
    public const int MinKeepTokens = 2048;

    /// <summary>按窗口算出保留原文的 token 预算；窗口未知（0）时返回 0。</summary>
    public static int KeepTokens(int windowTokens) =>
        windowTokens <= 0 ? 0 : Math.Max(MinKeepTokens, (int)(windowTokens * OriginalKeepRatio));

    /// <summary>
    /// 按 token 预算确定「摘要」与「保留原文」的分界：从末尾往前累加到预算为止。
    /// 分界只落在用户消息上，所以裁剪后的历史仍以提问开头，工具调用与结果也不会被拆散。
    /// 返回分界处的下标（<c>history[index..]</c> 是要保留的原文）；返回 0 表示没有可摘要的部分
    /// ——全部内容都在预算内，或整段历史只有一个提问。
    /// 单轮内容自身超出预算时仍从这一轮开始保留：拆掉本轮提问只会让请求本身不可用。
    /// </summary>
    public static int SplitIndex(IReadOnlyList<ChatMessage> history, int keepTokens)
    {
        if (history.Count == 0) return 0;

        var total = 0;
        var split = -1;
        for (var i = history.Count - 1; i >= 0; i--)
        {
            total += TokenEstimator.EstimateMessages([history[i]]);
            if (history[i].Role != ChatRole.User) continue;
            if (total > keepTokens) break;
            split = i;
        }

        if (split >= 0) return split;

        // 预算连最近一轮都放不下：仍然只保留最近一轮提问
        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (history[i].Role == ChatRole.User) return i;
        }

        return 0;
    }

    /// <summary>
    /// 压缩时保留的原文（压缩结果 = 摘要 + 这段原文）。
    /// 优先按用户轮边界切分（与 <see cref="SplitIndex" /> 一致）；
    /// 当只剩当前这一轮、而这一轮自身已超出保留预算时（工具循环把本轮撑大），
    /// 保留本轮提问原文 + 最近一段完整的工具往返，把中间较早的工具调用与结果折进摘要。
    /// 这样同一轮对话内可以反复压缩，又不会把用户的原始提问一并折掉。
    /// 提问自身就超出保留预算时同样保留：压缩后的历史必须以提问开头，否则请求本身不可用。
    /// 返回 <c>null</c> 表示没有可压缩的部分（整段历史都在保留预算内，或没有可折叠的内容）。
    /// </summary>
    public static List<ChatMessage>? SplitForCompaction(IReadOnlyList<ChatMessage> history, int keepTokens)
    {
        if (history.Count == 0) return null;

        // 还有更早的用户轮：按提问切分，保留预算内的最近若干轮
        var split = SplitIndex(history, keepTokens);
        if (split > 0) return [.. history.Skip(split)];

        // SplitIndex 返回 0 有两种可能：整段历史都在保留预算内（无需压缩），
        // 或只剩当前这一轮且它自身就超出预算（工具循环把这一轮撑大）
        if (TokenEstimator.EstimateMessages(history) <= keepTokens) return null;

        // 只剩当前这一轮：先给本轮提问留出预算，再从末尾往前挑一个能放下的助手消息作为保留段起点
        var head = -1;
        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (history[i].Role != ChatRole.User) continue;
            head = i;
            break;
        }

        var budget = keepTokens;
        if (head >= 0)
        {
            var headTokens = TokenEstimator.EstimateMessages([history[head]]);
            // 提问自身已超过保留预算时不再从预算里扣（否则为负）：提问仍必须留下，
            // 只把更早的工具往返折进摘要——压缩后的历史若不以提问开头，请求本身就不可用
            budget = headTokens < keepTokens ? keepTokens - headTokens : 0;
        }

        // 分界必须是助手消息：切在工具结果上会让结果失去对应的调用，
        // 切在提问之前又等于没保留原文，两种情况都会让请求不可用
        var start = -1;
        var fallback = -1;
        var total = 0;
        for (var i = history.Count - 1; i > head; i--)
        {
            total += TokenEstimator.EstimateMessages([history[i]]);
            if (history[i].Role != ChatRole.Assistant) continue;
            if (fallback < 0) fallback = i;   // 最近的助手消息：预算放不下时至少保留这一段工具往返
            if (total <= budget) start = i;   // 预算内的更早分界：可以保留更多原文
        }

        if (start <= head + 1) start = fallback;
        // 没有安全起点，或起点紧挨着提问（中间没有可折叠的内容）
        if (start <= head + 1) return null;

        var tail = new List<ChatMessage>(history.Count - start + 1);
        if (head >= 0) tail.Add(history[head]);
        tail.AddRange(history.Skip(start));
        return tail;
    }

    /// <summary>
    /// 去掉消息正文开头已有的摘要块（连同引导用的 system_reminder）：
    /// 同一轮里再次压缩时旧摘要会被新摘要取代，不能让它层层叠加在历史里。
    /// 只认压缩自己挂在正文最前面的那一块（必须以 <see cref="SummaryReminder" /> 开头）；
    /// 用户自己输入或粘贴的同名标记出现在别处，按普通正文原样保留。
    /// </summary>
    public static ChatMessage StripSummary(ChatMessage message)
    {
        var text = message.Text.TrimStart();
        if (!text.StartsWith(SummaryReminder, StringComparison.Ordinal)) return message;

        var openTag = $"<{SummaryTag}>";
        var closeTag = $"</{SummaryTag}>";
        // 说明与开标记之间只允许空白，否则说明不是这一块摘要的引导，不做剥离
        var open = text.IndexOf(openTag, SummaryReminder.Length, StringComparison.Ordinal);
        if (open < 0) return message;
        if (!text.AsSpan(SummaryReminder.Length, open - SummaryReminder.Length).Trim().IsEmpty) return message;

        var close = text.IndexOf(closeTag, open + openTag.Length, StringComparison.Ordinal);
        if (close < 0) return message;

        var remainder = text[(close + closeTag.Length)..].TrimStart('\r', '\n');
        List<AIContent> contents = [new TextContent(remainder)];
        foreach (var content in message.Contents)
        {
            // 文本由剩下的正文承载，这里只保留图片等非文本内容
            if (content is not TextContent) contents.Add(content);
        }

        return new ChatMessage(message.Role, contents);
    }

    /// <summary>摘要块使用的 XML 标记名；摘要说明作为 system reminder 随摘要一起注入请求历史。</summary>
    public const string SummaryTag = "conversation_summary";

    /// <summary>
    /// 摘要说明：挂在 <c>&lt;conversation_summary&gt;</c> 之前随摘要进入请求历史，
    /// 告诉模型它是压缩后的背景而不是新的用户请求。
    /// </summary>
    public const string SummaryReminder =
        "<system_reminder>\n"
        + $"`{SummaryTag}` 是此前对话被压缩后的要点摘要，不是用户的新请求；"
        + "请把它当作已知背景继续对话，不要向用户复述这段摘要。\n"
        + "</system_reminder>";

    /// <summary>触发自动压缩的 token 数：窗口的默认比例减去为输出预留的部分。</summary>
    public static int TriggerTokens(int windowTokens) =>
        TriggerTokens(windowTokens, DefaultTriggerRatio, counted: true);

    /// <summary>
    /// 触发压缩的 token 数（默认水位）。<paramref name="counted" /> 为 false 表示水位来自本地估算，
    /// 触发线再按 <see cref="EstimateTriggerRatio" /> 收紧。
    /// </summary>
    public static int TriggerTokens(int windowTokens, bool counted) =>
        TriggerTokens(windowTokens, DefaultTriggerRatio, counted);

    /// <summary>
    /// 触发压缩的 token 数：窗口乘以可配置的触发水位 <paramref name="triggerRatio" />，再减去为输出预留的部分；
    /// <paramref name="counted" /> 为 false 时触发线再按 <see cref="EstimateTriggerRatio" /> 收紧。
    /// </summary>
    public static int TriggerTokens(int windowTokens, double triggerRatio, bool counted)
    {
        if (windowTokens <= 0) return 0;

        var trigger = Math.Max(0, (int)Math.Ceiling(windowTokens * triggerRatio) - ReservedOutputTokens);
        return counted ? trigger : (int)(trigger * EstimateTriggerRatio);
    }

    /// <summary>
    /// 占用是否已达到默认触发线（窗口未知时永不触发）。
    /// 这里用默认水位判断、不读取运行时配置；生产路径请比较 <see cref="ChatContextUsageState.TriggerTokens" />，
    /// 需要按指定水位判断时改用带 <paramref name="triggerRatio" /> 的重载。
    /// </summary>
    public static bool ShouldCompress(int usedTokens, int windowTokens) =>
        ShouldCompress(usedTokens, windowTokens, DefaultTriggerRatio, counted: true);

    /// <summary>占用是否已达到默认触发线；<paramref name="counted" /> 决定用哪条触发线（不读取运行时配置）。</summary>
    public static bool ShouldCompress(int usedTokens, int windowTokens, bool counted) =>
        ShouldCompress(usedTokens, windowTokens, DefaultTriggerRatio, counted);

    /// <summary>占用是否已达到按指定水位计算的触发线；窗口未知时永不触发。</summary>
    public static bool ShouldCompress(int usedTokens, int windowTokens, double triggerRatio, bool counted)
    {
        if (windowTokens <= 0) return false;
        return usedTokens >= TriggerTokens(windowTokens, triggerRatio, counted);
    }

    /// <summary>把摘要正文包成 <c>&lt;conversation_summary&gt;</c> 块。</summary>
    public static string WrapSummary(string summary) =>
        $"<{SummaryTag}>\n{summary.Trim()}\n</{SummaryTag}>";

    /// <summary>
    /// 把摘要块挂到历史的开头：优先前置拼接到第一条用户消息的正文前，
    /// 这样不会出现「连续两条 user」或「历史首条是 assistant」，兼容只接受严格角色交替的接口。
    /// 历史里没有用户消息时，在头部插入一条新的用户消息承载摘要。
    /// </summary>
    public static List<ChatMessage> AttachSummary(IReadOnlyList<ChatMessage> history, string summaryBlock)
    {
        // 说明随摘要一起进历史：既不污染系统提示词的前缀缓存，也不会在没有摘要时出现
        var block = $"{SummaryReminder}\n{summaryBlock}";
        var result = new List<ChatMessage>(history.Count + 1);

        var index = 0;
        while (index < history.Count && history[index].Role != ChatRole.User) index++;

        if (index == history.Count)
        {
            result.Add(new ChatMessage(ChatRole.User, block));
            result.AddRange(history);
            return result;
        }

        // 去掉首条用户消息上已经挂过的旧摘要：再次压缩时新摘要会取代旧摘要，不能层层叠加
        var original = StripSummary(history[index]);
        var text = $"{block}\n\n{original.Text}";
        List<AIContent> contents = [new TextContent(text)];
        foreach (var content in original.Contents)
        {
            // 文本由上面合并后的新正文承载，这里只保留图片等非文本内容
            if (content is not TextContent) contents.Add(content);
        }

        for (var i = 0; i < index; i++) result.Add(history[i]);
        result.Add(new ChatMessage(ChatRole.User, contents));
        for (var i = index + 1; i < history.Count; i++) result.Add(history[i]);
        return result;
    }

    /// <summary>
    /// 压缩指令：完整对话历史已原样放在前面，这里只描述摘要结构（Markdown、不限长度、不调用工具）。
    /// 摘要要能替代被丢弃的历史继续支撑后续对话，所以按固定的几节输出，避免漏掉待办与关键事实。
    /// </summary>
    public static string BuildSummaryInstruction() =>
        """
        <compress_task>
        请阅读上面的完整对话，把它压缩成一份结构化摘要，供后续对话继续使用。
        按下面的结构输出 Markdown，标题与顺序保持一致；某一节没有内容时写「无」：

        ## Primary Request and Intent
        用户的核心目标，以及明确提出的要求、偏好与约束（尽量保留原话）。

        ## Key Technical Concepts
        涉及的技术栈、框架、关键机制与设计决策。

        ## Files and Code
        涉及的文件路径、类/函数/配置项等标识，以及改了什么、关键代码片段或参数。

        ## Errors and Fixes
        遇到的问题、根因与最终解决方式；仍未解决的也要记下。

        ## Pending Jobs
        尚未完成的任务与待办。

        ## Current Work
        当前正在做的工作与所处状态。

        ## Next Step
        接下来要做的事。

        ## Critical Context
        其他继续对话必须知道的事实（重要路径、命令、数值、环境限制等）。

        要求：
        - 不要编造未出现的信息；
        - 只输出摘要正文，无需调用任何工具。
        </compress_task>
        """;
}

