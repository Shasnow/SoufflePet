// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text;
using Serilog;
using SoufflePet.Core.Services.Plugins;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Core.Chat;

/// <summary>命令的参数类型：决定「/命令 」（带空格）之后的候选来源。</summary>
public enum SlashCommandArgumentKind
{
    /// <summary>没有参数，选中即执行。</summary>
    None = 0,

    /// <summary>参数是当前会话可用的对话模型。</summary>
    Model = 1,

    /// <summary>可选自由文本参数：没有候选，选中命令只补全到「/命令 」由用户继续输入。</summary>
    Text = 2,
}

/// <summary>
/// 参数类型的线名：与 React 侧 <c>SlashCommandArgumentKind</c> 的字面量
///（<c>'none' | 'model' | 'text'</c>）一字不差，由 <c>chat.command.list</c> 原样交给界面。
/// </summary>
public static class SlashCommandArgumentKinds
{
    /// <summary>
    /// 逐个列举，兜底分支直接抛：新增参数类型时这里会立刻炸掉（并在 <c>chat.command.list</c> 上暴露），
    /// 而不是静默降级成 <c>none</c>——那会让界面把「需要参数」的命令渲染成「选中即执行」，且没有任何报错可查。
    /// 不能只靠「少写一条分支让编译器报 CS8524」：枚举允许未命名取值，那样写会留下永久告警。
    /// </summary>
    public static string WireName(this SlashCommandArgumentKind kind) => kind switch
    {
        SlashCommandArgumentKind.None => "none",
        SlashCommandArgumentKind.Model => "model",
        SlashCommandArgumentKind.Text => "text",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "未知的命令参数类型"),
    };
}

/// <summary>
/// 一条命令的定义。<see cref="Name" /> 不含开头的斜杠；
/// <see cref="Usage" /> 是给人看的完整用法，界面预览与 /help 都用它。
/// </summary>
public sealed record SlashCommandDefinition(
    string Name,
    string Summary,
    string Description,
    SlashCommandArgumentKind Argument = SlashCommandArgumentKind.None,
    string? ArgumentLabel = null,
    IReadOnlyList<string>? Aliases = null,
    // 是否允许从消息平台执行；涉及敏感操作的命令只能在桌面端主窗口运行。
    bool AllowFromPlatform = true)
{
    /// <summary>别名（含命令本名之外的写法），没有别名时为空列表。</summary>
    public IReadOnlyList<string> AliasList => Aliases ?? [];

    /// <summary>用法：没有参数占位时是 <c>/stop</c>，有参数时是 <c>/model [模型名称/模型ID]</c>。</summary>
    public string Usage => string.IsNullOrEmpty(ArgumentLabel)
        ? ContractName
        : $"{ContractName} [{ArgumentLabel}]";

    /// <summary>契约里的写法：带斜杠的命令名。</summary>
    public string ContractName => SlashCommandCatalog.Trigger + Name;
}

/// <summary>命令目录：进程内唯一的事实源，前端由 <c>chat.command.list</c> 读取，平台消息在 Core 内直接匹配。</summary>
public static class SlashCommandCatalog
{
    /// <summary>触发字符：用户输入以它开头即进入命令模式。</summary>
    public const char Trigger = '/';

