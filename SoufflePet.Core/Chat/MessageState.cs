// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Chat;

/// <summary>界面气泡的可变内部状态；对外只经 <see cref="ToState" /> 投影为不可变 DTO。</summary>
internal sealed class MessageState
{
    public required string Id { get; init; }

    public required string Kind { get; set; }

    public required string Text { get; set; }

    public DateTimeOffset Time { get; init; }

    public bool? Expanded { get; set; }

    public bool? Pending { get; set; }

    public bool? ReasoningDone { get; set; }

    public ChatToolState? Tool { get; set; }

    public ChatUsageState? Usage { get; set; }

    public ChatAttachmentState? Attachment { get; set; }

    public ChatPluginUiState? PluginUi { get; set; }

    /// <summary>展示文本背后的原始内容；界面据此提供「查看原文」。</summary>
    public string? RawText { get; set; }

    public void Apply(ChatMessagePatch patch)
    {
        if (patch.Kind is not null) Kind = patch.Kind;
        if (patch.Text is not null) Text = patch.Text;
        if (patch.Expanded is { } expanded) Expanded = expanded;
        if (patch.Pending is { } pending) Pending = pending;
        if (patch.ReasoningDone is { } reasoningDone) ReasoningDone = reasoningDone;
        if (patch.Tool is not null) Tool = patch.Tool;
        if (patch.Usage is not null) Usage = patch.Usage;
        if (patch.Attachment is not null) Attachment = patch.Attachment;
    }

    public ChatMessageState ToState() => new(
        Id,
        Kind,
        Text,
        Time,
        Expanded,
        Pending,
        ReasoningDone,
        Tool,
        Usage,
        Attachment,
        PluginUi,
        RawText);
}
