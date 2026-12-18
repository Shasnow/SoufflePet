// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Core.Services.Plugins;

/// <summary>公开操作：启停、保存配置、导入与释放。</summary>
public sealed partial class PluginService
{
    public async Task SetEnabledAsync(string pluginId, bool enabled, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var changed = false;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var descriptor = Snapshot()
                .FirstOrDefault(d => string.Equals(d.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
            if (descriptor is null) return;

            if (descriptor.Enabled != enabled)
            {
                descriptor.Enabled = enabled;
                UpdateDisabledSetting(pluginId, disabled: !enabled);
                changed = true;
            }

            if (enabled)
            {
                if (!_loaded.ContainsKey(descriptor.Manifest.Id))
                {
                    descriptor.State = PluginState.Discovered;
                    descriptor.Error = null;
                    descriptor.FailureCount = 0;
                    await LoadAsync(descriptor, cancellationToken).ConfigureAwait(false);
                    changed = true;
                }
            }
            else if (_loaded.ContainsKey(descriptor.Manifest.Id))
            {
                await UnloadAsync(descriptor).ConfigureAwait(false);
                changed = true;
            }
            else if (descriptor.State is not PluginState.Disabled)
            {
                // 未加载过的插件直接停用：清掉「等待加载」状态
                descriptor.State = PluginState.Disabled;
                descriptor.ToolNames = [];
                descriptor.Error = null;
                changed = true;
            }
        }
        finally
        {
            _gate.Release();
            if (changed) RaiseChanged();
        }
    }

    /// <summary>
    /// 插件在运行时保存自己的配置（例如从插件 UI 操作中写入新模式）：合并写入 plugin-configs 并更新清单配置，
    /// 不重载当前插件实例。使用独立写锁，避免在插件初始化/调用期间与加载门互相等待。
    /// </summary>
    private async Task SavePluginConfigurationAsync(
        string pluginId,
        JsonElement config,
        CancellationToken cancellationToken)
    {
        await _configGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var changed = false;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            PluginDescriptor? descriptor;
            lock (_sync)
            {
                descriptor = _descriptors.FirstOrDefault(d =>
                    string.Equals(d.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
            }
            if (descriptor is null) throw new InvalidOperationException($"找不到插件「{pluginId}」");

            var incoming = JsonNode.Parse(config.GetRawText());
            JsonNode? mergedConfig;
            if (descriptor.Manifest.Config is { } current
                && JsonNode.Parse(current.GetRawText()) is JsonObject existing
                && incoming is JsonObject patch)
            {
                foreach (var (key, value) in patch)
                    existing[key] = value?.DeepClone();
                mergedConfig = existing;
            }
            else
            {
                mergedConfig = incoming;
            }

            Directory.CreateDirectory(_configDirectory);
            await File.WriteAllTextAsync(
                ConfigPath(descriptor.Manifest.Id),
                mergedConfig?.ToJsonString(SouffleJson.DocumentPascal) ?? "null",
                cancellationToken).ConfigureAwait(false);

            lock (_sync)
            {
                descriptor.Manifest.Config = mergedConfig is null
                    ? null
                    : JsonSerializer.SerializeToElement(mergedConfig);
            }
            changed = true;
        }
        finally
        {
            _configGate.Release();
            if (changed) RaiseChanged();
        }
    }

    public async Task SaveConfigAsync(string pluginId, JsonElement config, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var changed = false;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var descriptor = Snapshot()
                .FirstOrDefault(d => string.Equals(d.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"找不到插件「{pluginId}」");

            // 配置独立存放，避免重新构建插件时被清单覆盖；只覆盖表单提交的键，
            // 保留未在 configSchema 中声明的配置。
            var incoming = JsonNode.Parse(config.GetRawText());
            JsonNode? mergedConfig;
            if (descriptor.Manifest.Config is { } current
                && JsonNode.Parse(current.GetRawText()) is JsonObject existing
                && incoming is JsonObject patch)
            {
                foreach (var (key, value) in patch)
                    existing[key] = value?.DeepClone();
                mergedConfig = existing;
            }
            else
            {
                mergedConfig = incoming;
            }

            Directory.CreateDirectory(_configDirectory);
            await File.WriteAllTextAsync(
                ConfigPath(descriptor.Manifest.Id),
                mergedConfig?.ToJsonString(SouffleJson.DocumentPascal) ?? "null",
                cancellationToken).ConfigureAwait(false);

            descriptor.Manifest.Config = mergedConfig is null
                ? null
                : JsonSerializer.SerializeToElement(mergedConfig);

            // 已加载的实例立即按新配置重建；启用中的插件顺带完成首次加载
            if (_loaded.ContainsKey(descriptor.Manifest.Id))
                await UnloadAsync(descriptor).ConfigureAwait(false);

            if (descriptor.Enabled)
                await LoadAsync(descriptor, cancellationToken).ConfigureAwait(false);

            changed = true;
            Logger.Information("plugin {Plugin} config saved", descriptor.Manifest.Id);
        }
        finally
        {
            _gate.Release();
            if (changed) RaiseChanged();
        }
    }

    public PluginInstallResult Install(string archivePath)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            return new PluginInstallResult(false, "找不到插件包");

        try
        {
            using var archive = ZipFile.OpenRead(archivePath);
            var entries = ZipPackage.ReadEntries(archive);

            // 取层级最浅的 plugin.json 作为清单入口，它所在的目录就是插件根目录
            var manifestEntry = ZipPackage.FindShallowest(entries,
                entry => string.Equals(entry.Name, ManifestFileName, StringComparison.OrdinalIgnoreCase));
            if (manifestEntry is null) return new PluginInstallResult(false, "插件包里没有找到 plugin.json");

            PluginManifest manifest;
            using (var reader = new StreamReader(manifestEntry.Open(), Encoding.UTF8))
            {
                manifest = PluginManifest.Parse(reader.ReadToEnd());
            }

            if (manifest.Validate() is { } error) return new PluginInstallResult(false, error);

            var prefix = manifestEntry.FullName[..^manifestEntry.Name.Length]; // 形如 "my-plugin/"，根目录时为空串
            var target = Path.Combine(InstallDirectory, manifest.Id);
            var existed = Directory.Exists(target);
            Directory.CreateDirectory(target);

            var targetRoot = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
            ZipPackage.ExtractUnder(entries, prefix, target);

            var assemblyPath = Path.GetFullPath(Path.Combine(target, manifest.Assembly));
            if (!assemblyPath.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(assemblyPath))
            {
                return new PluginInstallResult(
                    false, $"插件包里缺少程序集 {manifest.Assembly}");
            }

            // 导入后默认启用；已在运行的旧版本要到重启后才换成新程序集
            UpdateDisabledSetting(manifest.Id, disabled: false);
            var running = IsLoaded(manifest.Id);
            Discover();
            
            Logger.Information("plugin {Plugin} installed to {Target}", manifest.Id, target);
            return new PluginInstallResult(
                true,
                running
                    ? $"已更新插件「{manifest.DisplayName}」，重启后生效"
                    : existed ? $"已更新插件「{manifest.DisplayName}」" : $"已安装插件「{manifest.DisplayName}」",
                manifest.Id);
        }
        catch (InvalidDataException ex)
        {
            Logger.Warning(ex, "parse plugin manifest from {Archive} failed", archivePath);
            return new PluginInstallResult(false, $"plugin.json 无法解析：{ex.Message}");
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "install plugin from {Archive} failed", archivePath);
            return new PluginInstallResult(false, $"安装失败：{ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        List<LoadedPlugin> loaded;
        lock (_sync)
        {
            loaded = [.. _loaded.Values];
            _loaded.Clear();
            _interceptors.Clear();
        }

        foreach (var plugin in loaded)
        {
            try
            {
                plugin.Instance.ShutdownAsync(CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "shutdown plugin on dispose failed");
            }

            if (plugin.Instance is IMessagePlatform platform) _platformService.Unregister(platform);
            _pluginUi.UnregisterPlugin(plugin.Id);

            UnloadContext(plugin.Context);
        }

        _gate.Dispose();
    }

    /// <summary>扫描两个插件目录：目录内每个含 plugin.json 的子目录视为一个插件（同 id 先到先得）。</summary>
}
