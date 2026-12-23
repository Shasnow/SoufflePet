// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Chat;

/// <summary>
/// 界面气泡列表的唯一变更入口：增/插/删/文本/补丁与对应 ChatOp 在这里成对发生，
/// 调用方不再各自计算 beforeId 或手写 Emit。调用方须按 ChatSession 的既有约定持锁/串行调用。
/// </summary>
internal sealed class MessageProjection(Action<ChatOp> emit)
{
    private readonly List<MessageState> _messages = [];

    /// <summary>只读视图（用于快照、摘要、分页查找）。</summary>
    public IReadOnlyList<MessageState> Messages => _messages;

    public int Count => _messages.Count;

    public MessageState? First => _messages.Count > 0 ? _messages[0] : null;

    public MessageState? Last => _messages.Count > 0 ? _messages[^1] : null;

    /// <summary>载入首屏历史（批量替换，不发 ChatOp）。</summary>
    public void Load(IEnumerable<MessageState> messages)
    {
        _messages.Clear();
        _messages.AddRange(messages);
    }

    /// <summary>在头部插入更早一页（不发 ChatOp）。</summary>
    public void Prepend(IEnumerable<MessageState> messages) => _messages.InsertRange(0, messages);

    /// <summary>整体清空（回滚重建时配合 session:reset 使用，不发 ChatOp）。</summary>
    public void Clear() => _messages.Clear();

    public int IndexOf(MessageState message) => _messages.IndexOf(message);

    public MessageState? FindById(string id) =>
        _messages.FirstOrDefault(message => string.Equals(message.Id, id, StringComparison.Ordinal));

    /// <summary>在末尾追加气泡并发出 msg:add。</summary>
    public void Add(MessageState message)
    {
        _messages.Add(message);
        emit(new ChatOpMessageAdd(message.ToState()));
    }

    /// <summary>在指定下标插入并发出 msg:insert（BeforeId 是插入后位于其后的那条消息的 id，前端会插入到它之前）。</summary>
    public void Insert(int index, MessageState message)
    {
        index = Math.Clamp(index, 0, _messages.Count);
        _messages.Insert(index, message);
        var beforeId = index + 1 < _messages.Count ? _messages[index + 1].Id : null;
        emit(new ChatOpMessageInsert(index, message.ToState(), beforeId));
    }

    public bool Remove(MessageState message)
    {
        if (!_messages.Remove(message)) return false;
        emit(new ChatOpMessageRemove(message.Id));
        return true;
    }

    public bool RemoveById(string id)
    {
        var index = _messages.FindIndex(message => string.Equals(message.Id, id, StringComparison.Ordinal));
        if (index < 0) return false;
        var message = _messages[index];
        _messages.RemoveAt(index);
        emit(new ChatOpMessageRemove(message.Id));
        return true;
    }

    public void SetText(MessageState message, string text)
    {
        message.Text = text;
        emit(new ChatOpMessageText(message.Id, "set", text));
    }

    public void AppendText(MessageState message, string delta)
    {
        message.Text += delta;
        emit(new ChatOpMessageText(message.Id, "append", delta));
    }

    public void Patch(MessageState message, ChatMessagePatch patch)
    {
        message.Apply(patch);
        emit(new ChatOpMessagePatchOp(message.Id, patch));
    }
}
