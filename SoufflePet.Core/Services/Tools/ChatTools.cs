// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.AI;
using Serilog;

namespace SoufflePet.Core.Services.Tools;

/// <summary>
/// 对话模型可调用的本地工具集（含切换表情、执行命令这两个有副作用的工具）：
/// 由 AIFunctionFactory 依据方法签名与 <see cref="DescriptionAttribute"/> 生成工具声明，
/// 模型按需发起调用，本地执行后再把结果回传给模型。
/// </summary>
public sealed partial class ChatTools
{
    private static readonly ILogger Logger = Log.ForContext<ChatTools>();

    /// <summary>命令执行的默认超时（秒）：模型没指定 timeout_seconds 时使用。</summary>
    private const int DefaultShellTimeoutSeconds = 30;

    /// <summary>命令执行允许的最大超时（秒）：模型传得更大时按此上限处理。</summary>
    private const int MaxShellTimeoutSeconds = 1800;

    /// <summary>命令输出回传给模型的最大长度，超出截断。</summary>
    private const int ShellOutputMaxLength = 32768;

    /// <summary>
    /// 主进程退出后等待管道 EOF 的宽限时间：命令拉起后台进程（如浏览器 daemon）时，
    /// 管道写端仍被其持有，EOF 永远不会到来，只能收完已缓冲的输出就返回。
    /// </summary>
    private static readonly TimeSpan OutputDrainTimeout = TimeSpan.FromMilliseconds(300);

    /// <summary>媒体文件（图片/音频）读入内存的最大字节数，超出只回报文件信息、不读内容。</summary>
    private const long ReadFileMaxBytes = 20L * 1024 * 1024;

    /// <summary>grep 最多返回的匹配条数；超过时完整匹配列表写入文件。</summary>
    private const int GrepMaxResults = 250;

    /// <summary>glob 查找最多返回的条数；超过时前 100 条照常返回，完整列表写入文件。</summary>
    private const int GlobMaxResults = 100;

