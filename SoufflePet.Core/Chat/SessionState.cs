// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;

namespace SoufflePet.Core.Chat;

/// <summary>
/// 会话目录下 <c>state.json</c> 的落盘结构：父会话、历史窗口轮数、当前上下文占用。
/// 字段只增不改，缺失字段按默认值处理。
/// </summary>
public sealed class SessionState
{
    /// <summary>子会话的父会话 id；普通会话为 null。</summary>
    public string? ParentSessionId { get; set; }

    /// <summary>上次对话保存的窗口轮数；0 / null 表示没有记录。</summary>
    public int? WindowTurns { get; set; }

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

    /// <summary>
    /// 当前摘要覆盖了多少个用户轮次（从会话开头数起）；null 表示未知（旧版本摘要），
    /// 回滚时按未知处理、清除摘要。用于判断回滚后摘要前缀是否仍然完整。
    /// </summary>
    public int? SummaryCoveredTurns { get; set; }

    public bool IsEmpty => ParentSessionId is null
                           && WindowTurns is null
                           && ContextInputTokens is null
                           && ContextEstimateAtCount is null
                           && ContextParts is null
                           && SummaryCoveredTurns is null;
}

/// <summary>
/// 读写会话目录里的 <c>state.json</c>。<see cref="ChatSessionStore" />（父会话）与
/// <see cref="SoufflePet.Services.ChatMemory" />（窗口轮数 / 上下文水位）共用同一个文件，
/// 所以写入统一走「读最新 → 改字段 → 原子替换」，避免两边互相覆盖；字段清空后删除文件。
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
            mutate(state);

            try
            {
                var path = Path.Combine(directory, FileName);
                if (state.IsEmpty)
                {
                    if (File.Exists(path)) File.Delete(path);
                    return;
                }

                Directory.CreateDirectory(directory);
                var temp = path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(state, SouffleJson.StoreCamelCase));
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warning(ex, "save session state failed path={Path}", directory);
            }
        }
    }
}
