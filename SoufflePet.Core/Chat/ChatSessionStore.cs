// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;
using Serilog;

namespace SoufflePet.Core.Chat;

/// <summary>
/// 会话存储：<c>~/.souffle/sessions/</c> 下按工作区分组的会话目录
/// （<c>&lt;工作区&gt;/&lt;id&gt;/</c>），每个会话目录里的 <c>meta.json</c> 是会话记录的唯一事实源，
/// 列表、父会话关系与时间全部直接扫描各会话元数据得到，不再维护全局索引文件。
/// 目录缺失元数据时按 <c>conversation.jsonl</c> 与 <c>workspace.txt</c> 现场还原（只读，不写盘）。
/// </summary>
public sealed class ChatSessionStore
{
    private static readonly ILogger Logger = Log.ForContext<ChatSessionStore>();

    /// <summary>会话元数据文件名（会话目录内）。</summary>
    public const string MetaFileName = "meta.json";

    private const string LegacyIndexFileName = "index.json";
    private const string StateFileName = "state.json";
    private const string ConversationFileName = "conversation.jsonl";
    private const string GroupMarkerFileName = "workspace.txt";
    private const string DeletedDirectoryName = ".deleted";
    private const string DefaultGroupName = "_default";
    private const string DefaultTitle = "新会话";
    private const int TitleLength = 30;

    /// <summary>元数据写盘串行化：同一进程内并发表述同一会话时只留最后一次写入。</summary>
    private readonly Lock _writeGate = new();

    /// <summary>默认存储：用户目录 <c>~/.souffle/sessions</c>（按工作区分组）。</summary>
    public static ChatSessionStore CreateDefault() => new(
        SoufflePaths.Sessions,
        SoufflePaths.MemoryFile);

    /// <param name="root">会话存储根目录（按工作区分组的会话目录、回收站都在其下）。</param>
    /// <param name="profilePath">全局用户档案；会话之间共享。</param>
    public ChatSessionStore(string root, string? profilePath = null)
    {
        Root = Path.GetFullPath(root);
        ProfilePath = profilePath ?? Path.Combine(Root, "memory.json");
    }

    /// <summary>会话存储根目录。</summary>
    public string Root { get; }

    public string ProfilePath { get; }

    /// <summary>回收站目录（会话删除后移入这里）。</summary>
    public string TrashDirectory => Path.Combine(Root, DeletedDirectoryName);