    /// <summary>全部命令（按界面展示顺序）。</summary>
    public static IReadOnlyList<SlashCommandDefinition> All { get; } =
    [
        new(
            "model",
            "切换当前会话使用的对话模型",
            "切换当前会话使用的对话模型，可以填模型名称、模型标识或列表里的序号；" +
            "不带参数时列出当前全部可用模型。切换立即生效，应用到当前会话后续的所有对话，" +
            "同时记为默认模型（之后新开的会话也用它）。",
            SlashCommandArgumentKind.Model,
            "模型名称/模型ID",
            ["m", "models"]),
        new(
            "stop",
            "停止当前正在生成的回复",
            "停止当前会话正在生成的回复，已输出的内容会保留。",
            SlashCommandArgumentKind.None,
            null,
            ["cancel"]),
        new(
            "compact",
            "压缩当前会话的上下文",
            "把较早的对话总结成摘要、只保留窗口预算内的最近原文，释放上下文窗口；" +
            "通常不需要手动执行，接近窗口上限时会自动压缩。",
            SlashCommandArgumentKind.None,
            null,
            ["compress"]),
        new(
            "clear",
            "清空当前会话的上下文",
            "清空当前会话的模型上下文、压缩摘要与回滚检查点，让后续对话从空白开始；" +
            "聊天记录、会话、工作区与文件都保留，重启或重开会话后也仍是已清空的状态。"),
        new(
            "rewind",
            "回滚对话与文件到某一轮之前",
            "把对话与工作区文件一起回滚到某一轮提问之前：删除该轮及之后的消息并还原文件，" +
            "被回滚的提问文本会回填到输入框。不带参数时列出本会话的检查点（编号 1 是最新的一轮），" +
            "用 /rewind 2 或 /rewind <检查点id> 回滚。rollback / checkpoint 是它的别名。",
            SlashCommandArgumentKind.Text,
            "序号/检查点ID",
            ["rollback", "checkpoint"],
            // 回滚会删除对话并静默改写用户工作区文件：只允许在桌面端执行
            AllowFromPlatform: false),
        new(
            "help",
            "列出全部命令",
            "列出全部命令与用法。",
            SlashCommandArgumentKind.None,
            null,
            ["?"]),
    ];

    /// <summary>按命令名或别名查找（忽略大小写与开头的斜杠）。</summary>
    public static SlashCommandDefinition? Find(string? name)
    {
        var key = NormalizeName(name);
        if (key.Length == 0) return null;

        foreach (var command in All)
        {
            if (string.Equals(command.Name, key, StringComparison.OrdinalIgnoreCase)) return command;
            if (command.AliasList.Any(alias => string.Equals(alias, key, StringComparison.OrdinalIgnoreCase)))
                return command;
        }

        return null;
    }

    /// <summary>去掉开头的斜杠与首尾空白，得到用于匹配的命令名。</summary>
    public static string NormalizeName(string? name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        return trimmed.Length > 0 && trimmed[0] == Trigger ? trimmed[1..].Trim() : trimmed;
    }

    /// <summary>/help 的正文：列出全部命令与用法；从消息平台执行时只列平台可用的命令。</summary>
    public static string HelpText(bool fromPlatform = false) => HelpText(All, fromPlatform);

    /// <summary>按给定命令集合生成 /help 正文（内置命令 + 插件命令）。</summary>
    public static string HelpText(IReadOnlyList<SlashCommandDefinition> commands, bool fromPlatform = false)
    {
        var builder = new StringBuilder("可用命令：");
        foreach (var command in commands)
        {
            if (fromPlatform && !command.AllowFromPlatform) continue;
            builder.Append('\n').Append(command.Usage).Append(" · ").Append(command.Summary);
        }

        if (fromPlatform) builder.Append("\n（回滚等敏感命令只能在桌面端主窗口执行。）");
        return builder.ToString();
    }
}

/// <summary>解析后的命令输入。命令名可能不属于已知命令，是否已知由调用方判断。</summary>
public readonly record struct SlashCommandInput(string Name, string Argument, bool HasArgumentSeparator);

/// <summary>命令的解析：只认「以斜杠开头 + 非空的命令名」，其余一律当普通文本。</summary>
public static class SlashCommandParser
{
    /// <summary>
    /// 把一段输入解析成命令名 + 参数。命令名取斜杠之后的第一段（到空白为止），
    /// 参数取剩余内容并去掉首尾空白；只认单行输入，不是命令时返回 false。
    /// 结尾空白不算已输入参数（`/model` 与 `/model ` 同义），但 `/model ` 里的空格
    /// 仍然算「已经进入参数阶段」，界面据此列出模型候选。
    ///
    /// 空白按 <see cref="char.IsWhiteSpace(char)" /> 判定（含全角空格 U+3000、NBSP U+00A0、NEL U+0085），
    /// 与 React 侧 slashCommands.ts 的分界规则保持一致：否则 `/model　reason` 在界面上是
    /// 「命令 + 参数」，到宿主却会拼成一个不存在的命令名。
    /// </summary>
    public static bool TryParse(string? text, out SlashCommandInput input)
    {
        input = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (text.Contains('\n') || text.Contains('\r')) return false;

        var trimmed = text.TrimStart();
        if (trimmed[0] != SlashCommandCatalog.Trigger) return false;

        var body = trimmed[1..];
        if (body.Length == 0) return false;

        var separator = IndexOfWhiteSpace(body);
        var name = separator < 0 ? body : body[..separator];
        if (name.Length == 0) return false;

        var argument = separator < 0 ? string.Empty : body[(separator + 1)..].Trim();
        input = new SlashCommandInput(name, argument, separator >= 0);
        return true;
    }

