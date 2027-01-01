// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using SoufflePet.Core.Chat;
using SoufflePet.Hosting;
using static SoufflePet.Presentation.Web.Rpc.JsonRpcArgs;

namespace SoufflePet.Presentation.Web.Rpc;

/// <summary>
/// 设置面板的宿主 API：人设、长期记忆、LLM 提供商、MCP、技能、插件、定时任务、Live2D 模型与外观。
/// 全部走 Core 服务，返回 v1 契约 DTO；文件/目录选择由 AppWebWindow 提供。
/// </summary>
public sealed class SettingsApi(
    IAppWindowCommands window,
    SouffleSettings settings,
    MemoryProfile memory,
    ThemeService theme,
    ILlmModelCatalog catalog,
    IMcpConfigStore mcpConfig,
    IMcpToolService mcpTools,
    ISkillService skills,
    IPluginService plugins,
    IScheduledTaskService scheduler,
    ChatSessionManager sessions,
    ILive2DModelService models,
    ILocalFileServer files,
    IUiDispatcher ui,
    DataTransferService dataTransfer)
{
    private static readonly ILogger Logger = Log.ForContext<SettingsApi>();

    /// <summary>壁纸文件白名单：对话框过滤只是提示，复制前仍按此校验扩展名与类型。</summary>
    private static readonly string[] BackgroundImageExtensions = [".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp"];
    private static readonly string[] BackgroundVideoExtensions = [".mp4", ".webm"];

    public async Task<object?> HandleAsync(string method, JsonElement parameters, CancellationToken cancellationToken)
    {
        try
        {
            return method switch
            {
                "settings.llm.list" => LlmList(),
                "settings.llm.saveProvider" => LlmSaveProvider(Read<ProviderInputDto>(parameters)),
                "settings.llm.deleteProvider" => LlmDeleteProvider(RequireString(parameters, "name")),
                "settings.llm.fetchModels" => await LlmFetchModelsAsync(parameters, cancellationToken),
                "settings.llm.setEnabled" => LlmSetEnabled(parameters),
                "settings.llm.setDefault" => LlmSetDefault(RequireString(parameters, "key")),
                "settings.llm.setAuxiliary" => LlmSetAuxiliary(parameters),
                "settings.llm.setTitleGeneration" => LlmSetTitleGeneration(GetBool(parameters, "enabled")),

                "settings.persona.get" => PersonaGet(),
                "settings.persona.save" => PersonaSave(Read<PersonaInputDto>(parameters)),

                "settings.memory.get" => MemoryGet(),
                "settings.memory.setEnabled" => MemorySetEnabled(GetBool(parameters, "enabled")),
                "settings.memory.save" => MemorySave(Read<MemoryInputDto>(parameters)),
                "settings.memory.delete" => MemoryDelete(RequireString(parameters, "key")),
                "settings.memory.clear" => MemoryClear(),

                "settings.mcp.list" => McpList(),
                "settings.mcp.save" => await McpSaveAsync(Read<McpServerDto>(parameters), cancellationToken),
                "settings.mcp.delete" => await McpDeleteAsync(RequireString(parameters, "name"), cancellationToken),
                "settings.mcp.test" => await McpTestAsync(Read<McpServerDto>(parameters), cancellationToken),
                "settings.mcp.refreshTools" => await McpRefreshAsync(RequireString(parameters, "name"), cancellationToken),

                "settings.skills.list" => SkillsList(),
                "settings.skills.setEnabled" => SkillsSetEnabled(parameters),
                "settings.skills.openFolder" => SkillsOpenFolder(RequireString(parameters, "path")),
                "settings.skills.detail" => SkillsDetail(RequireString(parameters, "name")),
                "settings.skills.delete" => SkillsDelete(RequireString(parameters, "name")),

                "settings.plugins.list" => PluginsList(),
                "settings.plugins.setEnabled" => await PluginsSetEnabledAsync(parameters, cancellationToken),
                "settings.plugins.getConfigSchema" => PluginsConfigSchema(RequireString(parameters, "id")),
                "settings.plugins.saveConfig" => await PluginsSaveConfigAsync(parameters, cancellationToken),
                "settings.plugins.import" => await PluginsImportAsync(cancellationToken),

                "settings.tasks.list" => TasksList(),
                "settings.tasks.save" => TasksSave(Read<TaskInputDto>(parameters)),
                "settings.tasks.delete" => TasksDelete(RequireString(parameters, "id")),
                "settings.tasks.setEnabled" => TasksSetEnabled(parameters),
                "settings.tasks.runNow" => TasksRunNow(RequireString(parameters, "id")),
                "settings.tasks.nextRun" => TasksNextRun(RequireString(parameters, "id")),
                "settings.tasks.clearLogs" => TasksClearLogs(),

                "settings.models.list" => ModelsList(),
                "settings.models.importFolder" => await ModelsImportAsync(folder: true, cancellationToken),
                "settings.models.importArchive" => await ModelsImportAsync(folder: false, cancellationToken),
                "settings.models.remove" => ModelsRemove(GetInt(parameters, "index")),
                "settings.models.setActive" => ModelsSetActive(GetInt(parameters, "index")),
                "settings.models.validate" => ModelsValidate(GetInt(parameters, "index")),
                "settings.models.update" => ModelsUpdate(parameters),

                "settings.appearance.get" => theme.GetTheme(),
                "settings.appearance.setAccent" => theme.SetAccent(RequireString(parameters, "accent")),
                "settings.appearance.setFollowSystem" => theme.SetFollowSystem(GetBool(parameters, "enabled")),
                "settings.appearance.setMode" => theme.SetMode(RequireString(parameters, "mode")),
                "settings.appearance.reset" => theme.Reset(),
                "settings.appearance.preview" => theme.Preview(RequireString(parameters, "accent")),
                "settings.appearance.setSidebarCollapsed" => SetSidebarCollapsed(GetBool(parameters, "collapsed")),
                "settings.appearance.listBackgrounds" => ListBackgrounds(),
                "settings.appearance.pickBackground" => await PickBackgroundAsync(parameters, cancellationToken),
                "settings.appearance.setBackground" => SetBackground(RequireString(parameters, "fileName")),
                "settings.appearance.removeBackground" => RemoveBackground(RequireString(parameters, "fileName")),
                "settings.appearance.clearBackground" => ClearBackground(),
                "settings.appearance.setBackgroundOpacity" => theme.SetBackgroundOpacity(GetDouble(parameters, "opacity")),
                "settings.appearance.setBackgroundBlur" => theme.SetBackgroundBlur(GetDouble(parameters, "blur")),

                "settings.general.get" => GeneralGet(),
                "settings.general.save" => GeneralSave(parameters),

                "settings.data.export" => await ExportDataAsync(cancellationToken),
                "settings.data.import" => await ImportDataAsync(cancellationToken),

                _ => throw new BridgeRpcException("unknown_method", $"未知设置方法 {method}"),
            };
        }
        catch (ChatSessionException ex)
        {
            throw new BridgeRpcException(ex.Code, ex.Message);
        }
    }

    // ===== 对话模型 =====

    private object LlmList() => new
    {
        providers = settings.ChatProviders.Select(MapProvider).ToList(),
        enabledModels = settings.ChatModels.Select(model =>
            new ChatModelDto(model.Key, model.Provider, model.Name, model.ModelId, model.SupportsReasoning)).ToList(),
        defaultKey = settings.ResolveChatModelKey(),
        auxiliaryModelKeys = settings.AuxiliaryModelKeys.ToList(),
        titleGenerationEnabled = settings.TitleGenerationEnabled,
    };

    private ProviderDto LlmSaveProvider(ProviderInputDto input)
    {
        var name = input.Name.Trim();
        if (name.Length == 0) throw new BridgeRpcException("invalid_argument", "请填写提供商名称");
        if (!IsHttpUrl(input.BaseUrl)) throw new BridgeRpcException("invalid_argument", "接口地址需为合法的 http/https 地址");

        var previous = settings.ChatProviders.FirstOrDefault(provider =>
            string.Equals(provider.Name, string.IsNullOrWhiteSpace(input.PreviousName) ? name : input.PreviousName,
                StringComparison.OrdinalIgnoreCase));

        if (settings.ChatProviders.Any(provider => provider != previous
                && string.Equals(provider.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
            throw new BridgeRpcException("conflict", "已存在同名提供商");

        var previousName = previous?.Name ?? string.Empty;
        if (previous is null)
        {
            previous = new ChatProviderConfig();
            settings.ChatProviders.Add(previous);
        }

        previous.Name = name;
        previous.BaseUrl = input.BaseUrl.Trim();
        previous.ApiKey = input.ApiKey.Trim();
        previous.IsEnabled = input.Enabled;
        previous.Models = [.. input.Models
            .Where(model => !string.IsNullOrWhiteSpace(model.ModelId))
            .Select(model => new ChatProviderModel
            {
                ModelId = model.ModelId.Trim(),
                Name = (model.Name ?? string.Empty).Trim(),
                IsActive = model.IsActive,
                // 0 = 未设置（回落到全局默认值）；显式设置时夹到允许的最小窗口（64K）
                ContextWindowTokens = model.ContextWindowTokens <= 0
                    ? 0
                    : Math.Clamp(model.ContextWindowTokens,
                        SouffleSettings.MinContextWindowTokens, SouffleSettings.MaxContextWindowTokens),
                SupportsReasoning = model.SupportsReasoning,
            })];

        // 当前选中模型与辅助模型键里都嵌着提供商名：跟着改名，否则重命名后回退与标题生成会静默失效
        settings.RenameProvider(previousName, name);
        settings.RebuildChatModels();
        settings.Save();
        return MapProvider(previous);
    }

    private object LlmDeleteProvider(string name)
    {
        var provider = settings.ChatProviders.FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (provider is null) throw new BridgeRpcException("not_found", "提供商不存在");

        settings.ChatProviders.Remove(provider);
        settings.RebuildChatModels();
        settings.Save();
        return new { providers = settings.ChatProviders.Select(MapProvider).ToList() };
    }

    private async Task<object> LlmFetchModelsAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var baseUrl = RequireString(parameters, "baseUrl").Trim();
        if (!IsHttpUrl(baseUrl)) throw new BridgeRpcException("invalid_argument", "接口地址需为合法的 http/https 地址");

        try
        {
            var ids = await catalog.ListModelsAsync(
                baseUrl,
                GetString(parameters, "apiKey") ?? string.Empty,
                cancellationToken).ConfigureAwait(false);
            return new { modelIds = ids };
        }
        catch (OperationCanceledException)
        {
            throw new BridgeRpcException("timeout", "获取模型列表超时");
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "fetch model list failed");
            throw new BridgeRpcException("timeout", $"获取模型列表失败：{ex.Message}");
        }
    }

    private ProviderDto LlmSetEnabled(JsonElement parameters)
    {
        var providerName = RequireString(parameters, "provider");
        var modelId = RequireString(parameters, "modelId");
        var enabled = GetBool(parameters, "enabled");

        var provider = settings.ChatProviders.FirstOrDefault(item =>
            string.Equals(item.Name, providerName, StringComparison.OrdinalIgnoreCase))
            ?? throw new BridgeRpcException("not_found", "提供商不存在");
        var model = provider.Models.FirstOrDefault(item =>
            string.Equals(item.ModelId, modelId, StringComparison.OrdinalIgnoreCase))
            ?? throw new BridgeRpcException("not_found", "模型不存在");

        model.IsActive = enabled;
        settings.RebuildChatModels();
        settings.Save();
        return MapProvider(provider);
    }

    private object? LlmSetDefault(string key)
    {
        if (settings.ChatModels.All(model => model.Key != key))
            throw new BridgeRpcException("not_found", "模型不存在或未启用");
        settings.ChatModelKey = key;
        settings.Save();
        return null;
    }

    /// <summary>保存辅助模型键列表（顺序即回退优先级）：校验只接受已启用的模型，去重、最多 3 个。</summary>
    private object LlmSetAuxiliary(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("keys", out var keysElement) || keysElement.ValueKind != JsonValueKind.Array)
            throw new BridgeRpcException("invalid_argument", "缺少参数 keys");

        var keys = keysElement.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() ?? string.Empty : string.Empty)
            .ToList();
        if (settings.TrySetAuxiliaryModels(keys) is { } error)
            throw new BridgeRpcException("invalid_argument", error);

        settings.Save();
        return new { auxiliaryModelKeys = settings.AuxiliaryModelKeys.ToList() };
    }

    private object LlmSetTitleGeneration(bool enabled)
    {
        settings.TitleGenerationEnabled = enabled;
        settings.Save();
        return new { titleGenerationEnabled = settings.TitleGenerationEnabled };
    }

    private static ProviderDto MapProvider(ChatProviderConfig provider) => new(
        provider.Name,
        provider.BaseUrl,
        provider.ApiKey,
        [.. provider.Models.Select(model => new ChatProviderModelDto(
            model.ModelId,
            string.IsNullOrWhiteSpace(model.Name) ? null : model.Name,
            model.IsActive,
            model.ContextWindowTokens,
            model.SupportsReasoning))],
        provider.IsEnabled);

    // ===== 人设 =====

    private PersonaDto PersonaGet() => MapPersona();

    private PersonaDto PersonaSave(PersonaInputDto input)
    {
        var name = input.PetName?.Trim() ?? string.Empty;
        if (name.Length == 0) throw new BridgeRpcException("invalid_argument", "桌宠名称不能为空");

        const int maxPromptLen = 4000;
        var prompt = input.SystemPrompt?.Trim() ?? string.Empty;
        if (prompt.Length > maxPromptLen)
            throw new BridgeRpcException("invalid_argument", $"人设提示词超过 {maxPromptLen} 字上限（当前 {prompt.Length} 字）");

        // 提示词仍是旧称呼的默认人设时，随称呼一起更新，避免人设里残留旧名字（与启动时的 Normalize 规则一致）。
        if (prompt == SouffleSettings.BuildDefaultChatSystemPrompt(settings.PetName))
            prompt = SouffleSettings.BuildDefaultChatSystemPrompt(name);

        // 属性变化会由 App 的订阅统一落盘并刷新主窗口标题。
        settings.PetName = name;
        settings.ChatSystemPrompt = prompt;
        return MapPersona();
    }

    private PersonaDto MapPersona() => new(
        settings.PetName,
        settings.ChatSystemPrompt,
        SouffleSettings.DefaultPetName,
        SouffleSettings.BuildDefaultChatSystemPrompt(settings.PetName));

    // ===== 长期记忆 =====

    private MemoryDto MemoryGet() => MapMemory();

    private MemoryDto MemorySetEnabled(bool enabled)
    {
        // 只影响是否把档案注入提示词，已落盘的记忆保留。
        settings.ChatMemoryEnabled = enabled;
        return MapMemory();
    }

    private MemoryDto MemorySave(MemoryInputDto input)
    {
        try
        {
            memory.UpsertProfileEntry(input.Key, input.Value, input.PreviousKey);
        }
        catch (ArgumentException ex)
        {
            throw new BridgeRpcException("invalid_argument", ex.Message);
        }

        return MapMemory();
    }

    private MemoryDto MemoryDelete(string key)
    {
        // 删除保持幂等：条目可能已被模型或其他实例删掉，直接返回最新列表。
        memory.DeleteProfileEntry(key);
        return MapMemory();
    }

    private MemoryDto MemoryClear()
    {
        memory.ClearProfile();
        return MapMemory();
    }

    private MemoryDto MapMemory() => new(
        settings.ChatMemoryEnabled,
        memory.ProfilePath,
        [.. memory.ProfileEntries().Select(entry => new MemoryEntryDto(
            entry.Key,
            entry.Value,
            entry.UpdatedAt.ToString("O")))]);

    // ===== MCP =====

    private object McpList()
    {
        var servers = mcpConfig.Load();
        return new
        {
            servers = servers.Select(MapMcp).ToList(),
            path = mcpConfig.DisplayPath,
            error = mcpConfig.LastError,
        };
    }

    private async Task<object> McpSaveAsync(McpServerDto input, CancellationToken cancellationToken)
    {
        var config = ToMcpConfig(input);
        ValidateMcp(config);

        var servers = mcpConfig.Load().ToList();
        var previousName = string.IsNullOrWhiteSpace(input.PreviousName) ? config.Name : input.PreviousName;
        var index = servers.FindIndex(server =>
            string.Equals(server.Name, previousName, StringComparison.OrdinalIgnoreCase));
        if (servers.Any(server => server != (index >= 0 ? servers[index] : null)
                && string.Equals(server.Name.Trim(), config.Name, StringComparison.OrdinalIgnoreCase)))
            throw new BridgeRpcException("conflict", "已存在同名服务器");

        if (index >= 0) servers[index] = config;
        else servers.Add(config);

        try
        {
            mcpConfig.Save(servers);
        }
        catch (Exception ex)
        {
            throw new BridgeRpcException("io_error", $"保存 MCP 配置失败：{ex.Message}");
        }

        await mcpTools.ResetAsync().ConfigureAwait(false);
        return new { servers = servers.Select(MapMcp).ToList() };
    }

    private async Task<object> McpDeleteAsync(string name, CancellationToken cancellationToken)
    {
        var servers = mcpConfig.Load().ToList();
        if (servers.RemoveAll(server => string.Equals(server.Name, name, StringComparison.OrdinalIgnoreCase)) == 0)
            throw new BridgeRpcException("not_found", "MCP 服务器不存在");

        try
        {
            mcpConfig.Save(servers);
        }
        catch (Exception ex)
        {
            throw new BridgeRpcException("io_error", $"保存 MCP 配置失败：{ex.Message}");
        }

        await mcpTools.ResetAsync().ConfigureAwait(false);
        return new { servers = servers.Select(MapMcp).ToList() };
    }

    private async Task<object> McpTestAsync(McpServerDto input, CancellationToken cancellationToken)
    {
        var tools = await ProbeMcpAsync(ToMcpConfig(input), cancellationToken).ConfigureAwait(false);
        return new { tools = tools.Select(tool => new McpToolDto(tool.Name, tool.Description)).ToList() };
    }

    private async Task<object> McpRefreshAsync(string name, CancellationToken cancellationToken)
    {
        var server = mcpConfig.Load().FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new BridgeRpcException("not_found", "MCP 服务器不存在");
        var tools = await ProbeMcpAsync(server, cancellationToken).ConfigureAwait(false);
        return new { tools = tools.Select(tool => new McpToolDto(tool.Name, tool.Description)).ToList() };
    }

    private async Task<IReadOnlyList<McpToolInfo>> ProbeMcpAsync(McpServerConfig server, CancellationToken cancellationToken)
    {
        try
        {
            return await mcpTools.GetServerToolsAsync(server, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new BridgeRpcException("timeout", "连接超时或已取消");
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "MCP probe {Server} failed", server.Name);
            throw new BridgeRpcException("timeout", $"连接失败：{ex.Message}");
        }
    }

    private static McpServerConfig ToMcpConfig(McpServerDto dto) => new()
    {
        Name = dto.Name.Trim(),
        Enabled = dto.Enabled,
        Transport = string.Equals(dto.Transport, "http", StringComparison.OrdinalIgnoreCase)
            ? McpTransportType.Http
            : McpTransportType.Stdio,
        Command = dto.Command.Trim(),
        Arguments = [.. dto.Arguments],
        WorkingDirectory = dto.WorkingDirectory.Trim(),
        Environment = new Dictionary<string, string>(dto.Environment),
        Url = dto.Url.Trim(),
        Headers = new Dictionary<string, string>(dto.Headers),
        Auth = string.Equals(dto.Auth, "oauth", StringComparison.OrdinalIgnoreCase)
            ? McpAuthType.OAuth
            : McpAuthType.None,
        OAuthClientId = (dto.OAuthClientId ?? string.Empty).Trim(),
        OAuthScopes = (dto.OAuthScopes ?? string.Empty).Trim(),
        TimeoutSeconds = dto.TimeoutSeconds,
    };

    private static void ValidateMcp(McpServerConfig server)
    {
        if (server.Name.Length == 0) throw new BridgeRpcException("invalid_argument", "请填写服务器名称");
        if (server.TimeoutSeconds is < 1 or > 600)
            throw new BridgeRpcException("invalid_argument", "超时时间需为 1-600 之间的整数");
        if (server.Transport == McpTransportType.Stdio && server.Command.Length == 0)
            throw new BridgeRpcException("invalid_argument", "Stdio 服务器需要填写启动命令");
        if (server.Transport == McpTransportType.Http && !IsHttpUrl(server.Url))
            throw new BridgeRpcException("invalid_argument", "Http 服务器需要填写合法的 http/https 地址");
        if (server.Auth == McpAuthType.OAuth && server.Transport != McpTransportType.Http)
            throw new BridgeRpcException("invalid_argument", "OAuth 认证仅支持 Http 服务器");
    }

    private static McpServerDto MapMcp(McpServerConfig server) => new(
        server.Name,
        server.Enabled,
        server.Transport == McpTransportType.Http ? "http" : "stdio",
        server.Command,
        [.. server.Arguments],
        server.WorkingDirectory,
        new Dictionary<string, string>(server.Environment),
        server.Url,
        new Dictionary<string, string>(server.Headers),
        server.TimeoutSeconds,
        server.Auth == McpAuthType.OAuth ? "oauth" : "none",
        server.OAuthClientId,
        server.OAuthScopes);

    // ===== 技能 =====

    private object SkillsList() => new
    {
        skills = skills.Discover().Select(MapSkill).ToList(),
        directories = skills.SearchDirectories.ToList(),
    };

    private SkillDto SkillsSetEnabled(JsonElement parameters)
    {
        var name = RequireString(parameters, "name");
        var enabled = GetBool(parameters, "enabled");
        var skill = skills.Discover().FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new BridgeRpcException("not_found", "技能不存在");

        var disabled = settings.DisabledSkills
            .Where(item => !string.Equals(item, skill.Name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (!enabled) disabled.Add(skill.Name);
        settings.DisabledSkills = disabled;
        settings.Save();
        return MapSkill(skill);
    }

    private object? SkillsOpenFolder(string path)
    {
        var full = Path.GetFullPath(path);
        if (!Directory.Exists(full)) throw new BridgeRpcException("not_found", "目录不存在");
        try
        {
            Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            throw new BridgeRpcException("io_error", $"打开目录失败：{ex.Message}");
        }

        return null;
    }

    private SkillDto SkillsDetail(string name)
    {
        var skill = skills.Discover().FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new BridgeRpcException("not_found", "技能不存在");
        return MapSkill(skill) with { Content = skills.ReadContent(skill) };
    }

    /// <summary>删除技能：只允许扫描目录内的技能，删除失败时把服务层原因透传给界面。</summary>
    private object? SkillsDelete(string name)
    {
        var skill = skills.Discover().FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new BridgeRpcException("not_found", "技能不存在");

        var result = skills.Uninstall(skill);
        if (!result.Success) throw new BridgeRpcException("io_error", result.Message);

        // 技能已不存在，停用列表里的同名记录一并清掉
        if (settings.DisabledSkills.Any(item => string.Equals(item, skill.Name, StringComparison.OrdinalIgnoreCase)))
        {
            settings.DisabledSkills = settings.DisabledSkills
                .Where(item => !string.Equals(item, skill.Name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            settings.Save();
        }

        return null;
    }

    private SkillDto MapSkill(SkillInfo skill) => new(
        skill.Name,
        skill.Description,
        skill.Source,
        skill.FilePath,
        skills.IsEnabled(skill));

    // ===== 插件 =====

    private object PluginsList() => new
    {
        plugins = plugins.Plugins.Select(MapPlugin).ToList(),
        installDir = plugins.InstallDirectory,
    };

    private async Task<PluginDto> PluginsSetEnabledAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var id = RequireString(parameters, "id");
        try
        {
            await plugins.SetEnabledAsync(id, GetBool(parameters, "enabled"), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new BridgeRpcException("io_error", $"切换插件状态失败：{ex.Message}");
        }

        var plugin = plugins.Plugins.FirstOrDefault(item =>
            string.Equals(item.Manifest.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new BridgeRpcException("not_found", "插件不存在");
        return MapPlugin(plugin);
    }

    private object PluginsConfigSchema(string id)
    {
        var plugin = FindPlugin(id);
        var schema = plugin.Manifest.ConfigSchema ?? [];
        var config = plugin.Manifest.Config;

        var fields = schema.Select(field => new ConfigFieldDto(
            field.Key,
            field.DisplayLabel,
            field.Description,
            field.Type.ToLowerInvariant(),
            field.Options,
            ReadConfigValue(config, field.Key))).ToList();

        return new { fields, config = ConfigToObject(config) };
    }

    private async Task<PluginDto> PluginsSaveConfigAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var id = RequireString(parameters, "id");
        if (!parameters.TryGetProperty("config", out var config))
            throw new BridgeRpcException("invalid_argument", "缺少配置内容");

        try
        {
            await plugins.SaveConfigAsync(id, config.Clone(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new BridgeRpcException("io_error", $"保存插件配置失败：{ex.Message}");
        }

        return MapPlugin(FindPlugin(id));
    }

    private async Task<object> PluginsImportAsync(CancellationToken cancellationToken)
    {
        var archive = await window.PickFileAsync("导入插件压缩包", [".zip"]).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (archive is null) return new { success = false, message = "已取消导入" };

        try
        {
            var result = await Task.Run(() => plugins.Install(archive), cancellationToken).ConfigureAwait(false);
            if (result.Success) plugins.Discover();
            return new { success = result.Success, message = result.Message, pluginId = result.PluginId };
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "import plugin {Archive} failed", archive);
            return new { success = false, message = $"导入失败：{ex.Message}" };
        }
    }

    private PluginDescriptor FindPlugin(string id) =>
        plugins.Plugins.FirstOrDefault(item =>
            string.Equals(item.Manifest.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? throw new BridgeRpcException("not_found", "插件不存在");

    private static PluginDto MapPlugin(PluginDescriptor plugin) => new(
        plugin.Manifest.Id,
        plugin.Manifest.DisplayName,
        plugin.Manifest.Version,
        plugin.Manifest.Author,
        plugin.Manifest.Description,
        plugin.IsBuiltIn,
        plugin.Directory,
        plugin.State.ToString().ToLowerInvariant(),
        plugin.Error,
        [.. plugin.ToolNames],
        plugin.FailureCount,
        plugin.Manifest.ConfigSchema is { Count: > 0 });

    private static object? ReadConfigValue(JsonElement? config, string key)
    {
        if (config is not { ValueKind: JsonValueKind.Object } root) return null;
        return root.TryGetProperty(key, out var value) ? JsonValueToObject(value) : null;
    }

    private static object? ConfigToObject(JsonElement? config)
    {
        if (config is not { ValueKind: JsonValueKind.Object } root) return new { };
        return JsonValueToObject(root);
    }

    /// <summary>把 JsonElement 转成前端可直接使用的 CLR 值（数组/对象/数字/布尔/字符串）。</summary>
    private static object? JsonValueToObject(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.TryGetInt64(out var integer) ? integer : value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Array => value.EnumerateArray().Select(JsonValueToObject).ToList(),
        JsonValueKind.Object => value.EnumerateObject()
            .ToDictionary(property => property.Name, property => JsonValueToObject(property.Value)),
        _ => null,
    };

    // ===== 定时任务 =====

    private object TasksList()
    {
        var tasks = scheduler.ListScheduledTasks();
        return new
        {
            tasks = tasks.Select(MapTask).ToList(),
            logs = scheduler.Logs.Select(log => new ScheduledTaskLogDto(log.Text, log.IsError)).ToList(),
        };
    }

    private TaskDto TasksSave(TaskInputDto input)
    {
        var name = input.Name.Trim();
        if (name.Length == 0) throw new BridgeRpcException("invalid_argument", "请填写任务名称");
        if (input.Content.Trim().Length == 0)
            throw new BridgeRpcException("invalid_argument", "请填写任务内容");

        var schedule = ParseSchedule(input);
        var session = NormalizeTaskSession(input.SessionId);
        // 指定了目标会话时工作区不再生效（ApplyRoute 会清空旧工作区）；
        // 未指定或显式清空会话时，工作区仍按界面选择生效
        var workspace = string.IsNullOrEmpty(session) ? NormalizeTaskWorkspace(input.WorkspacePath) : null;
        var model = NormalizeTaskModel(input.ModelKey);
        ScheduledTask? task;
        if (string.IsNullOrWhiteSpace(input.Id))
        {
            task = scheduler.CreateScheduledTask(name, input.Content.Trim(), schedule, workspace, model, session);
            task = scheduler.UpdateScheduledTask(task.Id, null, null, null, input.Enabled) ?? task;
        }
        else
        {
            task = scheduler.UpdateScheduledTask(
                       input.Id, name, input.Content.Trim(), schedule, input.Enabled,
                       workspace, model, session)
                   ?? throw new BridgeRpcException("not_found", "任务不存在");
        }

        scheduler.Refresh();
        return MapTask(task);
    }

    /// <summary>任务工作区必须是已存在的目录；未填写表示投递到全局定时任务会话。</summary>
    private static string? NormalizeTaskWorkspace(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var full = Path.GetFullPath(path.Trim());
            if (!Directory.Exists(full))
                throw new BridgeRpcException("invalid_argument", "工作区目录不存在");
            return full;
        }
        catch (BridgeRpcException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new BridgeRpcException("invalid_argument", "工作区路径无效");
        }
    }

    /// <summary>
    /// 任务投递的目标会话必须存在；未提供（null）表示保持原值，空字符串表示显式清空、改回任务独立会话。
    /// </summary>
    private string? NormalizeTaskSession(string? sessionId)
    {
        if (sessionId is null) return null;
        if (string.IsNullOrWhiteSpace(sessionId)) return string.Empty;
        var id = sessionId.Trim();
        if (!sessions.ContainsSession(id))
            throw new BridgeRpcException("invalid_argument", "投递会话不存在或已被删除");
        return id;
    }

    /// <summary>
    /// 任务模型必须仍是启用状态；未提供（null）表示保持原值，空字符串表示显式清空、沿用目标会话当前的模型。
    /// </summary>
    private string? NormalizeTaskModel(string? modelKey)
    {
        if (modelKey is null) return null;
        if (string.IsNullOrWhiteSpace(modelKey)) return string.Empty;
        var key = modelKey.Trim();
        if (settings.ChatModels.All(model => !string.Equals(model.Key, key, StringComparison.Ordinal)))
            throw new BridgeRpcException("invalid_argument", "对话模型不存在或已被停用");
        return key;
    }

    private object TasksDelete(string id)
    {
        if (scheduler.DeleteScheduledTask(id) is null)
            throw new BridgeRpcException("not_found", "任务不存在");
        return new { tasks = scheduler.ListScheduledTasks().Select(MapTask).ToList() };
    }

    private TaskDto TasksSetEnabled(JsonElement parameters)
    {
        var id = RequireString(parameters, "id");
        var enabled = GetBool(parameters, "enabled");
        var task = scheduler.UpdateScheduledTask(id, null, null, null, enabled)
                   ?? throw new BridgeRpcException("not_found", "任务不存在");
        scheduler.Refresh();
        return MapTask(task);
    }

    private object? TasksRunNow(string id)
    {
        var task = scheduler.FindTask(id) ?? throw new BridgeRpcException("not_found", "任务不存在");
        scheduler.RunNow(task);
        return null;
    }

    private object TasksNextRun(string id)
    {
        var task = scheduler.FindTask(id) ?? throw new BridgeRpcException("not_found", "任务不存在");
        scheduler.Refresh();
        return new { nextRunAt = ToIso(task.NextRunAt) };
    }

    private object? TasksClearLogs()
    {
        scheduler.ClearLogs();
        return null;
    }

    private static ScheduledTaskSchedule ParseSchedule(TaskInputDto input)
    {
        var kind = (string.IsNullOrEmpty(input.Kind) ? "daily" : input.Kind).Trim().ToLowerInvariant() switch
        {
            "once" => ScheduledTaskKind.Once,
            "weekly" => ScheduledTaskKind.Weekly,
            "monthly" => ScheduledTaskKind.Monthly,
            "interval" => ScheduledTaskKind.Interval,
            _ => ScheduledTaskKind.Daily,
        };

        // 单次 / 每日 / 每周 / 每月共用 TimeOfDay 作为触发时刻
        var time = TryParseTime(input.TimeOfDay);

        DateTimeOffset? onceDate = null;
        if (kind == ScheduledTaskKind.Once)
        {
            if (!DateTime.TryParse(input.OnceDate, out var date))
                throw new BridgeRpcException("invalid_argument", "单次任务需要合法的日期");
            var timeOfDay = time ?? new TimeSpan(9, 0, 0);
            onceDate = new DateTimeOffset(date.Date.Add(timeOfDay), TimeZoneInfo.Local.GetUtcOffset(date.Date));
            time = timeOfDay;
        }

        IReadOnlyList<DayOfWeek>? weekdays = null;
        if (kind == ScheduledTaskKind.Weekly)
            weekdays = [.. input.Weekdays
                .Where(day => day is >= 0 and <= 6)
                .Select(day => (DayOfWeek)day)
                .Distinct()];

        return new ScheduledTaskSchedule(
            kind,
            time,
            onceDate,
            weekdays,
            kind == ScheduledTaskKind.Interval ? Math.Clamp(input.IntervalMinutes, 1, 43200) : null,
            kind == ScheduledTaskKind.Monthly ? Math.Clamp(input.DayOfMonth, 1, 31) : null);
    }

    private static TimeSpan? TryParseTime(string? text) =>
        TimeSpan.TryParse(text, out var time) ? time : null;

    private static TaskDto MapTask(ScheduledTask task) => new(
        task.Id,
        task.Name,
        task.Content,
        task.Enabled,
        task.Kind.ToString().ToLowerInvariant(),
        task.OnceDate?.ToString("yyyy-MM-dd"),
        task.TimeOfDay?.ToString(@"hh\:mm"),
        [.. task.Weekdays.Select(day => (int)day)],
        task.DayOfMonth,
        task.IntervalMinutes,
        task.Completed,
        ToIso(task.NextRunAt),
        ToIso(task.LastRunAt),
        task.WorkspacePath,
        task.ModelKey,
        task.SessionId);

    private static string? ToIso(DateTime? value) =>
        value is { } time ? new DateTimeOffset(time).ToString("O") : null;

    // ===== Live2D 模型 =====

    private object ModelsList() => new
    {
        models = settings.Live2DModels.Select((model, index) => MapModel(model, index)).ToList(),
        activeIndex = settings.ActiveLive2DModelIndex,
    };

    private async Task<object> ModelsImportAsync(bool folder, CancellationToken cancellationToken)
    {
        string? source;
        string? archive = null;
        try
        {
            if (folder)
            {
                source = await window.PickFolderAsync("选择 Live2D 模型目录").ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (source is null) return CancelImport();
                archive = ZipDirectory(source);
            }
            else
            {
                source = await window.PickFileAsync("选择 Live2D 模型压缩包", [".zip"]).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (source is null) return CancelImport();
                archive = source;
            }

            var result = await Task.Run(() => models.Import(archive), cancellationToken).ConfigureAwait(false);
            if (result.Success && result.Model is { } imported)
            {
                ui.Invoke(() =>
                {
                    var existing = settings.Live2DModels.FirstOrDefault(model =>
                        string.Equals(model.Name, imported.Name, StringComparison.OrdinalIgnoreCase));
                    if (existing is null)
                    {
                        settings.Live2DModels.Add(imported);
                        settings.ActiveLive2DModelIndex = settings.Live2DModels.Count - 1;
                    }
                    else
                    {
                        settings.ActiveLive2DModelIndex = settings.Live2DModels.IndexOf(existing);
                    }

                    settings.NotifyActiveLive2DModelIndexChanged();
                    settings.Save();
                });
            }

            List<Live2DModelDto> models1 = [];
            ui.Invoke(() => models1 = ModelsListModels());
            return new { models = models1, message = result.Message };
        }
        finally
        {
            if (folder && archive is not null) TryDelete(archive);
        }
    }

    private object CancelImport()
    {
        List<Live2DModelDto> dtos = [];
        ui.Invoke(() => dtos = ModelsListModels());
        return new { models = dtos, message = "已取消导入" };
    }

    private object ModelsRemove(int index)
    {
        var model = ModelAt(index);
        var result = models.Remove(model);
        if (!result.Success) throw new BridgeRpcException("io_error", result.Message);

        var wasActive = index == settings.ActiveLive2DModelIndex;
        settings.Live2DModels.RemoveAt(index);
        if (settings.Live2DModels.Count == 0)
        {
            settings.ActiveLive2DModelIndex = 0;
        }
        else if (wasActive)
        {
            settings.ActiveLive2DModelIndex = Math.Clamp(index, 0, settings.Live2DModels.Count - 1);
        }
        else if (settings.ActiveLive2DModelIndex > index)
        {
            settings.ActiveLive2DModelIndex -= 1;
        }

        settings.NotifyActiveLive2DModelIndexChanged();
        settings.Save();
        return new { models = ModelsListModels(), activeIndex = settings.ActiveLive2DModelIndex };
    }

    private object? ModelsSetActive(int index)
    {
        _ = ModelAt(index);
        if (settings.ActiveLive2DModelIndex == index)
            settings.NotifyActiveLive2DModelIndexChanged();
        else
            settings.ActiveLive2DModelIndex = index;
        settings.Save();
        return null;
    }

    private object ModelsValidate(int index)
    {
        var model = ModelAt(index);
        var result = models.Update(model);
        return new { ok = result.Success, message = result.Message };
    }

    /// <summary>编辑模型的高级参数；保存前校验模型仍然有效，失败时回滚内存修改。</summary>
    private object ModelsUpdate(JsonElement parameters)
    {
        var index = GetInt(parameters, "index");
        var model = ModelAt(index);
        var watermark = GetString(parameters, "watermarkPartId")?.Trim();
        var game = GetString(parameters, "gameExpression")?.Trim();
        var music = GetString(parameters, "musicExpression")?.Trim();

        var previous = (model.WatermarkPartId, model.GameExpression, model.MusicExpression);
        if (watermark is not null) model.WatermarkPartId = watermark;
        if (game is not null) model.GameExpression = game;
        if (music is not null) model.MusicExpression = music;

        var result = models.Update(model);
        if (!result.Success)
        {
            (model.WatermarkPartId, model.GameExpression, model.MusicExpression) = previous;
            throw new BridgeRpcException("invalid_argument", result.Message);
        }

        settings.Save();
        // 当前模型的水印/联动表情变了，复用下标通知让桌宠重载并重新计算表情
        if (index == settings.ActiveLive2DModelIndex) settings.NotifyActiveLive2DModelIndexChanged();

        return new
        {
            models = ModelsListModels(),
            activeIndex = settings.ActiveLive2DModelIndex,
            message = $"已保存「{model.Name}」的模型参数",
        };
    }

    private Live2DModelConfig ModelAt(int index)
    {
        if (index < 0 || index >= settings.Live2DModels.Count)
            throw new BridgeRpcException("not_found", "模型不存在");
        return settings.Live2DModels[index];
    }

    private List<Live2DModelDto> ModelsListModels() =>
        [.. settings.Live2DModels.Select((model, index) => MapModel(model, index))];

    private Live2DModelDto MapModel(Live2DModelConfig model, int index)
    {
        var result = models.Update(model);
        var icon = Live2DModelService.FindIcon(Path.Combine(models.ModelsRoot, model.FolderName));
        return new Live2DModelDto(
            model.Name,
            model.FolderName,
            index == settings.ActiveLive2DModelIndex,
            model.GameExpression,
            model.MusicExpression,
            model.WatermarkPartId,
            result.Success,
            result.Success ? null : result.Message,
            icon is null ? null : $"/local-file?token={files.RegisterFile(icon)}");
    }

    private static string ZipDirectory(string directory)
    {
        var zipPath = Path.Combine(Path.GetTempPath(), $"soufflepet-model-{Guid.NewGuid():N}.zip");
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        var root = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            zip.CreateEntryFromFile(file, $"{root}/{relative}", CompressionLevel.Fastest);
        }

        return zipPath;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // 临时文件清理失败不影响导入结果
        }
    }

    // ===== 外观 =====

    private object? SetSidebarCollapsed(bool collapsed)
    {
        settings.UiSidebarCollapsed = collapsed;
        settings.Save();
        return null;
    }

    /// <summary>壁纸文件类型：按扩展名白名单判定，不在白名单内返回 null。</summary>
    private static string? BackgroundTypeFor(string fileName)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        if (BackgroundVideoExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) return "video";
        if (BackgroundImageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) return "image";
        return null;
    }

    /// <summary>壁纸库列表：backgrounds/ 下白名单扩展名的文件，按修改时间倒序，标出当前激活项。</summary>
    private object ListBackgrounds()
    {
        var directory = SoufflePaths.Backgrounds;
        if (!Directory.Exists(directory)) return new { backgrounds = Array.Empty<BackgroundEntryDto>() };

        var active = settings.UiBackgroundType == "none" ? string.Empty : settings.UiBackgroundFile;
        var entries = new List<BackgroundEntryDto>();
        var filesInLibrary = new DirectoryInfo(directory)
            .EnumerateFiles()
            .Where(info => BackgroundTypeFor(info.Name) is not null)
            .OrderByDescending(info => info.LastWriteTimeUtc);
        foreach (var info in filesInLibrary)
        {
            string url;
            try
            {
                url = $"/local-file?token={files.RegisterFile(info.FullName)}";
            }
            catch (IOException)
            {
                continue; // 枚举与登记之间被删掉的竞态文件直接跳过
            }

            var isActive = string.Equals(info.Name, active, StringComparison.OrdinalIgnoreCase);
            entries.Add(new BackgroundEntryDto(info.Name, BackgroundTypeFor(info.Name)!, url, isActive));
        }

        return new { backgrounds = entries };
    }

    /// <summary>激活壁纸库中的一张已有壁纸，无需重新选择文件。</summary>
    private ThemeDto SetBackground(string fileName)
    {
        var full = SoufflePaths.ResolveBackgroundFile(fileName);
        if (full is null || !File.Exists(full))
            throw new BridgeRpcException("not_found", $"背景文件不存在：{fileName}");

        var type = BackgroundTypeFor(fileName)
            ?? throw new BridgeRpcException("invalid_argument", $"不支持的背景文件类型：{Path.GetExtension(fileName)}");
        return theme.SetBackground(type, Path.GetFileName(full));
    }

    /// <summary>删除壁纸库中的一张壁纸；文件删除成功且它正在使用才取消选用。</summary>
    private ThemeDto RemoveBackground(string fileName)
    {
        var full = SoufflePaths.ResolveBackgroundFile(fileName);
        if (full is null || !File.Exists(full))
            throw new BridgeRpcException("not_found", $"背景文件不存在：{fileName}");
        if (BackgroundTypeFor(fileName) is null)
            throw new BridgeRpcException("invalid_argument", $"不支持的背景文件类型：{Path.GetExtension(fileName)}");

        try
        {
            // 从只读源文件复制来的副本可能带只读属性，直接删除会抛 UnauthorizedAccessException
            var attributes = File.GetAttributes(full);
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(full, attributes & ~FileAttributes.ReadOnly);
            File.Delete(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "delete background failed {File}", full);
            throw new BridgeRpcException("io_error", $"删除背景失败：{ex.Message}");
        }

        // 先删文件再取消选用：删除失败时不会出现「背景已清空但文件还在」的状态
        var name = Path.GetFileName(full);
        var wasActive = settings.UiBackgroundType != "none"
            && string.Equals(settings.UiBackgroundFile, name, StringComparison.OrdinalIgnoreCase);
        if (wasActive) theme.ClearBackground();

        return theme.GetTheme();
    }

    /// <summary>选择壁纸文件（图片或视频），复制到 backgrounds/ 并加入壁纸库后设为背景；用户取消时原样返回当前主题。</summary>
    private async Task<object?> PickBackgroundAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var kind = (GetString(parameters, "kind") ?? "image").Trim().ToLowerInvariant();
        var (title, extensions) = kind == "video"
            ? ("选择动态背景视频", (IReadOnlyList<string>)BackgroundVideoExtensions)
            : ("选择背景图片", (IReadOnlyList<string>)BackgroundImageExtensions);

        var source = await window.PickFileAsync(title, extensions).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(source)) return theme.GetTheme();

        // 对话框过滤不是安全边界：按白名单再次校验，不支持的扩展名直接拒绝
        var extension = Path.GetExtension(source).ToLowerInvariant();
        var type = BackgroundTypeFor(source)
            ?? throw new BridgeRpcException("invalid_argument", $"不支持的背景文件类型：{extension}");

        var directory = SoufflePaths.Backgrounds;
        Directory.CreateDirectory(directory);

        // 用 guid 名避免中文/撞名；旧壁纸留在壁纸库里供切换，不删除
        var fileName = $"{Guid.NewGuid():N}{extension}";
        var destination = Path.Combine(directory, fileName);
        File.Copy(source, destination, overwrite: true);
        // File.Copy 会保留源文件的修改时间与只读属性：只读副本会让后续刷新时间戳/删除失败，
        // 旧时间则会让壁纸库按修改时间倒序排列时把新添加的壁纸排到中间甚至末尾
        try
        {
            var attributes = File.GetAttributes(destination);
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(destination, attributes & ~FileAttributes.ReadOnly);
            File.SetLastWriteTimeUtc(destination, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            /* 属性/时间戳刷新失败不影响添加 */
        }
        return theme.SetBackground(type, fileName);
    }

    private object ClearBackground()
    {
        // 只取消选用，backgrounds/ 里的文件保留在壁纸库中供下次切换
        return theme.ClearBackground();
    }

    // ===== 通用设置 =====

    /// <summary>返回通用设置字段（ConfigFieldDto）与分组；值来自当前 SouffleSettings。</summary>
    private object GeneralGet() => new
    {
        fields = GeneralSettingsSchema.Fields.Select(field => new ConfigFieldDto(
            field.Key,
            field.Label,
            field.Description,
            field.Kind,
            field.Options,
            field.Get(settings),
            field.OptionLabels)).ToList(),
        groups = GeneralSettingsSchema.Groups
            .Select(group => new { title = group.Title, keys = group.Keys }).ToList(),
    };

    /// <summary>按 key 写入 SouffleSettings：只赋值属性，落盘与副作用由 PropertyChanged 订阅统一处理。</summary>
    private object GeneralSave(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("values", out var values)
            || values.ValueKind != JsonValueKind.Object)
            throw new BridgeRpcException("invalid_argument", "缺少参数 values");

        foreach (var property in values.EnumerateObject())
        {
            var field = GeneralSettingsSchema.Find(property.Name)
                ?? throw new BridgeRpcException("invalid_argument", $"未知的通用设置项 {property.Name}");
            field.Set(settings, property.Value);
        }

        // 通用页里有几个字段是普通可写属性（没有 PropertyChanged），这里显式落盘；
        // 可观察属性的写入也会触发订阅保存，重复一次无副作用。
        settings.Save();
        return GeneralGet();
    }

    // ===== 备份与迁移 =====

    private async Task<object> ExportDataAsync(CancellationToken cancellationToken)
    {
        var suggested = $"SoufflePet-backup-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
        var path = await window.PickSaveFileAsync("导出 SoufflePet 备份", suggested, [".zip"]).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (path is null) return new { cancelled = true };

        path = EnsureZipExtension(path);
        try
        {
            await dataTransfer.ExportAsync(path, cancellationToken).ConfigureAwait(false);
            return new DataExportResultDto(false, Path.GetFileName(path));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            throw new BridgeRpcException("invalid_argument", ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw new BridgeRpcException("timeout", "导出已取消");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "export data to {Path} failed", path);
            throw new BridgeRpcException("io_error", ex.Message);
        }
    }

    private async Task<object> ImportDataAsync(CancellationToken cancellationToken)
    {
        var archive = await window.PickFileAsync("选择 SoufflePet 数据备份", [".zip"]).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (archive is null) return new { cancelled = true };

        try
        {
            await dataTransfer.ImportAsync(archive, cancellationToken).ConfigureAwait(false);
            return new DataImportResultDto(false, true);
        }
        catch (InvalidDataException ex)
        {
            throw new BridgeRpcException("invalid_argument", $"备份文件无效：{ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            throw new BridgeRpcException("conflict", ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw new BridgeRpcException("timeout", "导入已取消");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "import data from {Archive} failed", archive);
            throw new BridgeRpcException("io_error", ex.Message);
        }
    }

    private static string EnsureZipExtension(string path) =>
        string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase)
            ? path
            : path + ".zip";

    // ===== 参数与通用工具 =====

    private static T Read<T>(JsonElement parameters) where T : class
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new BridgeRpcException("invalid_argument", "参数必须是对象");
        try
        {
            return JsonSerializer.Deserialize<T>(parameters.GetRawText(), WebJson.Options)
                   ?? throw new BridgeRpcException("invalid_argument", "参数不能为空");
        }
        catch (JsonException ex)
        {
            throw new BridgeRpcException("invalid_argument", $"参数格式错误：{ex.Message}");
        }
    }

    private static bool IsHttpUrl(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}