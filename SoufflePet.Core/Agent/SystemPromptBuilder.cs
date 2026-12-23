// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text;
using Serilog;

namespace SoufflePet.Core.Agent;

/// <summary>
/// 系统提示词拼装：按「变化频率从低到高、跨会话共享程度从高到低」排列各块，
/// 保证前缀尽量稳定以命中服务端缓存。随每轮变化的「当前时间」不在这里，由会话追加到用户消息末尾。
/// </summary>
public sealed class SystemPromptBuilder(
    SouffleSettings settings,
    MemoryProfile memory,
    ISkillService skills,
    PlatformService platforms)
{
    private static readonly ILogger Logger = Log.ForContext<SystemPromptBuilder>();
    /// <summary>工作目录下的项目说明文件名：每轮对话完整注入系统提示词。</summary>
    private const string AgentsFileName = "AGENTS.md";

    /// <summary>工作目录下的项目记忆文件名：每轮对话完整注入系统提示词。</summary>
    private const string SouffleFileName = "SOUFFLE.md";

    /// <summary>
    /// 拼装系统提示词分块：全局块 人设 → 子代理 → 消息平台 → 记忆系统 →
    /// 会话块 技能清单 → 工作区（路径与 AGENTS.md / SOUFFLE.md）。
    /// 顺序与拼接结果必须逐字节稳定，调整前先改这段注释与测试。
    /// </summary>
    public List<PromptBlock> BuildBlocks()
    {
        var blocks = new List<PromptBlock>(8);

        // 人设：仅在设置里修改，极低变化；通常体量较大，放最前让稳定前缀尽量长
        var persona = new StringBuilder("You are an AI agent powered by SoufflePet.\n\n");
        persona.AppendLine("## 人设\n");
        persona.AppendLine(settings.ChatSystemPrompt);
        blocks.Add(new PromptBlock("人设", persona.ToString()));

        // 子代理：代码里的静态说明，恒定不变，紧跟人设
        var subagent = new StringBuilder();
        BuildSubagentBlock(subagent);
        blocks.Add(new PromptBlock("子代理", subagent.ToString()));

        // 消息平台：由插件注册的 IMessagePlatform 生成，随插件加载/卸载变化；全局共享，体量小
        var platform = new StringBuilder();
        BuildPlatformBlock(platform);
        if (platform.Length > 0) blocks.Add(new PromptBlock("消息平台", platform.ToString()));

        // 记忆系统：全局记忆档案，remember/forget 变化且按 UpdatedAt 重排；全局共享
        var memoryBlock = new StringBuilder();
        memory.BuildMemoryBlock(memoryBlock);
        if (memoryBlock.Length > 0) blocks.Add(new PromptBlock("长期记忆", memoryBlock.ToString()));

        // 技能清单：扫描用户级与「当前工作区」的 skills/，随工作区切换变化，属会话级内容，放在全局块之后
        var skillBlock = new StringBuilder();
        skills.BuildCatalog(skillBlock);
        if (skillBlock.Length > 0) blocks.Add(new PromptBlock("技能清单", skillBlock.ToString()));

        // 工作区：当前工作区路径 + AGENTS.md / SOUFFLE.md 全文，随会话切换与文件编辑变化，放最后
        blocks.AddRange(BuildWorkspaceBlocks());

        return blocks;
    }

    /// <summary>子代理工具的使用说明：静态块，不随轮次变化，不影响前缀缓存。</summary>
    private static void BuildSubagentBlock(StringBuilder builder)
    {
        builder.AppendLine();
        builder.AppendLine("## 子代理");
        builder.AppendLine();
        builder.AppendLine("使用 `subagent` 启动独立的委派任务，并在它们运行期间继续执行其他有用工作。子代理在独立子会话里后台运行，执行过程不占用你的上下文。");
        builder.AppendLine("在向用户提供最终答案之前，务必收集完成该任务所需的所有子智能体结果。");
    }

    /// <summary>追加消息平台接入说明；没有接入平台时这段不出现。</summary>
    private void BuildPlatformBlock(StringBuilder builder)
    {
        var entries = platforms.Platforms
            .Where(platform => !string.IsNullOrWhiteSpace(platform.Id))
            .GroupBy(platform => platform.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => (
                Id: group.Key,
                Prompt: group.Select(platform => platform.PlatformPrompt)
                    .FirstOrDefault(prompt => !string.IsNullOrWhiteSpace(prompt))))
            // 平台由插件注册，枚举顺序可能变化；固定成按 id 排序，保证这段系统提示词逐字节稳定
            .OrderBy(entry => entry.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (entries.Count == 0) return;

        builder.AppendLine();
        builder.AppendLine("## 消息平台");
        builder.AppendLine();
        builder.AppendLine(PlatformPromptHints.PlatformMessageGuide);
        builder.AppendLine();
        builder.Append("已接入消息平台：").AppendLine(string.Join("、", entries.Select(entry => entry.Id)));

        var prompts = entries.Where(entry => !string.IsNullOrWhiteSpace(entry.Prompt)).ToList();
        if (prompts.Count > 0)
        {
            builder.AppendLine("各平台提示词：");
            foreach (var prompt in prompts)
            {
                // 平台提示词可能是多行：首行跟在列表项后面，其余行续行缩进，避免与全局说明混在一起
                var lines = prompt.Prompt!.Trim().Split('\n');
                builder.Append($"- {prompt.Id}: ").AppendLine(lines[0].TrimEnd('\r'));
                for (var index = 1; index < lines.Length; index++)
                {
                    var line = lines[index].TrimEnd('\r').Trim();
                    if (line.Length > 0) builder.Append("  ").AppendLine(line);
                }
            }
        }
    }

    /// <summary>
    /// 工作区块：路径说明一块，工作区里的每个说明文件各一块。
    /// 分块只为在组装点留下来源（AGENTS.md / SOUFFLE.md），按顺序拼接后与原先的单串逐字节一致。
    /// </summary>
    internal static IReadOnlyList<PromptBlock> BuildWorkspaceBlocks()
    {
        // 按当前会话的逻辑工作目录读取，不依赖进程 cwd：进程 cwd 可能已被另一个会话占用
        var current = WorkspaceContext.Current;
        var header = new StringBuilder();
        header.AppendLine();
        header.AppendLine("## 工作区");
        header.AppendLine();
        header.AppendLine($"当前工作区：'{current}'");

        var blocks = new List<PromptBlock>(3)
        {
            new("工作区", header.ToString()),
        };

        AppendFileBlock(blocks, current, AgentsFileName,
            $"以下是工作区内 {AgentsFileName} 的内容，是本项目的约定与补充说明：");
        AppendFileBlock(blocks, current, SouffleFileName,
            $"以下是工作区内 {SouffleFileName} 的内容，是本项目的长期记忆与补充上下文：");
        return blocks;
    }

    /// <summary>工作区块的单串形式：各段按原顺序原样拼接。</summary>
    internal static void BuildWorkspaceBlock(StringBuilder builder)
    {
        foreach (var block in BuildWorkspaceBlocks()) builder.Append(block.Text);
    }

    /// <summary>
    /// 读取工作区内的单个说明文件并追加成一块；不缓存，每次对话重新读盘，
    /// 文件不存在、内容为空或读取失败时跳过（失败只记日志，不影响本次对话）。
    /// </summary>
    private static void AppendFileBlock(
        List<PromptBlock> blocks, string workspace, string fileName, string description)
    {
        var path = Path.Combine(workspace, fileName);
        try
        {
            if (!File.Exists(path)) return;

            var content = File.ReadAllText(path);
            if (content.Trim().Length == 0) return;

            var builder = new StringBuilder();
            builder.AppendLine();
            builder.AppendLine(description);
            builder.AppendLine();
            builder.AppendLine(content.TrimEnd());
            blocks.Add(new PromptBlock(fileName, builder.ToString()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            Logger.Warning(ex, "read {File} {Path} failed", fileName, path);
        }
    }
}