    /// <summary>第一个 Unicode 空白字符的下标；没有则返回 -1。</summary>
    private static int IndexOfWhiteSpace(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            if (char.IsWhiteSpace(text[index])) return index;
        }

        return -1;
    }
}

/// <summary>
/// 模糊打分：先精确、再前缀、再包含，最后允许字符跳跃（子序列）匹配，
/// 这样「dschat」也能命中「deepseek-chat」。供 <c>/model</c> 执行时把参数解析成具体模型；
/// 界面联想列表的排序由 React 侧按同样的评分规则自行实现。
/// </summary>
public static class SlashCommandFuzzy
{
    /// <summary>不匹配。</summary>
    public const int NoMatch = -1;

    /// <summary>单字段打分：越高越匹配；空查询时所有候选同分。</summary>
    public static int Score(string? candidate, string? query)
    {
        var text = (candidate ?? string.Empty).Trim();
        var pattern = (query ?? string.Empty).Trim();
        if (pattern.Length == 0) return 1;
        if (text.Length == 0) return NoMatch;

        if (string.Equals(text, pattern, StringComparison.OrdinalIgnoreCase)) return 1000;

        if (text.StartsWith(pattern, StringComparison.OrdinalIgnoreCase))
            return 900 - Math.Min(200, text.Length - pattern.Length);

        var index = text.IndexOf(pattern, StringComparison.OrdinalIgnoreCase);
        if (index >= 0) return 700 - Math.Min(200, index);

        var gaps = SubsequenceGaps(text, pattern);
        return gaps < 0 ? NoMatch : 500 - Math.Min(400, gaps);
    }

    /// <summary>多个字段里取最高分（命令名 + 别名 + 显示名这类场景）。</summary>
    public static int ScoreAny(string? query, params string?[] candidates)
    {
        var best = NoMatch;
        foreach (var candidate in candidates)
        {
            var score = Score(candidate, query);
            if (score > best) best = score;
        }

        return best;
    }

    /// <summary>
    /// 子序列匹配的「跳跃代价」：跳过越多字符代价越大；不匹配返回 -1。
    /// 汉字按字符处理，因此按拼音缩写搜中文名称不生效，按中文片段搜仍然可用。
    /// </summary>
    private static int SubsequenceGaps(string text, string pattern)
    {
        var source = text.ToLowerInvariant();
        var target = pattern.ToLowerInvariant();
        var gaps = 0;
        var cursor = 0;
        foreach (var character in target)
        {
            var found = source.IndexOf(character, cursor);
            if (found < 0) return -1;
            gaps += found - cursor;
            cursor = found + 1;
        }

        return gaps;
    }
}

/// <summary>
/// 命令的执行：解析、模型参数匹配与会话操作都在这里，供宿主桥与平台消息共用。
/// 界面侧的联想面板由 React（slashCommands.ts）自行根据 <c>chat.command.list</c> 的目录计算，
/// 不经过本类——两侧只共享命令定义与解析规则，不存在重复的「补全」实现。
/// </summary>
public static class SlashCommands
{
    private static readonly ILogger Logger = Log.ForContext(typeof(SlashCommands));

    private sealed record ResolvedCommand(SlashCommandDefinition Definition, PluginCommandRegistration? Plugin);

    /// <summary>合并内置命令与插件命令后的完整目录（插件命令按发现顺序，冲突项被跳过）。</summary>
    public static IReadOnlyList<SlashCommandDefinition> ListCommands(
        IReadOnlyList<PluginCommandRegistration>? pluginCommands = null) =>
        [.. BuildCatalog(pluginCommands).Select(item => item.Definition)];