    /// <summary>搜索时跳过这些目录（版本库与构建产物）；glob 可用 includeIgnored 绕过。</summary>
    private static readonly HashSet<string> SearchSkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", "node_modules", "bin", "obj", ".vs", ".idea", "dist", "build", "coverage"
    };

    /// <summary>读取文本文件时默认与允许返回的最大行数。</summary>
    private const int ReadFileDefaultLines = 2000;
    private const int ReadFileMaxLines = 8000;

    /// <summary>单行过长时的截断字符数，防止压缩代码 / 单行 JSON 一次占满上下文。</summary>
    internal const int ReadFileMaxLineChars = 16384;

    /// <summary>读取其他会话记录时默认与允许的最大轮数。</summary>
    private const int SessionHistoryDefaultTurns = 20;
    private const int SessionHistoryMaxTurns = 200;

    /// <summary>会话记录里单条消息与会话列表预览的最大长度。</summary>
    private const int SessionHistoryMessageMaxLength = 2000;
    private const int SessionHistoryPreviewLength = 80;

    /// <summary>会话记录整体回传给模型的最大长度，超出截断。</summary>
    private const int SessionHistoryOutputMaxLength = 32768;

    /// <summary>本地展示文件的最大字节数，超出时只回报文件信息、不展示。</summary>
    private const long ShowFileMaxBytes = 50L * 1024 * 1024;

    /// <summary>可编辑文本文件的最大字节数：再大就不读入内存，避免一次编辑把进程内存吃满。</summary>
    private const long MaxEditableBytes = 10L * 1024 * 1024;

    /// <summary>写入内容的字符上限。</summary>
    private const int MaxEditChars = 512 * 1024;

    /// <summary>写文件统一用不带 BOM 的 UTF-8。</summary>
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>按扩展名识别图片，决定平台按图片发送还是在窗口里预览；历史恢复展示气泡时也用它。</summary>
    internal static readonly HashSet<string> ImageExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp" };

    /// <summary>一次提问最多展示的问题数，超出的忽略（面板放不下，也避免模型刷屏）。</summary>
    private const int AskUserMaxQuestions = 6;

    /// <summary>每个问题的预设选项上限，超出的忽略。</summary>
    private const int AskUserMaxOptions = 6;

    /// <summary>联网搜索接口（百度千帆 AI 搜索）：POST + Bearer API Key。</summary>
    private const string WebSearchEndpoint = "https://qianfan.baidubce.com/v2/ai_search/web_search";

    /// <summary>联网搜索使用的命名 HttpClient（在组合根注册，超时 20 秒）。</summary>
    public const string WebSearchClientName = "web-search";

    /// <summary>单条搜索摘要回传给模型的最大长度，超出截断。</summary>
    private const int SearchSnippetMaxLength = 400;

    /// <summary>搜索结果整体回传给模型的最大长度，超出截断。</summary>
    private const int SearchOutputMaxLength = 6000;

    /// <summary>定时任务内容在列表与审批面板里的预览长度，超出截断。</summary>
    private const int TaskContentPreviewLength = 80;

    /// <summary>查看单条定时任务时回传的任务内容上限，超出截断。</summary>
    private const int TaskContentDetailMaxLength = 4000;

    /// <summary>定时任务允许的最小间隔（分钟）。</summary>
    private const int MinTaskIntervalMinutes = 1;

    /// <summary>定时任务允许的最大间隔（分钟，7 天）。</summary>
    private const int MaxTaskIntervalMinutes = 10080;

    private readonly SouffleSettings _settings;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IPetController _expressions;
    private readonly ChatToolAccess _access;
    private readonly ChatMemory _memory;
    private readonly IMcpToolService _mcp;
    private readonly ISkillService _skills;
    private readonly IPluginService _plugins;
    private readonly UserQuestionService _questions;
    private readonly PlatformService _platforms;
    private readonly ChatFileService _files;
    private readonly IScheduledTaskService _scheduledTasks;
    private readonly IStatisticsService _statistics;
    private readonly ISubagentService _subagents;

    public ChatTools(
        SouffleSettings settings,
        IHttpClientFactory httpClientFactory,
        IPetController expressions,
        ChatToolAccess access,
        ChatMemory memory,
        IMcpToolService mcp,
        ISkillService skills,
        IPluginService plugins,
        UserQuestionService questions,
        PlatformService platforms,
        ChatFileService files,
        IScheduledTaskService scheduledTasks,
        IStatisticsService statistics,
        ISubagentService subagents)
    {
        _settings = settings;
        _httpClientFactory = httpClientFactory;
        _expressions = expressions;
        _access = access;
        _memory = memory;
        _mcp = mcp;
        _skills = skills;
        _plugins = plugins;
        _questions = questions;
        _platforms = platforms;
        _files = files;
        _scheduledTasks = scheduledTasks;
        _statistics = statistics;
        _subagents = subagents;
        Tools =
        [
            AIFunctionFactory.Create(
                WebSearch,
                "web_search",
                "Search the web for current information"),
            AIFunctionFactory.Create(
                GetExpressions,
                "get_expressions",
                "List the available expressions of the current Live2D model and the one being shown"),
            AIFunctionFactory.Create(
                SetExpression,
                "set_expression",
                "Switch the pet's Live2D expression; an empty string restores the default"),
            AIFunctionFactory.Create(
                ReadFile,
                "read_file",
                "Read file contents; supports text, images and audio"),
            AIFunctionFactory.Create(
                RunPwshCommand,
                "pwsh",
                "Run a PowerShell command and return its exit code and output"),
            AIFunctionFactory.Create(
                SpawnSubagent,
                "subagent",
                "Create a subagent to run an independent subtask: it runs in the background in its own sub-session and returns immediately without blocking the current reply"),
            AIFunctionFactory.Create(
                WaitForAgent,
                "wait_agent",
                "Wait for the subagent's current turn to finish and return its conclusion; leave agent empty to wait for all direct subagents"),
            AIFunctionFactory.Create(
                SendMessageToAgent,
                "send_message",
                "Send another message to a subagent: starts a new turn when it is idle, queues when it is running"),
            AIFunctionFactory.Create(
                AskUser,
                "ask_user",
                "Ask the user questions to fill in missing information: give 2-5 preset options per question; "
                + "the UI adds an \"Other\" option; returns the answers once the user replies to all of them"),
            AIFunctionFactory.Create(
                Remember,
                "remember",
                "Write to long-term memory; the same key overwrites the old value"),
            AIFunctionFactory.Create(
                Forget,
                "forget",
                "Delete one entry from long-term memory"),
            AIFunctionFactory.Create(
                ReadSkill,
                "read_skill",
                "Read the full instructions of a skill"),
            AIFunctionFactory.Create(
                ListPlugins,
                "list_plugins",
                "List discovered plugins with their id, version, enabled state and provided tools"),
            AIFunctionFactory.Create(
                SetPluginEnabled,
                "set_plugin_enabled",
                "Enable or disable a plugin: once enabled, its tools are available from the next turn"),
            AIFunctionFactory.Create(
                ReloadPlugins,
                "reload_plugins",
                "Rescan the plugin directory to discover added or removed plugins; already loaded plugins keep running"),
            AIFunctionFactory.Create(
                ListPlatformConversations,
                "list_platform_conversations",
                "List all conversations (group / private) currently known on the message platforms with their conversation ids"),
            AIFunctionFactory.Create(
                ListSessions,
                "list_sessions",
                "List local conversations (excluding subagent and scheduled-task conversations); can list only those updated on a given day"),
            AIFunctionFactory.Create(
                GetSessionHistory,
                "get_session_history",
                "Read the recent turns of a conversation, or the turns in a given time range (start inclusive, end exclusive)"),
            AIFunctionFactory.Create(
                GetPlatformMessages,
                "get_platform_messages",
                "Read recent messages from a conversation on a message platform"),
            AIFunctionFactory.Create(
                SendPlatformMessage,
                "send_platform_message",
                "Send a message to a conversation on a message platform"),
            AIFunctionFactory.Create(
                SendPlatformAttachment,
                "send_platform_attachment",
                "Send a file to a conversation on a message platform"),
            AIFunctionFactory.Create(
                ShowFile,
                "show_file",
                "Show a file in the chat UI"),
            AIFunctionFactory.Create(
                WriteFile,
                "write_file",
                "Write a text file: create it or overwrite it entirely; relative paths resolve against the current session workspace"),
            AIFunctionFactory.Create(
                EditFile,
                "edit_file",
                "Edit a text file by replacing a piece of old text with new text; returns a summary of the change"),
            AIFunctionFactory.Create(
                Grep,
                "grep",
                "Search file contents with a .NET regex and return matching lines with line numbers grouped by file; case-sensitive, prefix (?i) to ignore case, "
                + "skips .git, node_modules and hidden files by default; "
                + "at most 250 matches; when there are more, the path of the full match list is returned"),
            AIFunctionFactory.Create(
                Glob,
                "glob",
                "Find files (not directories) by glob pattern, including hidden files and skipping .git / node_modules by default"
                + " (includeIgnored=true searches those too); "
                + "returns up to 100 paths sorted by modification time, newest first; when there are more, the first 100 are kept and the path of the full list is returned"),
            AIFunctionFactory.Create(
                ListScheduledTasks,
                "list_scheduled_tasks",
                "List all scheduled tasks"),
            AIFunctionFactory.Create(
                ScheduledTask,
                ScheduledTaskToolName,
                "Scheduled task tool: action selects the operation - get reads one task in detail, "
                + "create creates, update modifies, delete removes"),
            AIFunctionFactory.Create(
                GetStatistics,
                "get_statistics",
                "Query statistics")
        ];
        LocalToolNames = [.. Tools.Select(t => t.Name)];
    }

    /// <summary>可传给 ChatOptions.Tools 的工具列表。</summary>
    private IReadOnlyList<AITool> Tools { get; }

    /// <summary>本地工具名：插件工具与之重名时由插件服务自动加前缀。</summary>
    private IReadOnlyCollection<string> LocalToolNames { get; }

    /// <summary>内置工具名（仅供测试核对气泡标题规则，名字是手写字符串，没有编译期保护）。</summary>
    internal IReadOnlyCollection<string> BuiltInToolNames => LocalToolNames;

    /// <summary>
    /// 本次请求可用的全部工具：本地工具 + 已启用插件的工具 + 已连接 MCP 服务器的工具（首次调用时连接）。
    /// 插件或 MCP 失败不影响其余工具。
    /// </summary>
    public async Task<IReadOnlyList<AITool>> GetToolsAsync(CancellationToken cancellationToken)
    {
        var pluginTools = await _plugins.GetToolsAsync(LocalToolNames, cancellationToken).ConfigureAwait(false);
        var mcpTools = await _mcp.GetToolsAsync(cancellationToken).ConfigureAwait(false);

        var tools = new List<AITool>(Tools.Count + pluginTools.Count + mcpTools.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tool in Tools.Concat(pluginTools).Concat(mcpTools))
        {
            if (seen.Add(tool.Name)) tools.Add(tool);
        }

        // tools 数组同样属于请求前缀的一部分：按名称固定排序，避免插件 / MCP 服务器的
        // 枚举顺序变化导致每轮 tools 段不同、服务端前缀缓存整段失效。
        tools.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        return tools;
    }

}
