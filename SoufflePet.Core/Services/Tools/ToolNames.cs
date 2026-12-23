// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Services.Tools;

/// <summary>
/// 内置工具名的唯一来源：工具注册、展示标题、分项计量与历史恢复都从这里取，避免各处手写字符串脱钩。
/// 插件 / MCP 工具名由各自提供，不在此列。
/// </summary>
internal static class ToolNames
{
    public const string WebSearch = "web_search";
    public const string GetExpressions = "get_expressions";
    public const string SetExpression = "set_expression";
    public const string ReadFile = "read_file";
    public const string Pwsh = "pwsh";
    public const string Subagent = "subagent";
    public const string WaitAgent = "wait_agent";
    public const string SendMessage = "send_message";
    public const string AskUser = "ask_user";
    public const string Remember = "remember";
    public const string Forget = "forget";
    public const string ReadSkill = "read_skill";
    public const string ListPlugins = "list_plugins";
    public const string SetPluginEnabled = "set_plugin_enabled";
    public const string ReloadPlugins = "reload_plugins";
    public const string ListPlatformConversations = "list_platform_conversations";
    public const string ListSessions = "list_sessions";
    public const string GetSessionHistory = "get_session_history";
    public const string GetPlatformMessages = "get_platform_messages";
    public const string SendPlatformMessage = "send_platform_message";
    public const string SendPlatformAttachment = "send_platform_attachment";
    public const string ShowFile = "show_file";
    public const string WriteFile = "write_file";
    public const string EditFile = "edit_file";
    public const string Grep = "grep";
    public const string Glob = "glob";
    public const string ListScheduledTasks = "list_scheduled_tasks";
    public const string ScheduledTask = "scheduled_task";
    public const string GetStatistics = "get_statistics";
}
