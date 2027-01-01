// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using SoufflePet.Core.Services.Tools;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Core.Services.Plugins;

/// <summary>插件发现、配置合并与程序集加载/卸载。</summary>
public sealed partial class PluginService
{
    private List<PluginDescriptor> ScanDirectories()
    {
        var found = new List<PluginDescriptor>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (root, isBuiltIn) in new[] { (BuiltInDirectory, true), (InstallDirectory, false) })
        {
            if (!Directory.Exists(root)) continue;

            try
            {
                foreach (var directory in Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
                {
                    var manifestPath = Path.Combine(directory, ManifestFileName);
                    if (!File.Exists(manifestPath)) continue;

                    PluginManifest manifest;
                    try
                    {
                        manifest = PluginManifest.Load(manifestPath);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning(ex, "parse plugin manifest {Path} failed", manifestPath);
                        continue;
                    }

                    if (manifest.Validate() is { } error)
                    {
                        Logger.Warning("plugin manifest {Path} invalid: {Error}", manifestPath, error);
                        continue;
                    }

                    // 独立配置文件只保存用户改动过的值，加载时与清单默认值合并：
                    // 这样清单后续新增配置项或调整默认值仍然生效。
                    if (LoadStoredConfig(manifest.Id) is { } storedConfig)
                        manifest.Config = MergeConfig(manifest.Config, storedConfig);

                    if (!seen.Add(manifest.Id))
                    {
                        Logger.Debug("duplicate plugin {Plugin} ignored ({Directory})", manifest.Id, directory);
                        continue;
                    }

                    var enabled = !_settings.DisabledPlugins
                        .Any(id => string.Equals(id, manifest.Id, StringComparison.OrdinalIgnoreCase));

                    found.Add(new PluginDescriptor
                    {
                        Manifest = manifest,
                        Directory = Path.GetFullPath(directory),
                        IsBuiltIn = isBuiltIn,
                        Enabled = enabled,
                        State = enabled ? PluginState.Discovered : PluginState.Disabled,
                    });
                }
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "scan plugin directory {Directory} failed", root);
            }
        }

