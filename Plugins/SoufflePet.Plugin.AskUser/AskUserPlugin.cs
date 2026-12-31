// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Plugins.AskUser;

/// <summary>ask_user 工具的问题参数：模型给出问题正文与预设选项，界面固定再附带一个自由输入项。</summary>
public sealed class AskUserQuestion
{
    [Description("The question text, one sentence")]
    public string Question { get; set; } = string.Empty;

    [Description("Preset options, 2-5 items; each is { text, description }, description optional")]
    public AskUserOption[]? Options { get; set; }
}

/// <summary>ask_user 工具的一个预设选项：文本 + 可选说明。</summary>
public sealed class AskUserOption
{
    [Description("Option text, keep it short; mark a recommended option with \"(recommended)\"")]
    public string Text { get; set; } = string.Empty;

    [Description("Optional explanation, one sentence")]
    public string? Description { get; set; }
}

/// <summary>
/// 提问插件：注册 ask_user 工具，把问题逐题渲染成输入卡上方的插件 UI（composer.panel 插槽），
/// 用户点选预设选项或自由输入，全部答完后把问答结果拼成文本回传给模型。
/// </summary>
public sealed class AskUserPlugin : PluginBase
{
    private const int MaxQuestions = 6;
    private const int MaxOptions = 6;
    private const string CancelAction = "cancel";
    private const string SubmitAction = "submit";
    private const string OptionPrefix = "opt:";
    private const string AnswerField = "answer";

    private sealed record Question(string Text, IReadOnlyList<Option> Options);

    private sealed record Option(string Text, string? Description);

    protected override void OnToolsBuilding(ICollection<AIFunction> tools)
    {
        tools.Add(AIFunctionFactory.Create(
            AskUser,
            new AIFunctionFactoryOptions
            {
                Name = "ask_user",
                Description = "Ask the user questions to fill in missing information: give 2-5 preset options per question; "
                    + "the UI adds an \"Other\" option; returns the answers once the user replies to all of them",
                AdditionalProperties = new Dictionary<string, object?>
                {
                    ["display"] = "提问 · {questions[0].question}",
                },
            }));
    }

    /// <summary>逐题等待用户回答；任一题取消时整体按「用户没有回答」返回。</summary>
    private async Task<string> AskUser(
        [Description("Questions to ask, each with 2-5 preset options")]
        AskUserQuestion[]? questions,
        CancellationToken cancellationToken = default)
    {
        var list = (questions ?? [])
            .Where(question => !string.IsNullOrWhiteSpace(question.Question))
            .Take(MaxQuestions)
            .Select(question => new Question(
                question.Question.Trim(),
                [.. (question.Options ?? [])
                    .Where(option => !string.IsNullOrWhiteSpace(option.Text))
                    .Select(option => new Option(
                        option.Text.Trim(),
                        string.IsNullOrWhiteSpace(option.Description) ? null : option.Description.Trim()))
                    .Take(MaxOptions)]))
            .ToList();

        if (list.Count == 0)
            return "提问失败：questions 不能为空，每个问题都要有 question 内容。";

        var answers = new List<(string Question, string Answer)>(list.Count);
        for (var index = 0; index < list.Count; index++)
        {
            var answer = await AskOneAsync(list[index], index, list.Count, cancellationToken).ConfigureAwait(false);
            if (answer is null) return "用户没有回答提问（已取消）。";
            answers.Add((list[index].Text, answer));
        }

        var builder = new StringBuilder("用户已回答：");
        for (var i = 0; i < answers.Count; i++)
        {
            builder.Append('\n').Append(i + 1).Append(". ").Append(answers[i].Question)
                .Append("\n→ ").Append(answers[i].Answer);
        }

        return builder.ToString();
    }

    private async Task<string?> AskOneAsync(
        Question question,
        int index,
        int total,
        CancellationToken cancellationToken)
    {
        var children = new List<PluginUiNode>
        {
            PluginUi.Text(question.Text, weight: "semibold"),
        };
        for (var i = 0; i < question.Options.Count; i++)
        {
            var option = question.Options[i];
            children.Add(PluginUi.MenuItem($"{OptionPrefix}{i}", option.Text, option.Description));
        }

        children.Add(PluginUi.Textarea(AnswerField, "或者自由输入答案…"));
        children.Add(PluginUi.Row(8,
            PluginUi.Button(CancelAction, "取消"),
            PluginUi.Button(SubmitAction, "提交", "primary")));

        var view = new PluginUiView(
            "需要你的确认",
            total > 1 ? $"{index + 1} / {total}" : null,
            PluginUi.Stack(8, [.. children]),
            Dismissible: true)
        {
            Slot = PluginUiSlots.ComposerPanel,
        };

        while (true)
        {
            var result = await Context.Ui.ShowAsync(view, cancellationToken).ConfigureAwait(false);
            if (result is null || result.ActionId == CancelAction) return null;

            if (result.ActionId.StartsWith(OptionPrefix, StringComparison.Ordinal)
                && int.TryParse(result.ActionId.AsSpan(OptionPrefix.Length), out var optionIndex)
                && optionIndex >= 0 && optionIndex < question.Options.Count)
                return question.Options[optionIndex].Text;

            if (result.ActionId == SubmitAction
                && result.Values.TryGetValue(AnswerField, out var typed)
                && !string.IsNullOrWhiteSpace(typed))
                return typed.Trim();

            // 未填写答案就点「提交」：不当作取消，重新展示同一题等用户作答
        }
    }
}
