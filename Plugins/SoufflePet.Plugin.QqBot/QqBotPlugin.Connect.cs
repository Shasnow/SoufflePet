// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;
using SoufflePet.Plugins.QqBot.Transport;

namespace SoufflePet.Plugins.QqBot;

/// <summary>扫码连接：在左侧导航栏页面里展示二维码，扫码成功后写入 AppID / Secret 并连接网关。</summary>
public sealed partial class QqBotPlugin
{
    private const string ConnectPageId = "connect";
    private const string ConnectAction = "qr-connect";
    private const string CancelQrAction = "qr-cancel";
    private const string QrSource = "soufflepet";

    /// <summary>轮询扫码结果的间隔，与官方 SDK 一致。</summary>
    private static readonly TimeSpan QrPollInterval = TimeSpan.FromSeconds(2);

    /// <summary>单次扫码流程的最长持续时间，超时后自动结束后台轮询。</summary>
    private static readonly TimeSpan QrConnectTimeout = TimeSpan.FromMinutes(5);

    private enum QrConnectState
    {
        Idle,
        Waiting,
        Success,
        Error,
    }

    private QqQrConnectClient? _qrClient;
    private QrConnectState _qrState = QrConnectState.Idle;
    private string? _qrUrl;
    private string? _qrError;
    private CancellationTokenSource? _qrCts;
    private Task? _qrTask;

