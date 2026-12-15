// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Chat;

/// <summary>水位显示口径：显示值、是否来自服务端实测，以及与显示值对齐的分项。</summary>
/// <param name="Tokens">界面显示的总量。</param>
/// <param name="Counted">显示值是否来自服务端实测（false 时界面加 ≈）。</param>
/// <param name="Parts">来源分项，之和恒等于 <paramref name="Tokens" />；还没有分项时为 null。</param>
public sealed record ContextUsageDisplay(int Tokens, bool Counted, IReadOnlyList<PromptPart>? Parts);

/// <summary>
/// 上下文水位的校准与锚定（纯逻辑，便于单测）：
/// 本地估算只用来描述「花在哪」，服务端返回的 <c>usage.input_tokens</c> 才是权威总量。
/// 两者对齐后，分项按实测缩放；实测远大于估算时多出来的部分无法归属，单列 upstream。
/// 请求发出到响应回来之间，用「上次实测 + 本次估算增量」锚定，避免估算偏差直接顶到界面上。
/// </summary>
public static class ContextMeter
{
    /// <summary>实测至少是估算的这么多倍，且多出的量超过绝对值阈值，才认为是服务端自己的开销。</summary>
    private const double UpstreamRatio = 2.0;

    /// <summary>多出的量小于这个值时不单列 upstream：可能只是估算误差。</summary>
    private const int UpstreamMinTokens = 1024;

    /// <summary>分项 token 之和。</summary>
    public static int Total(IReadOnlyList<PromptPart> parts)
    {
        var total = 0;
        foreach (var part in parts) total += part.Tokens;
        return total;
    }

    /// <summary>
    /// 实测是否明显大于估算：分项是本地按字面估算的，实测翻倍且差额上千时，
    /// 差额多半来自服务端分词器差异或服务端注入的内容，摊到各分项上会让明细失真。
    /// </summary>
    public static bool AddedUpstream(int counted, int estimate) =>
        estimate > 0 && counted >= UpstreamRatio * estimate && counted - estimate >= UpstreamMinTokens;

    /// <summary>
    /// 把估算分项等比缩放到 <paramref name="counted" />：四舍五入的余数补给最大的分项，
    /// 保证缩放后各分项之和精确等于实测值。估算为 0 时原样返回。
    /// </summary>
    public static IReadOnlyList<PromptPart> Scale(IReadOnlyList<PromptPart> parts, int estimate, int counted)
    {
        if (parts.Count == 0 || estimate <= 0) return parts;

        var target = Math.Max(0, counted);
        var totals = new int[parts.Count];
        var assigned = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            totals[i] = (int)Math.Round((double)parts[i].Tokens * target / estimate, MidpointRounding.AwayFromZero);
            assigned += totals[i];
        }

        // 舍入余数补给最大的分项：界面上看到的分项之和才与总数一致
        var diff = target - assigned;
        if (diff != 0)
        {
            var largest = 0;
            for (var i = 1; i < totals.Length; i++)
                if (totals[i] > totals[largest]) largest = i;
            totals[largest] = Math.Max(0, totals[largest] + diff);
        }

        var result = new List<PromptPart>(parts.Count);
        for (var i = 0; i < parts.Count; i++)
            result.Add(parts[i] with
            {
                Tokens = totals[i],
                Items = ScaleItems(parts[i].Items, parts[i].Tokens, totals[i]),
            });

        return result;
    }

    /// <summary>
    /// 用实测值校准分项：正常情况按比例缩放到实测值；实测远大于估算时按估算保留，
    /// 差额单列一条 <see cref="ContextPartKinds.Upstream" />。
    /// </summary>
    public static IReadOnlyList<PromptPart> Calibrate(IReadOnlyList<PromptPart> parts, int estimate, int counted)
    {
        if (parts.Count == 0 || estimate <= 0) return parts;

        var attributable = AddedUpstream(counted, estimate) ? estimate : counted;
        var scaled = Scale(parts, estimate, attributable);
        var rest = counted - attributable;
        if (rest <= 0) return scaled;
        return
        [
            .. scaled,
            new PromptPart(ContextPartKinds.Upstream, rest,
                [new PromptPartItem("服务端未归属", null, rest)]),
        ];
    }

    /// <summary>
    /// 锚定：上一次实测值 + 本次相对上次的估算增量（上游那部分不随历史增长，先减掉）。
    /// 请求在途时没有新的实测值，这是比「纯估算」更贴近真实的显示口径。
    /// </summary>
    public static int Anchor(int counted, int estimateAtCount, int estimateNow, int upstream) =>
        Math.Max(0, counted - Math.Max(0, upstream) + (estimateNow - estimateAtCount));

    /// <summary>实测值里无法归属给分项的部分（没有超出阈值时为 0）。</summary>
    public static int UpstreamAmount(int counted, int estimate) =>
        AddedUpstream(counted, estimate) ? Math.Max(0, counted - estimate) : 0;

    /// <summary>
    /// 从「服务端实测值 / 产生它时的估算基线 / 当前这一版请求的估算分项」推出要显示的占用：
    /// 实测值与当前请求对得上时用实测；请求已重新组装时用锚定值；连实测都没有时用估算。
    /// 三种口径下分项之和都等于显示值——界面以显示值为分母算各来源占比，必须对齐。
    /// </summary>
    public static ContextUsageDisplay? Resolve(
        int? measured,
        int? estimateAtCount,
        IReadOnlyList<PromptPart> estimateParts,
        IReadOnlyList<PromptPart>? countedParts)
    {
        var estimateNow = Total(estimateParts);

        if (measured is { } counted)
        {
            // 分项还没重建（刚重启 / 刚压缩），或分项正是产生这个实测值的那一版请求：实测值就是答案
            if (estimateNow <= 0 || estimateAtCount is not { } atCount || atCount == estimateNow)
                return new ContextUsageDisplay(counted, true, countedParts ?? estimateParts);

            // 请求已重新组装、新实测值还没回来：用「上次实测 + 估算增量」锚定，
            // 并把分项按同一比例缩放到锚定值，否则界面上的占比合计不到 100%
            var anchored = Anchor(counted, atCount, estimateNow, UpstreamAmount(counted, atCount));
            return new ContextUsageDisplay(anchored, false, Scale(estimateParts, estimateNow, anchored));
        }

        return estimateNow > 0 ? new ContextUsageDisplay(estimateNow, false, estimateParts) : null;
    }

    /// <summary>按比例缩放一组明细，余数补给最大的一条。</summary>
    private static IReadOnlyList<PromptPartItem> ScaleItems(IReadOnlyList<PromptPartItem> items, int from, int to)
    {
        if (items.Count == 0 || from <= 0) return items;

        var scaled = new List<PromptPartItem>(items.Count);
        var assigned = 0;
        foreach (var item in items)
        {
            var tokens = Math.Max(0, (int)Math.Round((double)item.Tokens * to / from, MidpointRounding.AwayFromZero));
            assigned += tokens;
            scaled.Add(item with { Tokens = tokens });
        }

        var diff = to - assigned;
        if (diff != 0)
        {
            var largest = 0;
            for (var i = 1; i < scaled.Count; i++)
                if (scaled[i].Tokens > scaled[largest].Tokens) largest = i;
            scaled[largest] = scaled[largest] with { Tokens = Math.Max(0, scaled[largest].Tokens + diff) };
        }

        return scaled;
    }
}
