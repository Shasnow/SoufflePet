// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;
using SoufflePet.Plugins.QqBot;

namespace SoufflePet.Plugins.Tests;

public sealed class QqBotJoinApprovalTests
{
    [Fact]
    public void Evaluate_prefers_reject_keywords()
    {
        var decision = QqJoinApproval.Evaluate(
            "我是来打广告的",
            approveKeywords: ["我是"],
            rejectKeywords: ["广告"]);

        Assert.Equal(QqJoinDecision.Reject, decision);
    }

    [Fact]
    public void Evaluate_approves_all_when_approve_keywords_empty()
    {
        var decision = QqJoinApproval.Evaluate("随便写点什么", [], ["广告"]);

        Assert.Equal(QqJoinDecision.Approve, decision);
    }

    [Fact]
    public void Evaluate_approves_matching_keyword_and_leaves_others_to_manual()
    {
        var matched = QqJoinApproval.Evaluate("朋友推荐来的", ["朋友"], ["广告"]);
        var unmatched = QqJoinApproval.Evaluate("路人甲", ["朋友"], ["广告"]);

        Assert.Equal(QqJoinDecision.Approve, matched);
        Assert.Equal(QqJoinDecision.LeaveToManual, unmatched);
    }

    [Fact]
    public void ContainsAny_is_case_insensitive()
    {
        Assert.True(QqJoinApproval.ContainsAny("Hello SoufflePet", ["soufflepet"]));
        Assert.False(QqJoinApproval.ContainsAny("hello", ["soufflepet"]));
    }

    [Fact]
    public void ExtractComment_reads_verify_message()
    {
        using var document = JsonDocument.Parse(
            """{"verify_info":{"method":"verify_message","verify_message":"朋友介绍"}}""");

        Assert.Equal("朋友介绍", QqJoinApproval.ExtractComment(document.RootElement));
    }

    [Fact]
    public void ExtractComment_falls_back_to_review_answers()
    {
        using var document = JsonDocument.Parse(
            """{"verify_info":{"method":"admin_review_qa","review_qa_list":[{"question":"q1","answer":"a1"},{"question":"q2","answer":"a2"}]}}""");

        Assert.Equal("a1 a2", QqJoinApproval.ExtractComment(document.RootElement));
    }

    [Fact]
    public void IsAutoApproved_detects_auto_approved_object()
    {
        using var approved = JsonDocument.Parse("""{"auto_approved":{"strategy_id":"st_1"}}""");
        using var normal = JsonDocument.Parse("""{"auto_approved":null}""");
        using var missing = JsonDocument.Parse("""{}""");

        Assert.True(QqJoinApproval.IsAutoApproved(approved.RootElement));
        Assert.False(QqJoinApproval.IsAutoApproved(normal.RootElement));
        Assert.False(QqJoinApproval.IsAutoApproved(missing.RootElement));
    }

    [Fact]
    public void RecentIdSet_deduplicates_evicts_oldest_and_allows_retry_after_remove()
    {
        var set = new QqRecentIdSet(2);

        Assert.True(set.TryAdd("a"));
        Assert.False(set.TryAdd("a"));
        Assert.True(set.TryAdd("b"));
        Assert.True(set.TryAdd("c"));
        Assert.True(set.TryAdd("a"));
        set.Remove("a");
        Assert.True(set.TryAdd("a"));
    }
}
