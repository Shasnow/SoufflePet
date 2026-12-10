// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SoufflePet.Core.Services.Memory;

/// <summary>档案记忆的写入、删除与系统提示词块构建。</summary>
public sealed partial class ChatMemory
{
    /// <summary>写入/覆盖一条档案；value 为空等同于删除。</summary>
    public string Remember(string key, string value)
    {
        if (!Enabled) return "长期记忆已在设置里关闭，这条没有保存。";

        key = key.Trim();
        value = value.Trim();
        if (key.Length == 0) return "记忆的键不能为空。";
        if (key.Length > 30) key = key[..30];
        if (value.Length == 0) return Forget(key);

        lock (_gate)
        {
            var existing = _profile.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Value = value;
                existing.UpdatedAt = DateTimeOffset.Now;
            }
            else
            {
                _profile.Add(new MemoryEntry { Key = key, Value = value, UpdatedAt = DateTimeOffset.Now });
                if (_profile.Count > MaxProfileEntries)
                {
                    _profile = _profile
                        .OrderByDescending(e => e.UpdatedAt)
                        .Take(MaxProfileEntries)
                        .ToList();
                }
            }

            SaveProfile(merge: true);
        }

        return $"已记住：{key} = {value}";
    }

    /// <summary>删除一条档案；不存在时如实返回。</summary>
    public string Forget(string key)
    {
        if (!Enabled) return "长期记忆已在设置里关闭。";

        key = key.Trim();
        if (key.Length == 0) return "记忆的键不能为空。";

        lock (_gate)
        {
            var removed = _profile.RemoveAll(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return $"没有找到记忆：{key}";
            SaveProfile(merge: false);
        }

        return $"已删除记忆：{key}";
    }

    /// <summary>把「记忆系统」块追加到系统提示词：长期记忆档案与 remember/forget 使用说明。
    /// 内容只在 remember / forget 后变化，属于半静态内容，放在系统提示词里不会随每轮提问抖动，能保住前缀缓存。
    /// 关闭记忆时整块不追加；档案只影响长期记忆部分，使用说明照常注入。
    /// </summary>
    public void BuildMemoryBlock(StringBuilder builder)
    {
        if (!Enabled) return;

        List<string> profileLines;
        lock (_gate)
        {
            profileLines =
            [
                .. _profile
                    .OrderByDescending(e => e.UpdatedAt)
                    .Select(e => $"- {e.Key}：{e.Value}")
            ];
        }

        if (profileLines.Count == 0) return;

        builder.AppendLine();
        builder.AppendLine("## 记忆系统");
        builder.AppendLine();
        builder.AppendLine("使用`remember/forget`命令来`记住/遗忘`记忆，记忆跨会话共享，当记忆与具体项目有关时，优先考虑更新项目下的`SOUFFLE.md`文件，而不是长期记忆档案。以下是之前对话里记忆的信息，回答时可以自然使用，不要生硬复述。");
        builder.AppendLine();
        builder.AppendLine("### 长期记忆");
        builder.AppendLine();
        foreach (var line in profileLines) builder.AppendLine(line);
    }
}
