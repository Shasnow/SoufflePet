// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;
using SoufflePet.Plugins.NapCat.Configuration;

namespace SoufflePet.Plugins.Tests;

/// <summary>配置读取：默认值、范围裁剪与分隔符解析必须保持原行为。</summary>
public sealed class NapCatConfigurationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "soufflepet-napcat-config", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // 目录偶尔被索引器占用：让系统自己清理
        }
    }

    [Fact]
    public void MissingConfigUsesPluginDefaults()
    {
        var config = NapCatConfig.Load(null, _root);

        Assert.Equal("ws://127.0.0.1:3001", config.WsUrl);
        Assert.Equal(string.Empty, config.AccessToken);
        Assert.True(config.WakeOnPrivateMessage);
        Assert.Equal(50, config.WakeContextMessages);
        Assert.Equal(0, config.ReplyProbability);
        Assert.Equal(150, config.SegmentMaxMessageChars);
        Assert.True(config.DownloadAttachments);
        Assert.True(config.AutoApproveJoin);
        Assert.Equal("未通过群自动审核", config.RejectReason);
        Assert.Equal(Path.Combine(_root, "attachments"), config.AttachmentCacheDir);
        Assert.False(config.HasManagedGroups);
    }

    [Fact]
    public void LoadClampsAndParsesDelimitedLists()
    {
        using var document = JsonDocument.Parse("""
            {
              "wsUrl": "ws://127.0.0.1:3001",
              "replyProbability": 2,
              "followPokeProbability": -1,
              "wakeContextMessages": 500,
              "segmentMaxMessageChars": 0,
              "segmentDelayMsPerChar": 999,
              "allowedUsers": "10001, 10002，10003",
              "allowedGroups": ["20001", 20002],
              "wakeWords": ["嗨", "HI", "hi"],
              "rejectReason": "   ",
              "attachmentCacheDir": "cache"
            }
            """);

        var config = NapCatConfig.Load(document.RootElement, _root);

        Assert.Equal(1, config.ReplyProbability);
        Assert.Equal(0, config.FollowPokeProbability);
        Assert.Equal(200, config.WakeContextMessages);
        Assert.Equal(1, config.SegmentMaxMessageChars);
        Assert.Equal(500, config.SegmentDelayMsPerChar);
        Assert.True(config.AllowedUsers.SetEquals([10001, 10002, 10003]));
        Assert.True(config.AllowedGroups.SetEquals([20001, 20002]));
        Assert.Equal(new[] { "嗨", "HI" }, config.WakeWords);
        Assert.Equal("未通过群自动审核", config.RejectReason);
        Assert.Equal(Path.Combine(_root, "cache"), config.AttachmentCacheDir);
    }

    [Fact]
    public void ManagedGroupsAndAutoApproveRulesWork()
    {
        using var document = JsonDocument.Parse("""
            {
              "managedGroups": [1, 2],
              "approveGroups": [],
              "approveKeywords": "答案,暗号",
              "rejectKeywords": ["广告"],
              "proactiveReplyBlockedGroups": [3]
            }
            """);

        var config = NapCatConfig.Load(document.RootElement, _root);

        Assert.True(config.HasManagedGroups);
        Assert.True(config.CanManage(1));
        Assert.False(config.CanManage(3));
        // 审批群留空表示全部群
        Assert.True(config.ShouldAutoApprove(3));
        Assert.True(config.AllowsProactiveReply(1));
        Assert.False(config.AllowsProactiveReply(3));
        Assert.Equal(new[] { "答案", "暗号" }, config.ApproveKeywords);
        Assert.Equal(new[] { "广告" }, config.RejectKeywords);
    }
}
