// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Threading.Tasks;
using SoufflePet.Plugin.Sdk;

namespace SoufflePet.Plugins.NapCat.Contracts;

/// <summary>发送契约：门面只依赖这里，不感知分段、引用与 @ 的实现细节。</summary>
internal interface INapCatSender
{
    /// <summary>向指定会话发送文本。</summary>
    Task SendMessageAsync((string Kind, long Id) conversation, string message);

    /// <summary>向指定会话发送命令回执：不进会话历史、不分段、不记录自身消息。</summary>
    Task SendCommandReplyAsync((string Kind, long Id) conversation, string message);

    /// <summary>向指定会话发送图片或文件。</summary>
    Task SendAttachmentAsync((string Kind, long Id) conversation, PlatformAttachment attachment);
}
