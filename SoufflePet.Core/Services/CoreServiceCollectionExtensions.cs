// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using Microsoft.Extensions.DependencyInjection;

namespace SoufflePet.Core.Services;

/// <summary>
/// Core 组合根：注册与 UI 无关的模型/服务。宿主必须先注册
/// <c>SouffleSettings</c>、<c>IUiDispatcher</c>、<c>IPetController</c> 这些平台实现。
/// </summary>
public static class CoreServiceCollectionExtensions
{
    public static IServiceCollection AddSouffleCore(this IServiceCollection services)
    {
        // 记忆/工具/平台
        services.AddSingleton<MemoryProfile>();
        services.AddSingleton<ChatFileService>();
        services.AddSingleton<IStatisticsService, StatisticsService>();
        services.AddSingleton<PlatformService>();
        services.AddSingleton<PluginUiService>();

        // MCP / 技能 / 插件
        services.AddSingleton<IMcpConfigStore, McpConfigStore>();
        services.AddSingleton<IMcpToolService, McpToolService>();
        services.AddSingleton(McpToolCache.Load());
        services.AddSingleton<ISkillService, SkillService>();
        services.AddSingleton<IPluginService, PluginService>();

        // 子代理：用工厂委托延迟解析 ChatSessionManager，避免
        // ChatTools → ISubagentService → ChatSessionManager → ChatTools 的构造环
        services.AddSingleton<Func<ChatSessionManager>>(sp => () => sp.GetRequiredService<ChatSessionManager>());
        services.AddSingleton<ISubagentService, SubagentService>();

        // LLM / 工具 / 调度 / Live2D 文件操作
        services.AddSingleton<ChatTools>();
        services.AddSingleton<SystemPromptBuilder>();
        services.AddSingleton<ToolsetBuilder>();
        services.AddSingleton<AgentTurn>();
        services.AddSingleton<LlmChatService>();
        // 辅助模型回退包在真实服务外面：主模型不可用时按配置顺序改用辅助模型。
        // 用工厂注入具体实现，避免 FallbackChatService 构造参数是 ILlmChatService 时解析到自己。
        services.AddSingleton<ILlmChatService>(sp => new FallbackChatService(
            sp.GetRequiredService<LlmChatService>(),
            sp.GetRequiredService<SouffleSettings>()));
        services.AddSingleton<ILlmModelCatalog, LlmModelCatalog>();
        services.AddSingleton<IScheduledTaskService, ScheduledTaskService>();
        services.AddSingleton<ILive2DModelService, Live2DModelService>();

        return services;
    }
}