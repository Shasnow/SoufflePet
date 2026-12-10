// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.ClientModel;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using Serilog;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SoufflePet.Core.Services.Llm;

/// <summary>系统提示词中稳定的说明块：子代理、平台与工作区。</summary>
public sealed partial class LlmChatService
{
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
            foreach (var entry in prompts)
            {
                // 平台提示词可能是多行：首行跟在列表项后面，其余行续行缩进，避免与全局说明混在一起
                var lines = entry.Prompt!.Trim().Split('\n');
                builder.Append($"- {entry.Id}: ").AppendLine(lines[0].TrimEnd('\r'));
                for (var index = 1; index < lines.Length; index++)
                {
                    var line = lines[index].TrimEnd('\r').Trim();
                    if (line.Length > 0) builder.Append("  ").AppendLine(line);
                }
            }
        }
    }

    /// <summary>
    /// 把工作目录下 AGENTS.md 与 SOUFFLE.md 的完整内容包成系统提示块追加到 builder；不缓存，每次对话重新读盘，
    /// 文件不存在、内容为空或读取失败时跳过（失败只记日志，不影响本次对话）。
    /// </summary>
    internal static void BuildWorkspaceBlock(StringBuilder builder)
    {
        // 按当前会话的逻辑工作目录读取，不依赖进程 cwd：进程 cwd 可能已被另一个会话占用
        var current = WorkspaceContext.Current;
        builder.AppendLine();
        builder.AppendLine("## 工作区");
        builder.AppendLine();
        builder.AppendLine($"当前工作区：'{current}'");

        AppendWorkspaceFile(builder, current, AgentsFileName,
            $"以下是工作区内 {AgentsFileName} 的内容，是本项目的约定与补充说明：");
        AppendWorkspaceFile(builder, current, SouffleFileName,
            $"以下是工作区内 {SouffleFileName} 的内容，是本项目的长期记忆与补充上下文：");
    }

    /// <summary>读取工作区内的单个说明文件并追加；不存在、为空或读取失败时不输出任何内容。</summary>
    private static void AppendWorkspaceFile(
        StringBuilder builder, string workspace, string fileName, string description)
    {
        var path = Path.Combine(workspace, fileName);
        try
        {
            if (!File.Exists(path)) return;

            var content = File.ReadAllText(path);
            if (content.Trim().Length == 0) return;

            builder.AppendLine();
            builder.AppendLine(description);
            builder.AppendLine();
            builder.AppendLine(content.TrimEnd());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            Logger.Warning(ex, "read {File} {Path} failed", fileName, path);
        }
    }

    /// <summary>截断过长的展示文本。</summary>
    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