    private async Task RegisterConnectPageAsync(CancellationToken cancellationToken)
    {
        await Context.Ui.RegisterSlotAsync(
            PluginUiSlots.SidebarPage,
            ConnectPageId,
            BuildConnectPageView(),
            OnConnectPageActionAsync,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task UpdateConnectPageAsync()
    {
        await Context.Ui.UpdateSlotAsync(
            PluginUiSlots.SidebarPage,
            ConnectPageId,
            BuildConnectPageView(),
            CancellationToken.None).ConfigureAwait(false);
    }

    private PluginUiView BuildConnectPageView()
    {
        QrConnectState state;
        string? url;
        string? error;
        string appId;
        bool configured;
        lock (_sync)
        {
            state = _qrState;
            url = _qrUrl;
            error = _qrError;
            appId = _appId;
            configured = _appId.Length > 0 && _clientSecret.Length > 0;
        }

        var children = new List<PluginUiNode>();
        switch (state)
        {
            case QrConnectState.Waiting when url is not null:
                children.Add(PluginUi.Text("使用手机 QQ 扫码并确认绑定", weight: "semibold"));
                children.Add(PluginUi.Image(QrCodeSvg.CreateDataUrl(url), alt: "扫码连接二维码"));
                children.Add(PluginUi.Text("二维码过期会自动刷新，5 分钟内未完成将自动结束", tone: "muted"));
                children.Add(PluginUi.Button(CancelQrAction, "取消扫码"));
                break;

            case QrConnectState.Waiting:
                children.Add(PluginUi.Text("正在获取二维码…", tone: "muted"));
                children.Add(PluginUi.Button(CancelQrAction, "取消扫码"));
                break;

            case QrConnectState.Success:
                children.Add(PluginUi.Text("扫码成功，已保存机器人凭据并连接", weight: "semibold"));
                children.Add(PluginUi.Text($"AppID：{appId}", tone: "muted"));
                children.Add(PluginUi.Button(ConnectAction, "重新扫码"));
                break;

            case QrConnectState.Error:
                children.Add(PluginUi.Text("扫码连接失败", tone: "danger", weight: "semibold"));
                children.Add(PluginUi.Text(error ?? "未知错误", tone: "muted"));
                children.Add(PluginUi.Button(ConnectAction, "重试", "primary"));
                break;

            default:
                children.Add(PluginUi.Text(
                    configured ? $"已配置：{appId}" : "尚未配置机器人凭据",
                    tone: configured ? "default" : "warning",
                    weight: "semibold"));
                children.Add(PluginUi.Text("用手机 QQ 扫码获取 AppID 与 Secret，无需手动填写", tone: "muted"));
                children.Add(PluginUi.Button(
                    ConnectAction,
                    configured ? "重新扫码" : "扫码连接",
                    "primary"));
                break;
        }

        return PluginUi.Page(
            "QQ 机器人",
            PluginUi.Stack(8, [.. children]),
            icon: "settings",
            description: "通过手机 QQ 扫码连接官方机器人，自动保存 AppID 与 Secret。");
    }

    private async Task OnConnectPageActionAsync(PluginUiResult result)
    {
        switch (result.ActionId)
        {
            case ConnectAction:
                StartQrConnect();
                break;

            case CancelQrAction:
                _ = CancelQrConnectCore();
                lock (_sync)
                {
                    _qrState = QrConnectState.Idle;
                    _qrUrl = null;
                    _qrError = null;
                }

                await UpdateConnectPageAsync().ConfigureAwait(false);
                break;

            default:
                break;
        }
    }

    private void StartQrConnect()
    {
        _ = CancelQrConnectCore();

        lock (_sync)
        {
            _qrState = QrConnectState.Waiting;
            _qrUrl = null;
            _qrError = null;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            cts.CancelAfter(QrConnectTimeout);
            _qrCts = cts;
            _qrTask = Task.Run(() => RunQrConnectAsync(cts), CancellationToken.None);
        }

        _ = UpdateConnectPageAsync();
    }

    private async Task RunQrConnectAsync(CancellationTokenSource cts)
    {
        try
        {
            var client = _qrClient ??= new QqQrConnectClient(_http, Context.Logger);
            while (!cts.Token.IsCancellationRequested)
            {
                var task = await client.CreateBindTaskAsync(cts.Token).ConfigureAwait(false);
                var url = client.BuildConnectUrl(task.TaskId, QrSource);
                lock (_sync)
                {
                    if (!ReferenceEquals(_qrCts, cts)) return;
                    _qrState = QrConnectState.Waiting;
                    _qrUrl = url;
                }

                await UpdateConnectPageAsync().ConfigureAwait(false);

                while (!cts.Token.IsCancellationRequested)
                {
                    await Task.Delay(QrPollInterval, cts.Token).ConfigureAwait(false);

                    QqQrBindResult result;
                    try
                    {
                        result = await client.PollBindResultAsync(task.TaskId, cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Context.Logger.LogDebug(ex, "轮询 QQ 机器人扫码结果失败，稍后重试");
                        continue;
                    }

                    if (result.Status == QqQrBindStatus.Expired)
                    {
                        Context.Logger.LogInformation("QQ 机器人扫码二维码已过期，正在刷新");
                        break;
                    }

                    if (result.Status != QqQrBindStatus.Completed) continue;

                    if (string.IsNullOrWhiteSpace(result.AppId) || string.IsNullOrWhiteSpace(result.EncryptedSecret))
                        throw new InvalidOperationException("扫码结果缺少机器人凭据");

                    var secret = QqQrConnectClient.DecryptSecret(result.EncryptedSecret, task.Key);
                    await ApplyQrCredentialsAsync(result.AppId, secret, cts.Token).ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            var timedOut = false;
            lock (_sync)
            {
                if (ReferenceEquals(_qrCts, cts))
                {
                    timedOut = true;
                    _qrState = QrConnectState.Error;
                    _qrError = "扫码超时，请重新点击扫码连接";
                    _qrUrl = null;
                }
            }

            if (timedOut) await UpdateConnectPageAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Context.Logger.LogWarning(ex, "QQ 机器人扫码连接失败");
            lock (_sync)
            {
                if (!ReferenceEquals(_qrCts, cts)) return;
                _qrState = QrConnectState.Error;
                _qrError = ex.Message;
                _qrUrl = null;
            }

            await UpdateConnectPageAsync().ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_qrCts, cts))
                {
                    _qrCts = null;
                    _qrTask = null;
                }
            }

            cts.Dispose();
        }
    }

    private async Task ApplyQrCredentialsAsync(string appId, string secret, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return;

        await Context.SaveConfigurationAsync(
                JsonSerializer.SerializeToElement(new { appId, clientSecret = secret }),
                cancellationToken)
            .ConfigureAwait(false);

        lock (_sync)
        {
            _appId = appId;
            _clientSecret = secret;
        }

        Context.Logger.LogInformation("QQ 机器人扫码绑定成功，AppID {AppId}", appId);

        if (cancellationToken.IsCancellationRequested) return;
        await RestartGatewayAsync().ConfigureAwait(false);

        lock (_sync)
        {
            if (cancellationToken.IsCancellationRequested) return;
            _qrState = QrConnectState.Success;
            _qrUrl = null;
            _qrError = null;
        }

        await UpdateConnectPageAsync().ConfigureAwait(false);
    }

    private Task? CancelQrConnectCore()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_sync)
        {
            cts = _qrCts;
            task = _qrTask;
            _qrCts = null;
            _qrTask = null;
        }

        if (cts is null) return task;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 轮询任务已自行结束
        }

