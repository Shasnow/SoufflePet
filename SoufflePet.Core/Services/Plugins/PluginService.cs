// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Serilog;
using SoufflePet.Plugin.Sdk;
using ILoggerFactory = Microsoft.Extensions.Logging.ILoggerFactory;

namespace SoufflePet.Core.Services.Plugins;

/// <summary>插件命令登记：插件 id + 插件声明的命令（宿主命令目录合并时使用）。</summary>
public sealed record PluginCommandRegistration(string PluginId, PluginSlashCommand Command);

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

    /// <summary>当前已加载插件提供的通用工具拦截器快照（按 Order 升序，同值按插件发现顺序）。</summary>
    IReadOnlyList<IToolInterceptor> GetToolInterceptors();

    /// <summary>
    /// 获取已启用插件注册的斜杠命令（需要时先加载插件，按插件发现顺序）。
    /// 内置命令的同名/别名冲突由命令层处理。
    /// </summary>
    Task<IReadOnlyList<PluginCommandRegistration>> GetCommandsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 收集按会话贡献的本轮用户消息提醒（实现了 <see cref="IPromptContextContributor" /> 的已加载插件，按顺序）。
    /// 需要时先加载已启用插件；单个插件抛异常只记日志并跳过。
    /// </summary>
    Task<IReadOnlyList<string>> BuildUserMessageRemindersAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>会话被删除后通知插件清理该会话状态，并移除该会话的全部会话级插件插槽。</summary>
    Task NotifySessionDeletedAsync(string sessionId, CancellationToken cancellationToken = default);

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

    /// <summary>删除会话墓碑的上限：停用插件重新启用/重启后据此清理遗留状态，文件保持有界。</summary>
    private const int MaxDeletedSessionTombstones = 200;

    private const string DeletedSessionsFileName = ".deleted-sessions.json";

    private readonly SouffleSettings _settings;
    private readonly ILoggerFactory _loggerFactory;
    private readonly PlatformService _platformService;
    private readonly PluginUiService _pluginUi;
    private readonly string _configDirectory;
    private readonly string _dataDirectory;
    private readonly string _deletedSessionsPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _configGate = new(1, 1);
    private readonly Lock _sync = new();
    private readonly List<PluginDescriptor> _descriptors = [];
    private readonly Dictionary<string, LoadedPlugin> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IToolInterceptor> _interceptors = [];
    private readonly HashSet<string> _deletedSessions = new(StringComparer.Ordinal);
    private readonly Queue<string> _deletedSessionOrder = new();
    private bool _disposed;

    public PluginService(
        SouffleSettings settings,
        ILoggerFactory loggerFactory,
        PlatformService platformService,
        PluginUiService pluginUi)
    {
        _settings = settings;
        _loggerFactory = loggerFactory;
        _platformService = platformService;
        _pluginUi = pluginUi;
        BuiltInDirectory = Path.Combine(AppContext.BaseDirectory, "plugins");
        InstallDirectory = SoufflePaths.Plugins;
        // 配置独立存放：插件目录（尤其是内置插件的 bin/plugins）会在重新构建时被覆盖；
        // 与其它用户数据一样走 SOUFFLEPET_DATA_DIR，便于验收隔离。
        _configDirectory = SoufflePaths.PluginConfigs;
        // 插件运行期数据（会话缓存等）与配置分开，重建插件或清空配置都不会丢缓存。
        _dataDirectory = SoufflePaths.PluginData;
        _deletedSessionsPath = Path.Combine(_dataDirectory, DeletedSessionsFileName);
        LoadDeletedSessions();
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

                var timeout = TimeSpan.FromSeconds(Math.Clamp(descriptor.Manifest.TimeoutSeconds, 1, 3600));
                foreach (var tool in loaded.Tools)
                {
                    var name = UniqueToolName(descriptor.Manifest.Id, tool.Name, usedNames);
                    tools.Add(new PluginToolGuard(tool, name, this, descriptor.Manifest.Id, timeout));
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

    public IReadOnlyList<IToolInterceptor> GetToolInterceptors()
    {
        lock (_sync) return [.. _interceptors.OrderBy(interceptor => interceptor.Order)];
    }

    public async Task<IReadOnlyList<PluginCommandRegistration>> GetCommandsAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureEnabledPluginsLoadedAsync(cancellationToken).ConfigureAwait(false);

        var result = new List<PluginCommandRegistration>();
        foreach (var descriptor in Snapshot())
        {
            if (!descriptor.Enabled) continue;
            LoadedPlugin? loaded;
            lock (_sync)
            {
                if (!_loaded.TryGetValue(descriptor.Manifest.Id, out loaded)) continue;
            }

            foreach (var command in loaded.Commands)
                result.Add(new PluginCommandRegistration(descriptor.Manifest.Id, command));
        }

        return result;
    }

    public async Task<IReadOnlyList<string>> BuildUserMessageRemindersAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return [];

        await EnsureEnabledPluginsLoadedAsync(cancellationToken).ConfigureAwait(false);

        List<(string Id, PluginBase Instance)> plugins = [];
        foreach (var descriptor in Snapshot())
        {
            if (!descriptor.Enabled) continue;
            lock (_sync)
            {
                if (_loaded.TryGetValue(descriptor.Manifest.Id, out var loaded))
                    plugins.Add((descriptor.Manifest.Id, loaded.Instance));
            }
        }

        var reminders = new List<string>();
        foreach (var (id, plugin) in plugins)
        {
            if (plugin is not IPromptContextContributor contributor) continue;
            try
            {
                var text = contributor.BuildUserMessageReminder(sessionId);
                if (!string.IsNullOrWhiteSpace(text)) reminders.Add(text.Trim());
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "plugin {Plugin} build user message reminder failed", id);
            }
        }

        return reminders;
    }

    public async Task NotifySessionDeletedAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;

        RememberDeletedSession(sessionId);
        _pluginUi.UnregisterSession(sessionId);

        List<(string Id, PluginBase Instance)> plugins = [];
        lock (_sync)
        {
            foreach (var descriptor in _descriptors)
            {
                if (!descriptor.Enabled) continue;
                if (_loaded.TryGetValue(descriptor.Manifest.Id, out var loaded))
                    plugins.Add((descriptor.Manifest.Id, loaded.Instance));
            }
        }

        foreach (var (id, plugin) in plugins)
        {
            if (plugin is not ISessionLifecycle lifecycle) continue;
            try
            {
                await lifecycle.OnSessionDeletedAsync(sessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "plugin {Plugin} session deleted cleanup failed", id);
            }
        }
    }

    private void LoadDeletedSessions()
    {
        try
        {
            if (!File.Exists(_deletedSessionsPath)) return;
            var ids = JsonSerializer.Deserialize<string[]>(File.ReadAllText(_deletedSessionsPath));
            if (ids is null) return;

            lock (_sync)
            {
                foreach (var id in ids)
                {
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    if (_deletedSessions.Add(id)) _deletedSessionOrder.Enqueue(id);
                }

                TrimDeletedSessionsLocked();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Logger.Warning(ex, "读取已删除会话墓碑失败 path={Path}", _deletedSessionsPath);
        }
    }

    private void RememberDeletedSession(string sessionId)
    {
        lock (_sync)
        {
            if (!_deletedSessions.Add(sessionId)) return;
            _deletedSessionOrder.Enqueue(sessionId);
            TrimDeletedSessionsLocked();
        }

        PersistDeletedSessions();
    }

    private void TrimDeletedSessionsLocked()
    {
        while (_deletedSessionOrder.Count > MaxDeletedSessionTombstones)
        {
            var oldest = _deletedSessionOrder.Dequeue();
            _deletedSessions.Remove(oldest);
        }
    }

    private void PersistDeletedSessions()
    {
        string[] ids;
        lock (_sync) ids = [.. _deletedSessionOrder];

        try
        {
            var directory = Path.GetDirectoryName(_deletedSessionsPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(_deletedSessionsPath, JsonSerializer.Serialize(ids));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "写入已删除会话墓碑失败 path={Path}", _deletedSessionsPath);
        }
    }

    private string[] SnapshotDeletedSessions()
    {
        lock (_sync) return [.. _deletedSessions];
    }

    /// <summary>确保所有已启用插件都已加载（插件命令 / 消息提醒在工具调用之前也可能需要插件实例）。</summary>
    private async Task EnsureEnabledPluginsLoadedAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var changed = false;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (var descriptor in Snapshot())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!descriptor.Enabled) continue;
                if (_loaded.ContainsKey(descriptor.Manifest.Id)) continue;

                await LoadAsync(descriptor, cancellationToken).ConfigureAwait(false);
                changed = true;
            }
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