    /// <summary>工作区分组目录名：可读前缀 + 路径哈希，避免同名目录冲突。</summary>
    public static string WorkspaceGroupName(string? workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath)) return DefaultGroupName;

        string full;
        try
        {
            full = Path.GetFullPath(workspacePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            full = workspacePath;
        }

        full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var leaf = Path.GetFileName(full);
        if (string.IsNullOrEmpty(leaf)) leaf = full.Replace(':', '_');

        var safe = new string(leaf.Select(ch =>
            char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray()).Trim('_');
        if (safe.Length == 0) safe = "workspace";
        if (safe.Length > 40) safe = safe[..40];

        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(full.ToLowerInvariant())))[..8].ToLowerInvariant();
        return $"{safe}-{hash}";
    }

    /// <summary>某个工作区对应的分组目录。</summary>
    public string GroupDirectory(string? workspacePath) =>
        Path.Combine(Root, WorkspaceGroupName(workspacePath));

    public string SessionDirectory(string id, string? workspacePath = null) =>
        Path.Combine(GroupDirectory(workspacePath), id);

    /// <summary>
    /// 打开会话时解析它的落盘目录：已落盘的目录跟着会话 id 走（即使工作区后来被移除或归空），
    /// 不会因为工作区变化而指向另一个空目录；目录还不存在时按当前工作区新建。
    /// </summary>
    public string ResolveSessionDirectory(string id, string? workspacePath) =>
        FindSessionDirectory(id) ?? SessionDirectory(id, workspacePath);

    public string ConversationPath(string id, string? workspacePath = null) =>
        Path.Combine(SessionDirectory(id, workspacePath), ConversationFileName);

    /// <summary>会话元数据文件路径（会话目录内的 <c>meta.json</c>）。</summary>
    public string MetaPath(string id, string? workspacePath = null) =>
        Path.Combine(SessionDirectory(id, workspacePath), MetaFileName);

    public static string NewSessionId() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// 扫描全部会话目录并还原会话记录：<c>meta.json</c> 优先，缺失时按对话记录现场重建。
    /// 只读，不创建目录也不写任何文件；父子链在这里归一化（父会话不存在或成环时按普通会话处理），
    /// 避免再次出现永远隐藏、界面点不进去的孤儿会话。
    /// </summary>
    public IReadOnlyList<SessionRecord> LoadSessions()
    {
        var records = new List<SessionRecord>();
        if (!Directory.Exists(Root)) return records;

        var legacyIndex = ReadLegacyIndex();
        var candidates = new List<(SessionRecord Record, string Directory)>();
        foreach (var group in Directory.EnumerateDirectories(Root))
        {
            if (string.Equals(Path.GetFileName(group), DeletedDirectoryName, StringComparison.Ordinal)) continue;

            var workspace = ReadGroupMarker(group);
            foreach (var directory in Directory.EnumerateDirectories(group))
            {
                var id = Path.GetFileName(directory);
                if (!IsSafeId(id)) continue;

                var meta = ReadMeta(directory);
                if (meta is not null)
                {
                    // 目录名是身份：元数据里的 id 只作容错参考；工作区以元数据为准（含被移除工作区后的 null）
                    candidates.Add((meta with { Id = id }, directory));
                    continue;
                }

                // 没有 meta.json：旧版 index.json 里的记录信息最全（自定义标题、任务归属、父子关系），优先用它
                var rebuilt = legacyIndex.TryGetValue(id, out var legacy)
                    ? legacy with { Id = id, WorkspacePath = legacy.WorkspacePath ?? workspace }
                    : RebuildRecord(directory, id, workspace);
                rebuilt = rebuilt with { ParentSessionId = rebuilt.ParentSessionId ?? ReadLegacyParent(directory) };
                candidates.Add((rebuilt, directory));
            }
        }

        // 同一 id 可能残留在多个分组目录里（历史遗留或手工拷贝）：去重时优先保留带 meta.json、较新的那份，
        // 避免后续父子链计算在重复 key 上抛异常，也让界面只看到一条记录
        foreach (var group in candidates.GroupBy(item => item.Record.Id, StringComparer.Ordinal))
        {
            records.Add(group
                .OrderByDescending(item => File.Exists(Path.Combine(item.Directory, MetaFileName)))
                .ThenByDescending(item => item.Record.UpdatedAt)
                .First()
                .Record);
        }

        NormalizeParents(records);
        return records;
    }

    /// <summary>读取旧版 <c>index.json</c>（只在会话目录缺 meta.json 时作为兜底信息）；没有或损坏时返回空表。</summary>
    private Dictionary<string, SessionRecord> ReadLegacyIndex()
    {
        var result = new Dictionary<string, SessionRecord>(StringComparer.Ordinal);
        var path = Path.Combine(Root, LegacyIndexFileName);
        if (!File.Exists(path)) return result;

        try
        {
            var index = JsonSerializer.Deserialize<LegacyIndex>(File.ReadAllText(path), SouffleJson.StoreCamelCase);
            if (index?.Sessions is null) return result;
            foreach (var record in index.Sessions)
            {
                if (IsSafeId(record.Id)) result.TryAdd(record.Id, record);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "legacy session index corrupted path={Path}", path);
        }

        return result;
    }

    /// <summary>读旧版 <c>state.json</c> 里的 <c>parentSessionId</c>（现已改存 meta.json，仅用于还原旧子会话）。</summary>
    private static string? ReadLegacyParent(string directory)
    {
        var path = Path.Combine(directory, StateFileName);
        if (!File.Exists(path)) return null;
        try
        {
            var state = JsonSerializer.Deserialize<LegacyState>(File.ReadAllText(path), SouffleJson.StoreCamelCase);
            return string.IsNullOrWhiteSpace(state?.ParentSessionId) ? null : state.ParentSessionId;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>读取单个会话目录里的元数据；文件缺失或损坏时返回 null。</summary>
    private static SessionRecord? ReadMeta(string directory)
    {
        var path = Path.Combine(directory, MetaFileName);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<SessionRecord>(File.ReadAllText(path), SouffleJson.StoreCamelCase);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "session meta corrupted path={Path}", path);
            return null;
        }
    }

    /// <summary>
    /// 写入一个会话的元数据（原子替换）：只触碰这个会话自己的 <c>meta.json</c>，
    /// 不影响其他会话，也因此没有全量重写索引的写放大。
    /// </summary>
    public void SaveMeta(SessionRecord record)
    {
        if (!IsSafeId(record.Id)) return;

        lock (_writeGate)
        {
            try
            {
                // 已落盘的会话始终写回它自己的目录（工作区被移除后也不会写到另一个分组造成两个同名目录）
                var directory = ResolveSessionDirectory(record.Id, record.WorkspacePath);
                Directory.CreateDirectory(directory);
                // 分组标记按实际所在分组写：分组可能因会话是新建的（目录先由 TranscriptStore 建好）而不存在
                var group = Path.GetDirectoryName(directory);
                if (group is { Length: > 0 }) WriteGroupMarkerForGroup(group, record.WorkspacePath);

                SouffleFileIo.WriteAtomic(
                    Path.Combine(directory, MetaFileName),
                    JsonSerializer.Serialize(record, SouffleJson.StoreCamelCase));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warning(ex, "save session meta failed id={Id}", record.Id);
            }
        }
    }

    /// <summary>
    /// 父子链归一化：父会话不在集合里、指向自身或父子成环的节点一律按普通会话处理。
    /// 只修正内存里的记录，不回写元数据（读取路径不产生副作用）。
    /// </summary>
    private static void NormalizeParents(List<SessionRecord> records)
    {
        var byId = records.GroupBy(record => record.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        for (var i = 0; i < records.Count; i++)
        {
            var parent = records[i].ParentSessionId;
            if (string.IsNullOrEmpty(parent)) continue;
            if (string.Equals(parent, records[i].Id, StringComparison.Ordinal) || !byId.ContainsKey(parent))
                records[i] = records[i] with { ParentSessionId = null };
        }

        // 用容忍重复的字典查父链：即使调用方传入尚未去重的记录也不会抛异常
        byId = records.GroupBy(record => record.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        for (var i = 0; i < records.Count; i++)
        {
            var current = records[i].ParentSessionId;
            var seen = new HashSet<string>(StringComparer.Ordinal) { records[i].Id };
            while (current is { Length: > 0 })
            {
                if (!seen.Add(current))
                {
                    records[i] = records[i] with { ParentSessionId = null };
                    break;
                }

                current = byId.TryGetValue(current, out var target) ? target.ParentSessionId : null;
            }
        }
    }

    /// <summary>
    /// 缺少 <c>meta.json</c> 时从会话目录现场重建记录：标题取对话首条用户消息，
    /// 时间取目录创建时间与对话最后写入时间，工作区来自分组目录的 <c>workspace.txt</c>。
    /// </summary>
    private static SessionRecord RebuildRecord(string directory, string id, string? workspacePath)
    {
        var conversation = Path.Combine(directory, ConversationFileName);
        var lines = TryReadLines(conversation);
        var firstUser = lines.FirstOrDefault(line => IsUser(line.Role) && line.Text.Length > 0);
        var lastUser = lines.LastOrDefault(line => IsUser(line.Role) && line.Text.Length > 0);
        var model = lines.LastOrDefault(line => line.Model is { Length: > 0 })?.Model;

        DateTimeOffset created;
        DateTimeOffset updated;
        try
        {
            created = new DirectoryInfo(directory).CreationTimeUtc;
            updated = File.Exists(conversation) ? File.GetLastWriteTimeUtc(conversation) : created;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            created = updated = DateTimeOffset.Now;
        }

        // 首条消息恰好是后台收件箱标题时回落默认标题，避免重建出的普通会话被平台消息误认领
        var title = MakeTitle(firstUser?.Text);
        if (title is null || DedicatedSessionTitles.IsReserved(title)) title = DefaultTitle;
        return new SessionRecord(
            id,
            title,
            workspacePath,
            created,
            updated,
            lines.Count,
            lastUser?.Text,
            model);
    }

    /// <summary>确保工作区分组目录与标记存在，并在里面记下工作区全路径（重建记录时用来还原分组）。</summary>
    private void WriteGroupMarker(string? workspacePath) =>
        WriteGroupMarkerForGroup(GroupDirectory(workspacePath), workspacePath);

    private static void WriteGroupMarkerForGroup(string group, string? workspacePath)
    {
        try
        {
            Directory.CreateDirectory(group);
            var marker = Path.Combine(group, GroupMarkerFileName);
            if (File.Exists(marker)) return;
            File.WriteAllText(marker, string.IsNullOrWhiteSpace(workspacePath)
                ? string.Empty
                : Path.GetFullPath(workspacePath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "write workspace marker failed path={Path}", workspacePath);
        }
    }

    /// <summary>确保工作区分组目录与标记存在（会话内容由 TranscriptStore 按需写入）。</summary>
    public void EnsureGroup(string? workspacePath) => WriteGroupMarker(workspacePath);

    private static string? ReadGroupMarker(string group)
    {
        try
        {
            var marker = Path.Combine(group, GroupMarkerFileName);
            if (!File.Exists(marker)) return null;
            var text = File.ReadAllText(marker).Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 生成一条会话记录但不在磁盘上创建任何东西（草稿会话：首条消息发出时才写元数据）。
    /// </summary>
    public SessionRecord NewDraftRecord(string? workspacePath)
    {
        var now = DateTimeOffset.Now;
        return new SessionRecord(NewSessionId(), DefaultTitle, workspacePath, now, now, 0, null, null);
    }

    /// <summary>
    /// 删除草稿会话的残留目录：草稿从未写入过元数据/对话，直接删目录，不进回收站。
    /// 目录不存在时静默返回。
    /// </summary>
    public void DeleteDraft(string id, string? workspacePath = null)
    {
        if (!IsSafeId(id)) return;
        try
        {
            var directory = SessionDirectory(id, workspacePath);
            if (!Directory.Exists(directory)) directory = FindSessionDirectory(id);
            if (directory is not null && Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "delete draft directory failed id={Id}", id);
        }
    }

    /// <summary>删除会话：目录（含 meta.json 与对话记录）移入 &lt;root&gt;/.deleted/&lt;id&gt;-&lt;时间戳&gt;，可人工恢复。</summary>
    public bool Delete(SessionRecord record)
    {
        if (!IsSafeId(record.Id)) return false;

        var source = SessionDirectory(record.Id, record.WorkspacePath);
        if (!Directory.Exists(source)) source = FindSessionDirectory(record.Id);
        if (source is null || !Directory.Exists(source)) return false;

        try
        {
            Directory.CreateDirectory(TrashDirectory);
            var target = Path.Combine(TrashDirectory, $"{record.Id}-{DateTime.Now:yyyyMMddHHmmssfff}");
            for (var suffix = 2; Directory.Exists(target); suffix++)
                target = Path.Combine(TrashDirectory, $"{record.Id}-{DateTime.Now:yyyyMMddHHmmssfff}-{suffix}");

            Directory.Move(source, target);
            Logger.Information("session moved to recycle bin id={Id} target={Target}", record.Id, target);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "delete session failed id={Id}", record.Id);
            return false;
        }
    }

    /// <summary>在所有工作区分组里找某个会话的目录。</summary>
    private string? FindSessionDirectory(string id)
    {
        if (!Directory.Exists(Root)) return null;
        foreach (var group in Directory.EnumerateDirectories(Root))
        {
            if (string.Equals(Path.GetFileName(group), DeletedDirectoryName, StringComparison.Ordinal)) continue;
            var candidate = Path.Combine(group, id);
            if (Directory.Exists(candidate)) return candidate;
        }

        return null;
    }

    private static List<ConversationLine> TryReadLines(string path)
    {
        var result = new List<ConversationLine>();
        if (!File.Exists(path)) return result;

        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    if (JsonSerializer.Deserialize<ConversationLine>(line) is { Text.Length: > 0 } turn)
                        result.Add(turn);
                }
                catch (JsonException)
                {
                    // 跳过损坏行，不影响其余记录
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "read conversation failed path={Path}", path);
        }

        return result;
    }

    private static bool IsUser(string? role) =>
        string.Equals(role, TranscriptRoles.User, StringComparison.OrdinalIgnoreCase);

    /// <summary>标题取首条用户消息的第一行，最多 30 字；空内容返回 null 由调用方兜底。</summary>
    private static string? MakeTitle(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= TitleLength ? line : line[..TitleLength] + "…";
    }

    /// <summary>会话 id 只允许字母/数字/连字符/下划线，避免目录名出现路径穿越。</summary>
    public static bool IsSafeId(string? id) =>
        !string.IsNullOrEmpty(id)
        && id.Length <= 64
        && id.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_');

    private sealed class LegacyIndex
    {
        public string? ActiveSessionId { get; set; }

        public List<SessionRecord> Sessions { get; set; } = [];
    }

    private sealed class LegacyState
    {
        public string? ParentSessionId { get; set; }
    }

    private sealed class ConversationLine
    {
        public DateTimeOffset Time { get; set; }

        public string Role { get; set; } = string.Empty;

        public string Text { get; set; } = string.Empty;

        public string? Model { get; set; }
    }
}
