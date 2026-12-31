// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Chat;

/// <summary>插件 UI、文件展示/编辑等交互回调。</summary>
public sealed partial class ChatSession
{
    /// <summary>提醒气泡里的单行摘要：折叠换行并截断，完整内容仍放在给模型的提示里。</summary>
    public static string PreviewNotice(string content)
    {
        var singleLine = content.ReplaceLineEndings(" ").Trim();
        return singleLine.Length <= PlatformNoticePreviewLength
            ? singleLine
            : singleLine[..PlatformNoticePreviewLength] + "…";
    }

    // ===== 插件 UI / 展示文件 =====

    /// <summary>
    /// 插件 UI 请求是否归属当前会话：优先看请求携带的会话 id；
    /// 老调用没有带 id 时退回异步上下文里的当前轮次。
    /// </summary>
    private bool TargetsThisSession(string? sessionId) =>
        sessionId is { Length: > 0 }
            ? string.Equals(sessionId, Id, StringComparison.Ordinal)
            : string.Equals(ToolInvocationContext.CurrentSessionId, Id, StringComparison.Ordinal);

    private void OnPluginUiRequested(PluginUiRequest request)
    {
        // 事件是多播：非当前轮次的会话必须安静地忽略，绝不能在这里 Cancel，
        // 否则会先把真正发起请求的会话的 UI 取消掉。
        if (!TargetsThisSession(request.SessionId)) return;
        if (_disposed)
        {
            request.Cancel();
            return;
        }

        lock (_gate)
        {
            if (_phase != SessionPhase.Turn)
            {
                request.Cancel();
                return;
            }

            var message = NewMessage(
                ChatMessageKinds.PluginUi,
                string.Empty,
                pluginUi: new ChatPluginUiState(request.UiId, request.PluginId, request.View));
            var index = _reply is { } reply ? _projection.IndexOf(reply) : -1;
            if (index < 0) index = _projection.Count;
            _projection.Insert(index, message);
            _pluginUiMessages[request.UiId] = message.Id;
        }

        request.Resolved += () => OnPluginUiResolved(request);
        if (request.IsResolved) OnPluginUiResolved(request);
    }

    private void OnPluginUiResolved(PluginUiRequest request)
    {
        lock (_gate)
        {
            if (!_pluginUiMessages.Remove(request.UiId, out var messageId)) return;
            _projection.RemoveById(messageId);
        }
    }

    private void OnFileShown(ChatFileDisplay display)
    {
        var sessionId = string.IsNullOrEmpty(display.SessionId)
            ? ToolInvocationContext.CurrentSessionId
            : display.SessionId;
        if (!string.Equals(sessionId, Id, StringComparison.Ordinal) || _disposed) return;

        try
        {
            long? size = null;
            if (File.Exists(display.FilePath)) size = new FileInfo(display.FilePath).Length;

            var message = NewMessage(
                ChatMessageKinds.Attachment,
                string.Empty,
                attachment: new ChatAttachmentState(NewMessageId("att"), display.FileName,
                    display.FilePath, display.IsImage, null, size));

            lock (_gate)
            {
                var index = _reply is { } reply ? _projection.IndexOf(reply) : -1;
                if (index < 0) index = _projection.Count;
                _projection.Insert(index, message);
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "show local file {Path} failed", display.FilePath);
        }
    }
}
