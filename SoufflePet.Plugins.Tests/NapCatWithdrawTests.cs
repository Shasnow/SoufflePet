// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SoufflePet.Plugins.NapCat.Common;
using SoufflePet.Plugins.NapCat.Configuration;
using SoufflePet.Plugins.NapCat.Contracts;
using SoufflePet.Plugins.NapCat.Features;
using SoufflePet.Plugins.NapCat.History;

namespace SoufflePet.Plugins.Tests;

/// <summary>
/// 撤回消息：自己的消息限 2 分钟，群管理员可以撤回其他普通成员的消息且不限时间，
/// 管理员 / 群主的消息与不在可管理范围内的群一律拒绝。
/// </summary>
public sealed class NapCatWithdrawTests : IDisposable
{
    private const long SelfId = 90001;
    private static readonly long Now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "soufflepet-napcat-withdraw", Guid.NewGuid().ToString("N"));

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
    public async Task WithdrawsLatestOwnMessageWithinTwoMinutes()
    {
        var store = new NapCatConversationStore(NullLogger.Instance, _root);
        store.RecordSentMessage("group:1", "42", "我马上撤回", "桌宠", SelfId);

        var connection = new FakeConnection
        {
            Respond = (action, _) => action switch
            {
                "get_msg" => MessageResponse(SelfId, groupId: 1, sentAt: Now),
                _ => Ok(),
            },
        };

        var result = await CreateWithdraw(connection, store)
            .WithdrawAsync(messageId: null, conversationId: "group:1", CancellationToken.None);

        Assert.Contains("42", result);
        Assert.Contains(connection.Calls, call => call.Action == "delete_msg");
        Assert.Empty(store.GetRecentLines("group:1", 10));
    }

    [Fact]
    public async Task AdminCanWithdrawOwnMessageOlderThanTwoMinutes()
    {
        var store = new NapCatConversationStore(NullLogger.Instance, _root);
        var connection = new FakeConnection
        {
            Respond = (action, _) => action switch
            {
                "get_msg" => MessageResponse(SelfId, groupId: 123, sentAt: Now - 600),
                "get_group_member_info" => MemberInfoResponse("admin"),
                _ => Ok(),
            },
        };

        var result = await CreateWithdraw(connection, store)
            .WithdrawAsync("43", "group:123", CancellationToken.None);

        Assert.Contains("43", result);
        Assert.Contains(connection.Calls, call => call.Action == "delete_msg");
    }

    [Fact]
    public async Task RefusesOwnOldMessageWhenNotAdmin()
    {
        var store = new NapCatConversationStore(NullLogger.Instance, _root);
        var connection = new FakeConnection
        {
            Respond = (action, _) => action switch
            {
                "get_msg" => MessageResponse(SelfId, groupId: 1, sentAt: Now - 121),
                "get_group_member_info" => MemberInfoResponse("member"),
                _ => Ok(),
            },
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateWithdraw(connection, store).WithdrawAsync("42", null, CancellationToken.None));

        Assert.Contains("不是管理员", error.Message);
        Assert.DoesNotContain(connection.Calls, call => call.Action == "delete_msg");
    }

    [Fact]
    public async Task AdminCanWithdrawLatestOwnOldMessage()
    {
        var store = new NapCatConversationStore(NullLogger.Instance, _root);
        // 用远端历史合并一条十分钟前自己发的消息：本地记录时间也是旧的
        store.MergeHistory(
            "group:123",
            [new NapCatStoredMessage("55", "旧消息", SelfId, "桌宠", DateTimeOffset.UtcNow.AddMinutes(-10))]);

        var connection = new FakeConnection
        {
            Respond = (action, parameters) => action switch
            {
                "get_msg" => MessageResponse(SelfId, groupId: 123, sentAt: Now - 600),
                "get_group_member_info" => MemberInfoResponse(
                    (long)parameters["user_id"]! == SelfId ? "admin" : "member"),
                _ => Ok(),
            },
        };

        var result = await CreateWithdraw(connection, store)
            .WithdrawAsync(messageId: null, conversationId: "group:123", CancellationToken.None);

        Assert.Contains("55", result);
        Assert.Contains(connection.Calls, call => call.Action == "delete_msg");
        Assert.Empty(store.GetRecentLines("group:123", 10));
    }

    [Fact]
    public async Task AdminCanWithdrawMemberMessageWithoutTimeLimit()
    {
        var store = new NapCatConversationStore(NullLogger.Instance, _root);
        store.RecordMessage("group:123", "77", "违规内容", 10002, "小明", "群 123");

        var connection = new FakeConnection
        {
            Respond = (action, parameters) => action switch
            {
                "get_msg" => MessageResponse(10002, groupId: 123, sentAt: Now - 86400),
                "get_group_member_info" => MemberInfoResponse(
                    (long)parameters["user_id"]! == SelfId ? "admin" : "member"),
                _ => Ok(),
            },
        };

        var result = await CreateWithdraw(connection, store, managedGroups: 123)
            .WithdrawAsync("77", "group:123", CancellationToken.None);

        Assert.Contains("10002", result);
        Assert.Contains(connection.Calls, call => call.Action == "delete_msg");
        Assert.Empty(store.GetRecentLines("group:123", 10));
    }

    [Fact]
    public async Task RefusesWithdrawingAdminMessage()
    {
        var store = new NapCatConversationStore(NullLogger.Instance, _root);
        var connection = new FakeConnection
        {
            Respond = (action, _) => action switch
            {
                "get_msg" => MessageResponse(10003, groupId: 123, sentAt: Now),
                // 机器人自己是管理员，目标也是管理员：不能撤回
                "get_group_member_info" => MemberInfoResponse("admin"),
                _ => Ok(),
            },
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateWithdraw(connection, store, managedGroups: 123)
                .WithdrawAsync("78", "group:123", CancellationToken.None));

        Assert.Contains("群主或管理员", error.Message);
        Assert.DoesNotContain(connection.Calls, call => call.Action == "delete_msg");
    }

    [Fact]
    public async Task RefusesGroupsNotInManagedList()
    {
        var store = new NapCatConversationStore(NullLogger.Instance, _root);
        var connection = new FakeConnection
        {
            Respond = (action, _) => action switch
            {
                "get_msg" => MessageResponse(10002, groupId: 999, sentAt: Now),
                _ => Ok(),
            },
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateWithdraw(connection, store).WithdrawAsync("79", "group:999", CancellationToken.None));

        Assert.Contains("允许管理", error.Message);
        Assert.DoesNotContain(connection.Calls, call => call.Action == "delete_msg");
    }

    private static object MessageResponse(long userId, long groupId, long sentAt)
        => new
        {
            retcode = 0,
            data = new
            {
                user_id = userId,
                group_id = groupId,
                message_type = "group",
                time = sentAt,
                sender = new { user_id = userId },
            },
        };

    private static object MemberInfoResponse(string role)
        => new { retcode = 0, data = new { role } };

    private static object Ok() => new { retcode = 0, data = new { } };

    private static NapCatMessageWithdraw CreateWithdraw(
        FakeConnection connection,
        NapCatConversationStore store,
        params long[] managedGroups)
    {
        var identity = new NapCatSelfIdentity();
        identity.TrySet(SelfId);

        var config = new NapCatConfig { ManagedGroups = [.. managedGroups] };
        return new NapCatMessageWithdraw(NullLogger.Instance, connection, config, store, identity);
    }

    /// <summary>按 action 返回预置 JSON 的连接桩；每次调用都记录下来供断言。</summary>
    private sealed class FakeConnection : INapCatConnection
    {
        public List<(string Action, Dictionary<string, object?> Parameters)> Calls { get; } = [];

        public Func<string, Dictionary<string, object?>, object> Respond { get; set; } =
            (_, _) => new { retcode = 0, data = new { } };

        public bool IsConnected { get; set; } = true;

        public CancellationToken ShutdownToken => CancellationToken.None;

        public event Action? Connected
        {
            add { }
            remove { }
        }

        public void Start(Uri uri)
        {
        }

        public Task ShutdownAsync() => Task.CompletedTask;

        public Task<JsonElement> SendActionAsync(
            string action,
            Dictionary<string, object?> parameters,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((action, parameters));
            var json = JsonSerializer.Serialize(Respond(action, parameters));
            using var document = JsonDocument.Parse(json);
            return Task.FromResult(document.RootElement.Clone());
        }
    }
}