        return task;
    }

    /// <summary>按当前配置启动网关；凭据缺失或地址无效时只记录日志，不发起连接。</summary>
    private void StartGateway()
    {
        if (_stopped) return;

        string appId;
        string clientSecret;
        string apiBaseUrl;
        string wsUrl;
        lock (_sync)
        {
            appId = _appId;
            clientSecret = _clientSecret;
            apiBaseUrl = _apiBaseUrl;
            wsUrl = _wsUrl;
        }

        if (appId.Length == 0 || clientSecret.Length == 0)
        {
            Context.Logger.LogWarning("QQ 机器人尚未配置 appId / clientSecret，插件保持注册但不会连接");
            return;
        }

        if (!Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var apiBase)
            || apiBase.Scheme is not ("http" or "https"))
        {
            Context.Logger.LogWarning("QQ 机器人 API 地址无效：{Url}，插件不会发起连接", apiBaseUrl);
            return;
        }

        if (!Uri.TryCreate(wsUrl, UriKind.Absolute, out var wsUri)
            || wsUri.Scheme is not ("ws" or "wss"))
        {
            Context.Logger.LogWarning("QQ 机器人 WebSocket 地址无效：{Url}，插件不会发起连接", wsUrl);
            return;
        }

        var api = new QqApiClient(appId, clientSecret, apiBaseUrl, Context.Logger);
        var gateway = new QqGateway(wsUri, api.GetAccessTokenAsync, HandleDispatchAsync, Context.Logger);
        var gatewayCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var pump = Task.Run(() => gateway.RunAsync(gatewayCts.Token), CancellationToken.None);
        lock (_sync)
        {
            _api = api;
            _gateway = gateway;
            _gatewayCts = gatewayCts;
            _pump = pump;
        }

        Context.Logger.LogInformation(
            "QQ 机器人平台将连接 {Url}；单聊白名单 {Users} 个，群白名单 {Groups} 个",
            wsUrl,
            _allowedUsers.Count,
            _allowedGroups.Count);
    }

    /// <summary>扫码拿到新凭据后重启网关：停掉旧连接，再按新凭据启动。</summary>
    private async Task RestartGatewayAsync()
    {
        if (_stopped) return;

        QqApiClient? previousApi;
        QqGateway? previousGateway;
        CancellationTokenSource? previousCts;
        Task? previousPump;
        lock (_sync)
        {
            previousApi = _api;
            previousGateway = _gateway;
            previousCts = _gatewayCts;
            previousPump = _pump;
            _api = null;
            _gateway = null;
            _gatewayCts = null;
            _pump = null;
        }

        try
        {
            previousCts?.Cancel();
            if (previousGateway is not null)
                await previousGateway.CloseAsync().ConfigureAwait(false);

            if (previousPump is not null)
            {
                try
                {
                    await previousPump.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    Context.Logger.LogDebug("等待旧 QQ 网关退出超时");
                }
                catch (Exception ex)
                {
                    Context.Logger.LogDebug(ex, "等待旧 QQ 网关退出时出错");
                }
            }
        }
        finally
        {
            previousCts?.Dispose();
            previousApi?.Dispose();
        }

        StartGateway();
    }
}