        return found;
    }

    /// <summary>插件配置文件的路径：用户数据目录下的 plugin-configs/&lt;id&gt;.json。</summary>
    private string ConfigPath(string pluginId)
        => Path.Combine(_configDirectory, pluginId + ".json");

    /// <summary>
    /// 把用户保存的配置叠加到清单默认值上：只为用户改过的键覆盖默认值，
    /// 清单新增的键仍使用新默认值，不会因旧的配置文件而缺失。
    /// </summary>
    private static JsonElement? MergeConfig(JsonElement? defaults, JsonElement stored)
    {
        if (defaults is not { ValueKind: JsonValueKind.Object } baseConfig
            || stored.ValueKind != JsonValueKind.Object)
        {
            return stored;
        }

        var merged = JsonNode.Parse(baseConfig.GetRawText()) as JsonObject ?? new JsonObject();
        if (JsonNode.Parse(stored.GetRawText()) is JsonObject overlay)
        {
            foreach (var (key, value) in overlay)
                merged[key] = value?.DeepClone();
        }

        return JsonSerializer.SerializeToElement(merged);
    }

    /// <summary>读取用户保存的插件配置；文件不存在或无法解析时返回 null，回退到清单里的默认配置。</summary>
    private JsonElement? LoadStoredConfig(string pluginId)
    {
        var path = ConfigPath(pluginId);
        if (!File.Exists(path)) return null;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.Clone()
                : null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "读取插件配置 {Path} 失败", path);
            return null;
        }
    }

    /// <summary>加载并初始化单个插件；失败只标记该插件（调用方须持有 <see cref="_gate"/>）。</summary>
    private async Task LoadAsync(PluginDescriptor descriptor, CancellationToken cancellationToken)
    {
        var id = descriptor.Manifest.Id;
        descriptor.State = PluginState.Loading;
        descriptor.Error = null;

        PluginLoadContext? context = null;
        try
        {
            var assemblyPath = Path.GetFullPath(Path.Combine(descriptor.Directory, descriptor.Manifest.Assembly));
            if (!File.Exists(assemblyPath))
                throw new FileNotFoundException($"找不到插件程序集 {descriptor.Manifest.Assembly}", assemblyPath);

            context = new PluginLoadContext(id, assemblyPath);
            var assembly = context.LoadFromAssemblyPath(assemblyPath);
            var type = ResolveEntryType(assembly, descriptor.Manifest.EntryType);
            if (Activator.CreateInstance(type) is not PluginBase instance)
                throw new InvalidOperationException($"入口类型 {type.FullName} 不是有效的插件");

            var pluginContext = new PluginContext(
                descriptor.Manifest.Id,
                descriptor.Directory,
                Path.Combine(_dataDirectory, descriptor.Manifest.Id),
                descriptor.Manifest.Config,
                _loggerFactory.CreateLogger($"Plugin.{id}"),
                new ScopedPluginUi(_pluginUi, id),
                (config, ct) => SavePluginConfigurationAsync(id, config, ct),
                () => ToolInvocationContext.CurrentSessionId);
            await instance.InitializeAsync(pluginContext, cancellationToken).ConfigureAwait(false);

            // 工具与命令由插件在钩子里自行添加；只做后处理、不提供工具的插件同样允许
            List<AIFunction> builtTools = [];
            instance.BuildTools(builtTools);
            List<PluginSlashCommand> builtCommands = [];
            instance.BuildCommands(builtCommands);

            _loaded[id] = new LoadedPlugin(id, context, instance, builtTools, builtCommands);
            context = null; // 所有权移交，禁用时再卸载

            // 插件同时实现了消息平台接口时，交给平台服务统一收发
            if (instance is IMessagePlatform platform) RegisterPlatform(id, platform);
            if (instance is IToolInterceptor interceptor) RegisterInterceptor(id, interceptor);

            // 插件停用期间/应用重启前删除的会话：加载后补发一次清理，避免恢复出已删除会话的状态与插槽
            if (instance is ISessionLifecycle lifecycle)
            {
                foreach (var deletedSessionId in SnapshotDeletedSessions())
                {
                    try
                    {
                        await lifecycle.OnSessionDeletedAsync(deletedSessionId, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning(ex, "plugin {Plugin} replay session deletion failed session={Session}",
                            id, deletedSessionId);
                    }
                }
            }

            descriptor.ToolNames = [.. builtTools.Select(t => t.Name)];
            descriptor.State = PluginState.Enabled;
            Logger.Information("plugin {Plugin} loaded with {Count} tools and {Commands} commands",
                id, descriptor.ToolNames.Count, builtCommands.Count);
        }
        catch (Exception ex)
        {
            context?.Unload();
            _pluginUi.UnregisterPlugin(id);
            descriptor.State = PluginState.Failed;
            descriptor.Error = Unwrap(ex).Message;
            descriptor.ToolNames = [];
            Logger.Error(ex, "load plugin {Plugin} failed", id);
        }
    }

    /// <summary>停用插件：先让插件清理，再卸载加载上下文（调用方须持有 <see cref="_gate"/>）。</summary>
    private async Task UnloadAsync(PluginDescriptor descriptor)
    {
        var id = descriptor.Manifest.Id;
        if (_loaded.Remove(id, out var loaded))
        {
            try
            {
                await loaded.Instance.ShutdownAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "plugin {Plugin} shutdown failed", id);
            }

            if (loaded.Instance is IMessagePlatform platform) _platformService.Unregister(platform);
            if (loaded.Instance is IToolInterceptor interceptor) UnregisterInterceptor(interceptor);
            _pluginUi.UnregisterPlugin(id);

            UnloadContext(loaded.Context);
        }

        descriptor.ToolNames = [];
        descriptor.Error = null;
        descriptor.State = PluginState.Disabled;
        Logger.Information("plugin {Plugin} disabled", id);
    }

    /// <summary>工具超时或抛异常时由守卫回调：累计次数并通知界面。</summary>
    internal void RecordFailure(string pluginId, string message)
    {
        lock (_sync)
        {
            var descriptor = _descriptors
                .FirstOrDefault(d => string.Equals(d.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
            if (descriptor is null) return;
            descriptor.FailureCount++;
        }

        Logger.Warning("plugin {Plugin} tool failure: {Message}", pluginId, message);
        RaiseChanged();
    }

    private void UpdateDisabledSetting(string pluginId, bool disabled)
    {
        var list = new List<string>(_settings.DisabledPlugins);
        var index = list.FindIndex(id => string.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase));

        if (disabled)
        {
            if (index >= 0) return;
            list.Add(pluginId);
        }
        else
        {
            if (index < 0) return;
            list.RemoveAt(index);
        }

        // 赋值触发 PropertyChanged，持久化由 App 组合根统一处理
        _settings.DisabledPlugins = list;
    }

    private bool IsLoaded(string pluginId)
    {
        lock (_sync) return _loaded.ContainsKey(pluginId);
    }

    private List<PluginDescriptor> Snapshot()
    {
        lock (_sync) return [.. _descriptors];
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>把插件提供的消息平台交给平台服务；Id 读取失败只记录日志，不影响插件加载结果。</summary>
    private void RegisterPlatform(string pluginId, IMessagePlatform platform)
    {
        try
        {
            _platformService.Register(platform);
            Logger.Information("plugin {Plugin} registered message platform {Platform}", pluginId, platform.Id);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "plugin {Plugin} register message platform failed", pluginId);
        }
    }

    private void RegisterInterceptor(string pluginId, IToolInterceptor interceptor)
    {
        lock (_sync)
        {
            if (_interceptors.Any(item => ReferenceEquals(item, interceptor))) return;
            _interceptors.Add(interceptor);
        }

        Logger.Information("plugin {Plugin} registered tool interceptor", pluginId);
    }

    private void UnregisterInterceptor(IToolInterceptor interceptor)
    {
        lock (_sync) _interceptors.RemoveAll(item => ReferenceEquals(item, interceptor));
    }

    /// <summary>卸载加载上下文并尽力回收（JIT 局部变量可能短暂持有引用，属正常现象）。</summary>
    private static void UnloadContext(PluginLoadContext? context)
    {
        context?.Unload();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static Type ResolveEntryType(Assembly assembly, string? entryType)
    {
        if (!string.IsNullOrWhiteSpace(entryType))
        {
            var type = assembly.GetType(entryType.Trim(), throwOnError: false)
                ?? throw new InvalidOperationException($"找不到入口类型 {entryType}");
            return EnsurePluginType(type);
        }

        var candidates = assembly.GetTypes()
            .Where(t => typeof(PluginBase).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false })
            .ToList();

        return candidates.Count switch
        {
            1 => candidates[0],
            0 => throw new InvalidOperationException("程序集里没有 PluginBase 子类"),
            _ => throw new InvalidOperationException("程序集里有多个 PluginBase 子类，请在 plugin.json 里指定 entryType"),
        };
    }

    private static Type EnsurePluginType(Type type) =>
        typeof(PluginBase).IsAssignableFrom(type) && !type.IsAbstract
            ? type
            : throw new InvalidOperationException($"入口类型 {type.FullName} 没有继承 PluginBase");

    /// <summary>插件工具与已有工具重名时加「插件id__工具名」前缀并做 ASCII 净化。</summary>
    private static string UniqueToolName(string pluginId, string toolName, HashSet<string> usedNames)
    {
        if (usedNames.Add(toolName)) return toolName;

        var raw = $"{SanitizeName(pluginId, "plugin")}__{SanitizeName(toolName, "tool")}";
        if (raw.Length > MaxToolNameLength) raw = raw[..MaxToolNameLength];

        var name = raw;
        for (var i = 2; !usedNames.Add(name); i++)
        {
            var suffix = $"_{i}";
            name = raw.Length + suffix.Length <= MaxToolNameLength
                ? raw + suffix
                : raw[..(MaxToolNameLength - suffix.Length)] + suffix;
        }

        return name;
    }

    private static string SanitizeName(string value, string fallback)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
            builder.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_');

        var name = builder.ToString().Trim('_');
        return name.Length == 0 ? fallback : name;
    }

    private static Exception Unwrap(Exception exception) =>
        exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;

    /// <summary>已加载插件：保持加载上下文、实例与原始工具列表（包装在每次取工具时生成）。</summary>
    private sealed class LoadedPlugin(
        string id,
        PluginLoadContext context,
        PluginBase instance,
        IReadOnlyList<AIFunction> tools,
        IReadOnlyList<PluginSlashCommand> commands)
    {
        public string Id { get; } = id;

        public PluginLoadContext Context { get; } = context;

        public PluginBase Instance { get; } = instance;

        public IReadOnlyList<AIFunction> Tools { get; } = tools;

        public IReadOnlyList<PluginSlashCommand> Commands { get; } = commands;
    }

    /// <summary>绑定插件 id 的 UI 适配器：插件通过 Context.Ui 发起请求或注册插槽时归属到自己的插件。</summary>
    private sealed class ScopedPluginUi(PluginUiService service, string pluginId) : IPluginUi
    {
        public Task<PluginUiResult?> ShowAsync(PluginUiView view, CancellationToken cancellationToken = default)
            => service.ShowAsync(pluginId, view, cancellationToken);

        public Task RegisterSlotAsync(
            string slot,
            string id,
            PluginUiView view,
            Func<PluginUiResult, Task> onAction,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            service.RegisterSlot(pluginId, slot, id, view, onAction);
            return Task.CompletedTask;
        }

        public Task UpdateSlotAsync(
            string slot,
            string id,
            PluginUiView view,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            service.UpdateSlot(pluginId, slot, id, view);
            return Task.CompletedTask;
        }

        public Task UnregisterSlotAsync(string slot, string id, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            service.UnregisterSlot(pluginId, slot, id);
            return Task.CompletedTask;
        }

        public Task RegisterSessionSlotAsync(
            string sessionId,
            string slot,
            string id,
            PluginUiView view,
            Func<PluginUiResult, Task> onAction,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            service.RegisterSessionSlot(pluginId, sessionId, slot, id, view, onAction);
            return Task.CompletedTask;
        }

        public Task UpdateSessionSlotAsync(
            string sessionId,
            string slot,
            string id,
            PluginUiView view,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            service.UpdateSessionSlot(pluginId, sessionId, slot, id, view);
            return Task.CompletedTask;
        }

        public Task UnregisterSessionSlotAsync(
            string sessionId,
            string slot,
            string id,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            service.UnregisterSessionSlot(pluginId, sessionId, slot, id);
            return Task.CompletedTask;
        }
    }
}
