// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text;
using System.Text.Json;
using Serilog;

namespace SoufflePet.Core.Services.Memory;

/// <summary>
/// 跨会话共享的长期记忆档案（<c>memory.json</c>）：模型用 remember/forget 写入的事实，
/// 以及设置页对档案的增删改。会话的对话记录与上下文策略不在这里（见 Conversation 模块）。
/// </summary>
public sealed class MemoryProfile
{
    /// <summary>档案条数上限，超出丢弃最久未更新的。</summary>
    private const int MaxProfileEntries = 30;

    private static readonly ILogger Logger = Log.ForContext<MemoryProfile>();

    private readonly Lock _gate = new();
    private readonly SouffleSettings _settings;
    private readonly string _profilePath;
    private List<MemoryEntry> _profile = [];

    /// <summary>默认档案：<c>~/.souffle/memory.json</c>（受 <c>SOUFFLEPET_DATA_DIR</c> 重定向）。</summary>
    public MemoryProfile(SouffleSettings settings)
        : this(settings, SoufflePaths.MemoryFile)
    {
    }

    /// <summary>测试用：档案指向指定文件，避免污染用户数据。</summary>
    internal MemoryProfile(SouffleSettings settings, string profilePath)
    {
        _settings = settings;
        _profilePath = profilePath;
        LoadProfile();
    }

    /// <summary>记忆总开关（设置里可关掉注入，已落盘的内容保留）。</summary>
    private bool Enabled => _settings.ChatMemoryEnabled;

