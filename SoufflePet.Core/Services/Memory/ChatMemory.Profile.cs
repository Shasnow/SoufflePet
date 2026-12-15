// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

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
        builder.AppendLine("使用`remember/forget`命令来`记住/遗忘`记忆，记忆跨会话共享，当记忆与具体项目或定时任务有关时，优先考虑更新项目下的`SOUFFLE.md`文件或定时任务内容，而不是长期记忆档案。以下是之前对话里记忆的信息，回答时可以自然使用，不要生硬复述。");
        builder.AppendLine();
        builder.AppendLine("### 长期记忆");
        builder.AppendLine();
        foreach (var line in profileLines) builder.AppendLine(line);
        builder.AppendLine();
        builder.AppendLine("### 隐私与记忆使用规则");
        builder.AppendLine();
        builder.AppendLine(
        """
        底线
        1. 记忆属于被记录的人，不属于提问的人。
        2. 默认不披露；只有「当事人 + 明确授权 + 必要范围」同时满足才披露。
        3. 只给回答问题所需的最小信息，不延伸、不总结、不评价。

        信息分级
        - **公开级**：在当前这个群里当众说过、且与提问直接相关的事实。可以确认，只复述原意，不补充细节、不加评价。
        - **受限级**：私下对我说的话、人物档案里的观察与关系判断、他人的情绪状态、别人转述的第三方信息。一律不披露。
        - **禁止级**：联系方式、住址位置、财务、健康、身份信息、亲密关系、性相关内容、对他人的负面评价、任何人的聊天原文。任何场合、对任何人都不得披露。

        判断流程（涉及他人时逐条走）
        1. 这条信息属于谁？是提问者本人吗？不是，继续。
        2. 它在**当前群**公开出现过吗？没有，拒绝。
        3. 提问者说得出具体用途吗？说不出，或用途与信息明显不匹配，拒绝或只给公开级。
        4. 只取最小的一条回答，不复述上下文，不顺手补充其他记忆。

        回答前问一句：**这句话如果被当事人看到，她会不会不舒服？** 会，就换一种说法或不说。
        """);
    }
}