    /// <summary>按命令名或别名查找（内置优先，其次插件命令）。</summary>
    public static SlashCommandDefinition? FindCommand(
        string? name,
        IReadOnlyList<PluginCommandRegistration>? pluginCommands = null) =>
        FindInCatalog(BuildCatalog(pluginCommands), name)?.Definition;

    private static List<ResolvedCommand> BuildCatalog(IReadOnlyList<PluginCommandRegistration>? pluginCommands)
    {
        var result = new List<ResolvedCommand>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var command in SlashCommandCatalog.All)
        {
            result.Add(new ResolvedCommand(command, null));
            used.Add(command.Name);
            foreach (var alias in command.AliasList) used.Add(alias);
        }

        if (pluginCommands is null) return result;

        foreach (var registration in pluginCommands)
        {
            var command = registration.Command;
            var name = command.Name?.Trim() ?? string.Empty;
            if (name.Length == 0 || name.StartsWith('/') || name.Any(char.IsWhiteSpace)
                || command.Handler is null || string.IsNullOrWhiteSpace(command.Summary))
            {
                Logger.Warning("plugin command rejected plugin={Plugin} name={Name}", registration.PluginId, command.Name);
                continue;
            }

            var aliases = new List<string>();
            var invalid = false;
            foreach (var raw in command.AliasList)
            {
                var alias = raw?.Trim() ?? string.Empty;
                if (alias.Length == 0 || alias.StartsWith('/') || alias.Any(char.IsWhiteSpace))
                {
                    invalid = true;
                    break;
                }
                aliases.Add(alias);
            }

            if (invalid)
            {
                Logger.Warning("plugin command rejected plugin={Plugin} name={Name}: 别名不合法",
                    registration.PluginId, name);
                continue;
            }

            var keys = new List<string> { name };
            keys.AddRange(aliases);
            if (keys.Any(used.Contains))
            {
                Logger.Warning("plugin command skipped plugin={Plugin} name={Name}: 与已有命令或别名冲突",
                    registration.PluginId, name);
                continue;
            }

            var definition = new SlashCommandDefinition(
                name,
                command.Summary.Trim(),
                command.Description?.Trim() ?? string.Empty,
                string.IsNullOrWhiteSpace(command.ArgumentLabel)
                    ? SlashCommandArgumentKind.None
                    : SlashCommandArgumentKind.Text,
                string.IsNullOrWhiteSpace(command.ArgumentLabel) ? null : command.ArgumentLabel,
                aliases.Count > 0 ? aliases : null,
                command.AllowFromPlatform);
            result.Add(new ResolvedCommand(definition, registration));
            foreach (var key in keys) used.Add(key);
        }