    /// <summary>长期记忆文件位置（~/.souffle/memory.json），供设置页展示。</summary>
    public string ProfilePath => _profilePath;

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
                TrimProfile();
            }

            SaveProfile(merge: true);
        }

        return $"已记住：{key} = {value}";
    }

    /// <summary>删除一条档案；不存在时如实返回。</summary>
    public string Forget(string key)
    {
        if (!Enabled) return "长期记忆已在设置里关闭，这条没有保存。";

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

    /// <summary>
    /// 把「记忆系统」块追加到系统提示词：长期记忆档案与 remember/forget 使用说明。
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

        builder.AppendLine();
        builder.AppendLine("## 记忆系统");
        builder.AppendLine();
        builder.AppendLine("使用`remember/forget`命令来`记住/遗忘`记忆，记忆跨会话共享，当记忆与具体项目或定时任务有关时，优先考虑更新项目下的`SOUFFLE.md`文件或定时任务内容，而不是长期记忆档案。记忆里的信息回答时可以自然使用，不要生硬复述。");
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
        if (profileLines.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("### 长期记忆");
            builder.AppendLine();
            foreach (var line in profileLines) builder.AppendLine(line);
        }
    }

    /// <summary>读取长期记忆条目（按更新时间倒序）。先刷新磁盘，保证多会话写入后设置页看到最新内容。</summary>
    public IReadOnlyList<MemoryEntry> ProfileEntries()
    {
        lock (_gate)
        {
            ReloadProfileFromDisk();
            return [.. _profile.OrderByDescending(e => e.UpdatedAt).Select(CloneEntry)];
        }
    }

    /// <summary>
    /// 设置页写入一条记忆：按 key 覆盖。<paramref name="previousKey" /> 用于改名——
    /// 与原键不同时会先删掉旧条目。设置页显式编辑不受「长期记忆已关闭」限制。
    /// </summary>
    public MemoryEntry UpsertProfileEntry(string key, string value, string? previousKey = null)
    {
        key = key.Trim();
        value = value.Trim();
        var renamedFrom = previousKey?.Trim() ?? string.Empty;
        if (key.Length == 0) throw new ArgumentException("记忆的键不能为空。", nameof(key));
        if (value.Length == 0) throw new ArgumentException("记忆的内容不能为空。", nameof(value));
        if (key.Length > 30) key = key[..30];
        const int maxValueLen = 500;
        if (value.Length > maxValueLen) value = value[..maxValueLen];

        lock (_gate)
        {
            ReloadProfileFromDisk();
            var renamed = renamedFrom.Length > 0
                          && !string.Equals(renamedFrom, key, StringComparison.OrdinalIgnoreCase);
            if (renamed)
                _profile.RemoveAll(e => string.Equals(e.Key, renamedFrom, StringComparison.OrdinalIgnoreCase));

            var entry = _profile.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                entry = new MemoryEntry { Key = key };
                _profile.Add(entry);
            }

            entry.Value = value;
            entry.UpdatedAt = DateTimeOffset.Now;
            SaveProfile(merge: true, excludeKeys: renamed ? [renamedFrom] : null);
            return CloneEntry(entry);
        }
    }

    /// <summary>删除一条长期记忆；不存在时返回 false（删除是幂等的，不算错误）。</summary>
    public bool DeleteProfileEntry(string key)
    {
        key = key.Trim();
        if (key.Length == 0) return false;

        lock (_gate)
        {
            ReloadProfileFromDisk();
            if (_profile.RemoveAll(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase)) == 0)
                return false;
            SaveProfile(merge: false);
            return true;
        }
    }

    /// <summary>清空全部长期记忆。</summary>
    public void ClearProfile()
    {
        lock (_gate)
        {
            _profile = [];
            SaveProfile(merge: false);
        }
    }

    private void ReloadProfileFromDisk()
    {
        _profile = [];
        LoadProfile();
    }

    private void TrimProfile()
    {
        if (_profile.Count <= MaxProfileEntries) return;
        _profile = _profile
            .OrderByDescending(e => e.UpdatedAt)
            .Take(MaxProfileEntries)
            .ToList();
    }

    private static MemoryEntry CloneEntry(MemoryEntry entry) => new()
    {
        Key = entry.Key,
        Value = entry.Value,
        UpdatedAt = entry.UpdatedAt,
    };

    private void LoadProfile()
    {
        try
        {
            if (!File.Exists(_profilePath)) return;

            var entries = JsonSerializer.Deserialize<List<MemoryEntry>>(
                File.ReadAllText(_profilePath), SouffleJson.DocumentPascal);
            if (entries is null) return;

            _profile =
            [
                .. entries
                    .Where(e => !string.IsNullOrWhiteSpace(e.Key))
                    .OrderByDescending(e => e.UpdatedAt)
                    .Take(MaxProfileEntries)
            ];
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "load profile failed");
        }
    }

    /// <summary>
    /// 落盘用户档案。多会话共享同一个 memory.json 时，<paramref name="merge" /> 先把磁盘上
    /// 其他会话刚写入的条目合并进来（同键以本实例为准），避免后写的会话覆盖先写的记忆；
    /// <paramref name="excludeKeys" /> 里的键（如改名前的旧键）不参与合并；
    /// 删除走 merge: false，确保删除结果就是最终结果。
    /// </summary>
    private void SaveProfile(bool merge, IReadOnlyCollection<string>? excludeKeys = null)
    {
        try
        {
            if (merge && File.Exists(_profilePath))
            {
                var onDisk = JsonSerializer.Deserialize<List<MemoryEntry>>(
                    File.ReadAllText(_profilePath), SouffleJson.DocumentPascal);
                if (onDisk is { Count: > 0 })
                {
                    var keys = _profile.Select(e => e.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var excluded = excludeKeys is { Count: > 0 }
                        ? excludeKeys.ToHashSet(StringComparer.OrdinalIgnoreCase)
                        : null;
                    _profile.AddRange(onDisk.Where(e =>
                        !string.IsNullOrWhiteSpace(e.Key)
                        && !keys.Contains(e.Key)
                        && (excluded is null || !excluded.Contains(e.Key))));
                    TrimProfile();
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_profilePath)!);
            File.WriteAllText(_profilePath, JsonSerializer.Serialize(_profile, SouffleJson.DocumentPascal));
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "save profile failed");
        }
    }
}
