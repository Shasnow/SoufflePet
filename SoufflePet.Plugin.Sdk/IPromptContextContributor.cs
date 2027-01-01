// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Plugin.Sdk;

/// <summary>
/// 本轮用户消息的补充说明：宿主在组装发给模型的用户消息时，按会话向插件收集文本，
/// 追加在用户消息末尾的 &lt;system_reminder&gt; 块中。与系统提示词分开，不改变系统提示词前缀。
/// </summary>
public interface IPromptContextContributor
{
    /// <summary>
    /// 返回本轮要附在用户消息末尾的说明；返回 null 或空白表示不贡献。
    /// 实现应只按需要返回内容（例如计划模式开启时），避免普通对话的消息文本发生变化。
    /// </summary>
    string? BuildUserMessageReminder(string sessionId);
}
