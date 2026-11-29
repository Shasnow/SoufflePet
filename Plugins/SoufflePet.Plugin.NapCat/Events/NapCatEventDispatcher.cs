// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.NapCat.Common;
using SoufflePet.Plugins.NapCat.Contracts;
using SoufflePet.Plugins.NapCat.Features;

namespace SoufflePet.Plugins.NapCat.Events;

/// <summary>NapCat 事件分派：消息交给路由，加群申请交给自动审批，戳一戳交给响应器。</summary>
internal sealed class NapCatEventDispatcher
{
    private readonly ILogger _logger;
    private readonly INapCatConnection _connection;
    private readonly NapCatMessageRouter _router;
    private readonly NapCatPokeResponder _pokeResponder;
    private readonly NapCatGroupJoinApprover _joinApprover;
    private readonly NapCatSelfIdentity _identity;

    public NapCatEventDispatcher(
        ILogger logger,
        INapCatConnection connection,
        NapCatMessageRouter router,
        NapCatPokeResponder pokeResponder,
        NapCatGroupJoinApprover joinApprover,
        NapCatSelfIdentity identity)
    {
        _logger = logger;
        _connection = connection;
        _router = router;
        _pokeResponder = pokeResponder;
        _joinApprover = joinApprover;
        _identity = identity;
    }

    /// <summary>在 WebSocket 接收线程上同步分派；需要等待 action 的处理放到后台任务。</summary>
    public void Handle(JsonElement root)
    {
        switch (PluginJson.GetString(root, "post_type"))
        {
            case "message":
                _logger.LogDebug("收到 NapCat 消息：{Event}", root.ToString());
                _router.Handle(root);
                break;

            case "notice":
                _logger.LogDebug("收到 NapCat 通知：{Event}", root.ToString());
                // 戳一戳等通知同样带 self_id：不写回的话，重启后首个事件是戳一戳时
                // 自身 QQ 号仍为 0，回复会被记成 UserId=0，下次就找不到「上次回复」。
                _identity.TrySet(PluginJson.GetInt64(root, "self_id"));
                _pokeResponder.Handle(root);
                break;

            case "request":
                // 审批要等待 action 响应，不能在接收循环里同步处理
                var request = root.Clone();
                _ = Task.Run(async () =>
                    {
                        try
                        {
                            await HandleJoinRequestAsync(request, _connection.ShutdownToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // 插件正在卸载，忽略
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "自动审批加群申请失败");
                        }
                    }, CancellationToken.None);
                break;
        }
    }

    private async Task HandleJoinRequestAsync(JsonElement root, CancellationToken cancellationToken)
    {
        if (!_joinApprover.ShouldHandle(root)) return;

        await _joinApprover.HandleAsync(root, cancellationToken).ConfigureAwait(false);
    }
}