        return result;
    }

    private static ResolvedCommand? FindInCatalog(IReadOnlyList<ResolvedCommand> catalog, string? name)
    {
        var key = SlashCommandCatalog.NormalizeName(name);
        if (key.Length == 0) return null;

        foreach (var item in catalog)
        {
            var command = item.Definition;
            if (string.Equals(command.Name, key, StringComparison.OrdinalIgnoreCase)) return item;
            if (command.AliasList.Any(alias => string.Equals(alias, key, StringComparison.OrdinalIgnoreCase)))
                return item;
        }

        return null;
    }

    /// <summary>
    /// 执行一条命令。失败不抛异常：返回 <see cref="SlashCommandResult.Success" /> = false 与可读原因，
    /// 界面提示、平台消息回执都用同一份文案。
    /// 执行结果会写进会话的可见消息（通知气泡）：页面刷新后仍在（会话还在内存里），
    /// 但通知气泡**不落盘**——会话关闭 / 空闲卸载或应用重启后就不再出现。
    /// <paramref name="fromPlatform" /> 为 true 时拒绝只在桌面端可用的命令（如回滚）。
    /// 草稿由界面在提交命令的那一刻自行清空并同步，宿主不碰草稿：命令可能跑几分钟（<c>/compact</c>），
    /// 期间用户输入的新内容不能被命令成功后的回调冲掉。
    /// </summary>
    public static async Task<SlashCommandResult> ExecuteAsync(
        ChatSession session,
        string? text,
        bool fromPlatform = false,
        IReadOnlyList<PluginCommandRegistration>? pluginCommands = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (!SlashCommandParser.TryParse(text, out var input))
            return new SlashCommandResult(false, string.Empty, "这不是命令。");

        var catalog = BuildCatalog(pluginCommands);
        var resolved = FindInCatalog(catalog, input.Name);
        if (resolved is null)
            return new SlashCommandResult(false, input.Name,
                $"没有 /{input.Name} 这条命令，输入 /help 查看全部命令。");

        var command = resolved.Definition;
        SlashCommandResult result;
        try
        {
            if (fromPlatform && !command.AllowFromPlatform)
            {
                result = new SlashCommandResult(false, command.Name,
                    $"{command.Usage} 只能在桌面端主窗口执行，消息平台里不支持。");
            }
            else if (resolved.Plugin is { } plugin)
            {
                result = await ExecutePluginCommandAsync(session, plugin, command, input.Argument, fromPlatform,
                    cancellationToken).ConfigureAwait(false);
            }
            else if (command.Name == "model")
                result = await SelectModelAsync(session, input.Argument).ConfigureAwait(false);
            else if (command.Name == "stop")
                result = await StopAsync(session).ConfigureAwait(false);
            else if (command.Name == "compact")
                result = await CompactAsync(session).ConfigureAwait(false);
            else if (command.Name == "clear")
                result = ClearAsync(session);
            else if (command.Name == "rewind")
                result = await RewindAsync(session, input.Argument).ConfigureAwait(false);
            else if (command.Name == "help")
                result = new SlashCommandResult(true, command.Name, SlashCommandCatalog.HelpText(
                    [.. catalog.Select(item => item.Definition)], fromPlatform));
            else
                result = new SlashCommandResult(false, command.Name, $"没有 /{command.Name} 这条命令。");
        }
        catch (ChatSessionException ex)
        {
            result = new SlashCommandResult(false, command.Name, ex.Message);
        }

        await session.AddNoticeAsync(NoticeText(command, result)).ConfigureAwait(false);
        return result;
    }

    private static async Task<SlashCommandResult> ExecutePluginCommandAsync(
        ChatSession session,
        PluginCommandRegistration registration,
        SlashCommandDefinition command,
        string argument,
        bool fromPlatform,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await registration.Command.Handler(
                new PluginCommandContext(session.Id, argument, fromPlatform), cancellationToken).ConfigureAwait(false);
            return new SlashCommandResult(
                result.Success,
                command.Name,
                result.Message ?? string.Empty,
                Skipped: result.Skipped);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "plugin command failed plugin={Plugin} command={Command}",
                registration.PluginId, command.Name);
            return new SlashCommandResult(false, command.Name, $"插件命令执行失败：{ex.Message}");
        }
    }

    private static string NoticeText(SlashCommandDefinition command, SlashCommandResult result) =>
        result.Success || result.Skipped
            ? $"{command.ContractName} · {result.Message}"
            : $"{command.ContractName} 未执行：{result.Message}";

    private static Task<SlashCommandResult> SelectModelAsync(ChatSession session, string argument)
    {
        var snapshot = session.Snapshot;
        var models = snapshot.Models;
        if (models.Count == 0)
            return Task.FromResult(new SlashCommandResult(false, "model",
                "当前没有可用的对话模型，请先在设置里配置提供商与模型。"));

        if (string.IsNullOrWhiteSpace(argument))
        {
            var current = models.FirstOrDefault(model =>
                string.Equals(model.Key, snapshot.SelectedModelKey, StringComparison.Ordinal));
            var listing = string.Join("\n", models.Select((model, index) =>
                $"  {index + 1}. {model.Name}（{model.Provider} · {model.ModelId}）" +
                (ReferenceEquals(model, current) ? " ← 当前" : string.Empty)));
            // 只是列出可用模型，没有做改动：按提示呈现，不算失败
            return Task.FromResult(new SlashCommandResult(false, "model",
                $"当前模型：{Describe(current)}。\n可用模型：\n{listing}\n用法：/model [模型名称/模型ID]",
                Skipped: true));
        }

        var resolution = ResolveModel(models, argument);
        if (resolution.Model is null)
            return Task.FromResult(new SlashCommandResult(false, "model", resolution.Error ?? "没有找到该模型。"));

        return SelectModelCoreAsync(session, resolution.Model);
    }

    private static async Task<SlashCommandResult> SelectModelCoreAsync(ChatSession session, ChatModelState model)
    {
        await session.SelectModelAsync(model.Key).ConfigureAwait(false);
        return new SlashCommandResult(true, "model",
            $"已切换模型：{Describe(model)}，本会话立即生效，并记为默认模型（新会话沿用）。", model.Key);
    }

    private static async Task<SlashCommandResult> StopAsync(ChatSession session)
    {
        // 压缩期间没有活动 turn：`/stop` 也要能中断摘要生成，所以先看压缩
        if (!session.Snapshot.Generating)
        {
            if (!session.Compacting) return new SlashCommandResult(false, "stop", "当前没有正在生成的回复。");

            await session.StopAsync().ConfigureAwait(false);
            return new SlashCommandResult(true, "stop", "已请求停止压缩上下文。");
        }

        await session.StopAsync().ConfigureAwait(false);
        return new SlashCommandResult(true, "stop", "已请求停止当前回复。");
    }

    /// <summary>
    /// 手动压缩上下文。压缩过程本身会插一条「正在压缩上下文…」，结果由 <see cref="ExecuteAsync" />
    /// 统一包成通知；成败按 <see cref="CompactionStatus" /> 判断，不看文案。
    /// </summary>
    private static async Task<SlashCommandResult> CompactAsync(ChatSession session)
    {
        var outcome = await session.CompactAsync().ConfigureAwait(false);
        return outcome.Status switch
        {
            CompactionStatus.Compacted => new SlashCommandResult(true, "compact", outcome.Message),
            CompactionStatus.Failed => new SlashCommandResult(false, "compact", outcome.Message),
            // 无需压缩 / 用户取消：都不算失败，按提示呈现
            _ => new SlashCommandResult(false, "compact", outcome.Message, Skipped: true),
        };
    }

    /// <summary>
    /// 清空当前会话的模型上下文、压缩摘要与回滚检查点，聊天记录、会话与文件保持不变。
    /// 清空后落盘标记为「已清空」，重启或重开会话也不会再把旧对话装回上下文。
    /// 忙碌（生成 / 压缩 / 回滚 / 排队）时 <see cref="ChatSession.ClearContext" /> 抛
    /// <see cref="ChatSessionException" />，由 <see cref="ExecuteAsync" /> 统一转成失败结果。
    /// </summary>
    private static SlashCommandResult ClearAsync(ChatSession session)
    {
        session.ClearContext();
        return new SlashCommandResult(true, "clear",
            "已清空当前会话上下文：模型不再记得此前对话；回滚检查点已一并清空，" +
            "这些轮次将无法再回滚，聊天记录与文件保持不变。");
    }

    /// <summary>
    /// 统一回滚：无参数时列出带编号的检查点；参数是序号（1 = 最新）或检查点 id。
    /// 每次回滚都会同时还原对话与文件。
    /// </summary>
    private static async Task<SlashCommandResult> RewindAsync(ChatSession session, string argument)
    {
        var query = argument.Trim();

        var directory = session.SessionDirectory;
        var checkpoints = SessionCheckpoints.LoadRewindable(directory);
        if (checkpoints.Count == 0)
        {
            return new SlashCommandResult(false, "rewind",
                "当前会话还没有检查点：开始一轮对话后才会生成。", Skipped: true);
        }

        if (query.Length == 0)
            return new SlashCommandResult(false, "rewind",
                SessionCheckpoints.FormatCommandList(checkpoints), Skipped: true);

        var index = ResolveCheckpointIndex(checkpoints, query);
        if (index < 0)
            return new SlashCommandResult(false, "rewind",
                $"没有「{query}」这个检查点，输入 /rewind 查看可用编号。");

        var result = await session
            .RewindToCheckpointAsync(checkpoints[index].Id, null, CancellationToken.None)
            .ConfigureAwait(false);
        return ToRewindResult("rewind", result);
    }

    private static SlashCommandResult ToRewindResult(string command, SessionRewindResult result) =>
        new(result.Success, command, result.Message);

    /// <summary>序号（1 = 最新）或完整 id → 检查点下标；都匹配不上返回 -1。</summary>
    private static int ResolveCheckpointIndex(IReadOnlyList<StoredCheckpoint> checkpoints, string query)
    {
        if (int.TryParse(query, out var ordinal) && ordinal >= 1 && ordinal <= checkpoints.Count)
            return ordinal - 1;

        for (var index = 0; index < checkpoints.Count; index++)
        {
            if (string.Equals(checkpoints[index].Id, query, StringComparison.Ordinal)) return index;
        }

        return -1;
    }

    /// <summary>模型解析结果：成功时 <see cref="Model" /> 非空，失败时 <see cref="Error" /> 是可读原因。</summary>
    public readonly record struct ModelResolution(ChatModelState? Model, string? Error);

    /// <summary>
    /// 把参数解析成会话里的模型：支持序号（列表第几个）、模型名称、模型标识、
    /// <c>提供商/标识</c> 与完整键；都不匹配时按模糊分取最高的一项，并列则不猜。
    /// </summary>
    public static ModelResolution ResolveModel(IReadOnlyList<ChatModelState> models, string? argument)
    {
        var query = (argument ?? string.Empty).Trim();
        if (query.Length == 0) return new ModelResolution(null, null);

        if (int.TryParse(query, out var ordinal) && ordinal >= 1 && ordinal <= models.Count)
            return new ModelResolution(models[ordinal - 1], null);

        var exact = models.FirstOrDefault(model => string.Equals(model.Key, query, StringComparison.OrdinalIgnoreCase))
            ?? models.FirstOrDefault(model => string.Equals(model.ModelId, query, StringComparison.OrdinalIgnoreCase))
            ?? models.FirstOrDefault(model => string.Equals(model.Name, query, StringComparison.OrdinalIgnoreCase))
            ?? models.FirstOrDefault(model => string.Equals(model.Name.Trim(), query, StringComparison.OrdinalIgnoreCase))
            ?? models.FirstOrDefault(model => string.Equals($"{model.Provider}/{model.ModelId}", query,
                StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return new ModelResolution(exact, null);

        var scored = new List<(ChatModelState Model, int Score)>();
        foreach (var model in models)
        {
            var score = SlashCommandFuzzy.ScoreAny(query, model.Name, model.ModelId, $"{model.Provider}/{model.ModelId}");
            if (score != SlashCommandFuzzy.NoMatch) scored.Add((model, score));
        }

        if (scored.Count == 0)
            return new ModelResolution(null,
                $"没有匹配「{query}」的模型，输入 /model 查看当前可用模型。");

        scored.Sort((left, right) => right.Score.CompareTo(left.Score));
        if (scored.Count > 1 && scored[0].Score == scored[1].Score)
        {
            var candidates = string.Join("、", scored.Where(entry => entry.Score == scored[0].Score)
                .Select(entry => entry.Model.Name));
            return new ModelResolution(null, $"「{query}」匹配到多个模型：{candidates}，请写得更具体一些。");
        }

        return new ModelResolution(scored[0].Model, null);
    }

    private static string Describe(ChatModelState? model) =>
        model is null ? "（未选择）" : $"{model.Name}（{model.Provider} · {model.ModelId}）";
}

/// <summary>
/// 命令的执行结果。<see cref="ModelKey" /> 只在切换模型成功时有值；
/// <see cref="Skipped" /> 表示命令没有做任何改动但不是错误（列表、无需压缩、用户取消），
/// 界面按提示呈现——不要用「消息文案开头是什么」来表达这种区别。
/// </summary>
public sealed record SlashCommandResult(
    bool Success,
    string CommandName,
    string Message,
    string? ModelKey = null,
    bool Skipped = false);
