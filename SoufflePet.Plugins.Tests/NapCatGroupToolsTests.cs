// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SoufflePet.Plugins.NapCat.Configuration;
using SoufflePet.Plugins.NapCat.Contracts;
using SoufflePet.Plugins.NapCat.Features;

namespace SoufflePet.Plugins.Tests;

/// <summary>
/// 成员列表是只读查询：不要求群在可管理列表中；禁言等管理操作仍然只能作用于可管理群。
/// </summary>
public sealed class NapCatGroupToolsTests
{
    [Fact]
    public async Task MemberListWorksForAnyGroupWhileManagementStaysRestricted()
    {
        var connection = new FakeConnection
        {
            Respond = (_, _) => new
            {
                retcode = 0,
                data = new object[]
                {
                    new { user_id = 10001, nickname = "小明", card = "班长", role = "owner" },
                    new { user_id = 10002, nickname = "小红", card = string.Empty, role = "member" },
                },
            },
        };

        // 没有配置任何可管理群
        var config = new NapCatConfig();
        var admin = new NapCatGroupAdmin(NullLogger.Instance, connection, config);

        var text = await admin.GetMemberListAsync(123, 50, 0, CancellationToken.None);

        Assert.Contains("10001", text);
        Assert.Contains("群主", text);

        // 同一个群上的管理操作仍应被拒绝
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => admin.BanMemberAsync(123, 10002, 60, CancellationToken.None));
    }

    [Fact]
    public async Task MemberListOnlyRequiresValidGroupId()
    {
        var admin = new NapCatGroupAdmin(NullLogger.Instance, new FakeConnection(), new NapCatConfig());

        await Assert.ThrowsAsync<ArgumentException>(
            () => admin.GetMemberListAsync(0, 50, 0, CancellationToken.None));
    }

    [Fact]
    public void RegistersMemberListWithoutManagedGroups()
    {
        var config = new NapCatConfig();
        var admin = new NapCatGroupAdmin(NullLogger.Instance, new FakeConnection(), config);
        var tools = new List<AIFunction>();

        new NapCatGroupTools(admin, config).Register(tools);

        var names = tools.Select(tool => tool.Name).ToList();
        Assert.Contains("qq_group_member_list", names);
        Assert.DoesNotContain("qq_group_ban_member", names);
    }

    /// <summary>按 action 返回预置 JSON 的连接桩。</summary>
    private sealed class FakeConnection : INapCatConnection
    {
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
            var json = JsonSerializer.Serialize(Respond(action, parameters));
            using var document = JsonDocument.Parse(json);
            return Task.FromResult(document.RootElement.Clone());
        }
    }
}
