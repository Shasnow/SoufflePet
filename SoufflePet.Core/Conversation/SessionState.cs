// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Json;
using Serilog;

namespace SoufflePet.Core.Conversation;

/// <summary>
/// 会话目录下 <c>state.json</c> 的落盘结构：上下文策略与当前上下文占用。
/// 会话身份与父子关系归 <see cref="ChatSessionStore.MetaFileName" />（meta.json）。
/// 字段只增不改，缺失字段按默认值处理。
/// </summary>
public sealed class SessionState
{
    /// <summary>
    /// 上下文跳过的最早用户轮数：0 = 从第一轮开始（正常会话）；N = 从第 N 轮之后开始（/clear 或裁剪推进）。
    /// null 表示没有记录（等同 0）。
    /// </summary>
    public int? ContextStartTurn { get; set; }

    /// <summary>摘要覆盖到的用户轮序号（从会话开头数起）；null / 0 表示没有摘要。</summary>
    public int? SummaryCoversThroughTurn { get; set; }

    /// <summary>服务端实测的上下文占用 token 数；null 表示没有可用数据（本地估算不入库）。</summary>
    public int? ContextInputTokens { get; set; }

    /// <summary>
    /// 产生 <see cref="ContextInputTokens" /> 时同一版请求的本地估算总量：重启后据此判断
    /// 这个实测值是否仍对应现在这一版请求（相等就是实测值，不等则按估算增量锚定）。
    /// </summary>
    public int? ContextEstimateAtCount { get; set; }

    /// <summary>
    /// 与 <see cref="ContextInputTokens" /> 同源的上下文分项（系统提示词 / 工具 / 历史等）：
    /// 分项本身由请求组装时估算，重启后无法凭空重建，落盘后才能继续展示「上下文构成」。
    /// 只与实测值一起保存——没有实测值时估算分项不入库。
    /// </summary>
    public List<PromptPart>? ContextParts { get; set; }

    public bool IsEmpty => ContextStartTurn is null
                           && SummaryCoversThroughTurn is null
                           && ContextInputTokens is null
                           && ContextEstimateAtCount is null
                           && ContextParts is null;
}

/// <summary>
/// 读写会话目录里的 <c>state.json</c>，只归 <see cref="ConversationStateStore" /> 所有
/// （上下文策略 / 水位）；写入统一走「读最新 → 改字段 → 原子替换」，字段清空后删除文件。
/// </summary>
public static class SessionStateFile
{
    public const string FileName = "state.json";

    private static readonly ILogger Logger = Log.ForContext(typeof(SessionStateFile));
    private static readonly Lock Gate = new();

    /// <summary>读取会话状态；文件缺失或损坏时返回空状态。</summary>
    public static SessionState Read(string directory)
    {
        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path)) return new SessionState();

        try
        {
            return JsonSerializer.Deserialize<SessionState>(File.ReadAllText(path), SouffleJson.StoreCamelCase)
                   ?? new SessionState();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "session state corrupted path={Path}", path);
            return new SessionState();
        }
    }

    /// <summary>在最新落盘内容上修改并原子写回。</summary>
    public static void Update(string directory, Action<SessionState> mutate)
    {
        lock (Gate)
        {
            var state = Read(directory);
            var before = JsonSerializer.Serialize(state, SouffleJson.StoreCamelCase);
            mutate(state);

            try
            {
                var path = Path.Combine(directory, FileName);
                if (state.IsEmpty)
                {
                    if (File.Exists(path)) File.Delete(path);
                    return;
                }

                var after = JsonSerializer.Serialize(state, SouffleJson.StoreCamelCase);
                // 值没变就不落盘：避免无意义的写放大（读改写路径每次都会走到这里）
                if (string.Equals(before, after, StringComparison.Ordinal) && File.Exists(path)) return;

                Directory.CreateDirectory(directory);
                var temp = path + ".tmp";
                File.WriteAllText(temp, after);
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warning(ex, "save session state failed path={Path}", directory);
            }
        }
    }
}
