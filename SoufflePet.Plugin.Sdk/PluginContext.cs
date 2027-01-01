// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace SoufflePet.Plugin.Sdk;

/// <summary>宿主提供给插件的运行环境：由宿主在加载时构造，插件只读使用。</summary>
public sealed class PluginContext(
    string pluginId,
    string pluginDirectory,
    string dataDirectory,
    JsonElement? configuration,
    ILogger logger,
    IPluginUi ui,
    Func<JsonElement, CancellationToken, Task> saveConfiguration,
    Func<string?>? currentSessionId = null)
{
    private readonly Func<string?>? _currentSessionId = currentSessionId;

    /// <summary>插件 id（取自 plugin.json）。</summary>
    public string PluginId { get; } = pluginId;

    /// <summary>插件所在目录的绝对路径。</summary>
    public string PluginDirectory { get; } = pluginDirectory;

    /// <summary>插件可写的用户数据目录（~/.souffle/plugin-data/&lt;id&gt;），用于缓存等运行期数据；目录由插件按需创建。</summary>
    public string DataDirectory { get; } = dataDirectory;

    /// <summary>插件配置：默认值来自 plugin.json 的 config 段，用户保存后由 ~/.souffle/plugin-configs/&lt;id&gt;.json 覆盖。</summary>
    public JsonElement? Configuration { get; } = configuration;

    /// <summary>已按插件 id 分类的日志出口，转发到应用日志。</summary>
    public ILogger Logger { get; } = logger;

    /// <summary>插件 UI 能力：展示插件自定义的声明式界面并等待用户操作；界面不可用、关闭或取消时返回 null。</summary>
    public IPluginUi Ui { get; } = ui;

    /// <summary>
    /// 当前插件工具调用/命令所属的会话 id；不在会话上下文内时为 null。
    /// 用于按会话保存插件状态（例如任务清单与计划模式）。
    /// </summary>
    public string? CurrentSessionId
    {
        get
        {
            var value = _currentSessionId?.Invoke();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }

    /// <summary>
    /// 由插件主动保存自己的配置：宿主写入 plugin-configs 并更新清单配置，不重载当前插件实例。
    /// 插件应同时更新自己的内存状态；之后再次启动或重载时会读到这份新配置。不要在 OnInitializedAsync 中等待它。
    /// </summary>
    public Task SaveConfigurationAsync(JsonElement configuration, CancellationToken cancellationToken = default)
        => saveConfiguration(configuration, cancellationToken);
}
