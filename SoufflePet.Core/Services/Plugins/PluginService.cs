// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Serilog;
using SoufflePet.Plugin.Sdk;
using ILoggerFactory = Microsoft.Extensions.Logging.ILoggerFactory;

namespace SoufflePet.Core.Services.Plugins;

/// <summary>插件生命周期管理：发现、加载、启用/禁用、卸载、导入，以及向对话提供插件工具。</summary>
public interface IPluginService : IDisposable
{
    /// <summary>已发现插件的快照（按发现顺序，内置优先）；界面只读。</summary>
    IReadOnlyList<PluginDescriptor> Plugins { get; }

    /// <summary>插件扫描目录：应用目录 plugins 与家目录 .souffle/plugins。</summary>
    IReadOnlyList<string> SearchDirectories { get; }

    /// <summary>用户导入插件的安装目录（~/.souffle/plugins）。</summary>
    string InstallDirectory { get; }

    /// <summary>插件状态或启停变化（可能来自后台线程，界面需切回 UI 线程刷新）。</summary>
    event EventHandler? Changed;

    /// <summary>
    /// 获取已启用插件的工具（懒加载）。<paramref name="reservedNames"/> 是主程序本地工具名，
    /// 插件工具重名时自动加「插件id__」前缀。
    /// </summary>
    Task<IReadOnlyList<AITool>> GetToolsAsync(
        IReadOnlyCollection<string>? reservedNames = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 为本轮回复创建正文处理管线：创建时询问已加载插件是否参与（按模型 id），
    /// 参与插件的异常由管线兜底，原样放行正文。
    /// </summary>
    ResponsePipeline CreateResponsePipeline(string modelId);

    /// <summary>启用或禁用插件：启用立即加载，禁用依次 Shutdown → Unload。</summary>
    Task SetEnabledAsync(string pluginId, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>保存插件配置：写入用户数据目录的插件配置，并让运行中的实例按新配置重新加载。</summary>
    Task SaveConfigAsync(string pluginId, JsonElement config, CancellationToken cancellationToken = default);

    /// <summary>重新扫描插件目录（保留已加载实例的状态）。</summary>
    void Discover();

    /// <summary>从 zip 包导入插件到用户目录；成功后自动启用。</summary>
    PluginInstallResult Install(string archivePath);
}

/// <summary>
/// 插件服务实现：磁盘扫描只读清单，程序集在首次需要工具时才加载；
/// 单插件加载/初始化/调用失败只影响它自己，主程序与其它插件继续工作。
/// </summary>
public sealed partial class PluginService : IPluginService
{
    private static readonly ILogger Logger = Log.ForContext<PluginService>();

    /// <summary>多数模型接口对工具名长度的限制是 64 个字符。</summary>
    private const int MaxToolNameLength = 64;

    private const string ManifestFileName = "plugin.json";

    /// <summary>写入插件配置文件时保持缩进与中文原样，方便用户直接查看。</summary>
    private static readonly JsonSerializerOptions ManifestWriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly SouffleSettings _settings;
    private readonly ILoggerFactory _loggerFactory;
    private readonly PlatformService _platformService;
    private readonly ChatToolAccess _toolAccess;
    private readonly string _configDirectory;
    private readonly string _dataDirectory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _sync = new();
    private readonly List<PluginDescriptor> _descriptors = [];
    private readonly Dictionary<string, LoadedPlugin> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public PluginService(
        SouffleSettings settings,
        ILoggerFactory loggerFactory,
        PlatformService platformService,
        ChatToolAccess toolAccess)
    {
        _settings = settings;
        _loggerFactory = loggerFactory;
        _platformService = platformService;
        _toolAccess = toolAccess;
        BuiltInDirectory = Path.Combine(AppContext.BaseDirectory, "plugins");
        InstallDirectory = SoufflePaths.Plugins;
        // 配置独立存放：插件目录（尤其是内置插件的 bin/plugins）会在重新构建时被覆盖；
        // 与其它用户数据一样走 SOUFFLEPET_DATA_DIR，便于验收隔离。
        _configDirectory = SoufflePaths.PluginConfigs;
        // 插件运行期数据（会话缓存等）与配置分开，重建插件或清空配置都不会丢缓存。
        _dataDirectory = SoufflePaths.PluginData;
        Discover();
        _ = Task.Run(PreloadEnabledAsync);
    }

    /// <summary>启动后在后台加载已启用插件，插件窗口无需先禁用再启用即可看到工具列表。</summary>
    private async Task PreloadEnabledAsync()
    {
        try
        {
            await GetToolsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "preload enabled plugins failed");
        }
    }

    public string InstallDirectory { get; }

    /// <summary>随主程序发布的插件目录（应用目录下 plugins）。</summary>
    public string BuiltInDirectory { get; }

    public IReadOnlyList<string> SearchDirectories => [BuiltInDirectory, InstallDirectory];

    public IReadOnlyList<PluginDescriptor> Plugins
    {
        get { lock (_sync) return [.. _descriptors]; }
    }

    public event EventHandler? Changed;

    public void Discover()
    {
        var found = ScanDirectories();

        lock (_sync)
        {
            var existing = _descriptors.ToDictionary(d => d.Manifest.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var descriptor in found)
            {
                if (!existing.TryGetValue(descriptor.Manifest.Id, out var old)) continue;
                // 同一插件重扫：清单以磁盘为准，运行期状态沿用
                descriptor.Enabled = old.Enabled;
                descriptor.State = old.State;
                descriptor.Error = old.Error;
                descriptor.ToolNames = old.ToolNames;
                descriptor.FailureCount = old.FailureCount;
            }

            _descriptors.Clear();
            _descriptors.AddRange(found);
        }

        RaiseChanged();
    }

    public async Task<IReadOnlyList<AITool>> GetToolsAsync(
        IReadOnlyCollection<string>? reservedNames = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var changed = false;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var usedNames = new HashSet<string>(reservedNames ?? [], StringComparer.OrdinalIgnoreCase);
            var tools = new List<AITool>();

            foreach (var descriptor in Snapshot())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!descriptor.Enabled) continue;

                if (!_loaded.ContainsKey(descriptor.Manifest.Id))
                {
                    await LoadAsync(descriptor, cancellationToken).ConfigureAwait(false);
                    changed = true;
                }

                if (!_loaded.TryGetValue(descriptor.Manifest.Id, out var loaded)) continue;

                var timeout = TimeSpan.FromSeconds(Math.Clamp(descriptor.Manifest.TimeoutSeconds, 1, 300));
                var approvalTools = descriptor.Manifest.ApprovalTools is { Count: > 0 } declared
                    ? new HashSet<string>(declared, StringComparer.OrdinalIgnoreCase)
                    : null;
                foreach (var tool in loaded.Tools)
                {
                    var name = UniqueToolName(descriptor.Manifest.Id, tool.Name, usedNames);
                    var requiresApproval = approvalTools?.Contains(tool.Name) == true;
                    tools.Add(new PluginToolGuard(
                        tool, name, this, descriptor.Manifest.Id, timeout, _toolAccess, requiresApproval));
                }
            }

            return tools;
        }
        finally
        {
            _gate.Release();
            if (changed) RaiseChanged();
        }
    }

    public ResponsePipeline CreateResponsePipeline(string modelId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 先取快照再调用插件代码，避免持有锁执行外部逻辑
        List<(string Id, PluginBase Plugin)> plugins = [];
        lock (_sync)
        {
            foreach (var descriptor in _descriptors)
            {
                if (!descriptor.Enabled) continue;
                if (!_loaded.TryGetValue(descriptor.Manifest.Id, out var loaded)) continue;
                plugins.Add((descriptor.Manifest.Id, loaded.Instance));
            }
        }

        var participants = new List<ResponsePipeline.Participant>();
        foreach (var (id, plugin) in plugins)
        {
            try
            {
                if (plugin.BeginResponse(modelId))
                    participants.Add(new ResponsePipeline.Participant(this, id, plugin));
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "plugin {Plugin} begin response failed", id);
                RecordFailure(id, $"响应开始失败：{ex.Message}");
            }
        }

        return new ResponsePipeline(participants);
    }

}