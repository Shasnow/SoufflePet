// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.NapCat.Common;
using SoufflePet.Plugins.NapCat.Contracts;

namespace SoufflePet.Plugins.NapCat.Support;

/// <summary>群名展示与懒加载：会话 id 只有群号，展示时按需查一次 get_group_info 并写进会话缓存。</summary>
internal sealed class NapCatGroupNameResolver
{
    private readonly ILogger _logger;
    private readonly INapCatConnection _connection;
    private readonly INapCatHistoryStore _store;

    /// <summary>本次运行里已经查过群名的群号；同一个群不重复请求 get_group_info。</summary>
    private readonly ConcurrentDictionary<long, byte> _lookups = new();

    public NapCatGroupNameResolver(ILogger logger, INapCatConnection connection, INapCatHistoryStore store)
    {
        _logger = logger;
        _connection = connection;
        _store = store;
    }

    /// <summary>群名展示：已缓存群名时用群名，否则退回「群 群号」。</summary>
    public string GetDisplayName(long groupId)
    {
        var name = _store.GetConversationName(NapCatConversationId.ForGroup(groupId));
        return string.IsNullOrEmpty(name) ? $"群 {groupId}" : name;
    }

    /// <summary>没有群名时按需查一次（同一个群每次运行只查一次）；查询在后台进行，不阻塞接收循环。</summary>
    public void Request(long groupId)
    {
        if (groupId <= 0) return;
        if (!string.IsNullOrEmpty(_store.GetConversationName(NapCatConversationId.ForGroup(groupId))))
            return;
        if (!_lookups.TryAdd(groupId, 0)) return;

        _ = ResolveAsync(groupId);
    }

    /// <summary>调 get_group_info 取群名并写进会话缓存；失败时下次启动或消息到来再试。</summary>
    private async Task ResolveAsync(long groupId)
    {
        try
        {
            if (!_connection.IsConnected) return;

            var response = await _connection.SendActionAsync(
                    "get_group_info",
                    new Dictionary<string, object?> { ["group_id"] = groupId })
                .ConfigureAwait(false);
            if (!NapCatResponses.TryGetData(response, out var data)) return;

            var name = PluginJson.GetString(data, "group_name");
            if (_store.SetConversationName(NapCatConversationId.ForGroup(groupId), name))
                _logger.LogInformation("已获取群 {GroupId} 的群名：{Name}", groupId, name);
        }
        catch (OperationCanceledException)
        {
            // 插件正在卸载，忽略
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "获取群 {GroupId} 的群名失败", groupId);
        }
    }
}
