// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

namespace SoufflePet.Core.Infrastructure;

/// <summary>
/// 用户级数据目录的唯一来源。
/// <para>
/// <see cref="Root"/> 每次读取 <c>SOUFFLEPET_DATA_DIR</c>，供验收/测试隔离用户数据；
/// <see cref="LiteralHome"/> 固定为家目录下的 <c>.souffle</c>，用于保持插件、技能与 MCP 配置的既有位置语义。
/// </para>
/// </summary>
public static class SoufflePaths
{
    private const string HomeFolderName = ".souffle";

    /// <summary>可重定向的用户数据根目录：默认 <c>%USERPROFILE%\.souffle</c>。</summary>
    public static string Root
    {
        get
        {
            var custom = Environment.GetEnvironmentVariable("SOUFFLEPET_DATA_DIR");
            return string.IsNullOrWhiteSpace(custom)
                ? LiteralHome
                : Path.GetFullPath(custom);
        }
    }

    /// <summary>固定家目录 <c>%USERPROFILE%\.souffle</c>，不随 <c>SOUFFLEPET_DATA_DIR</c> 变化。</summary>
    public static string LiteralHome => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        HomeFolderName);

    /// <summary>会话存储根目录。</summary>
    public static string Sessions => Path.Combine(Root, "sessions");

    /// <summary>
    /// 默认工作区：文档文件夹下的 <c>SoufflePet/default-workspace</c>。
    /// 会话没有指定工作区时，工具相对路径、命令执行目录与 AGENTS.md 查找都以它为准。
    /// </summary>
    public static string DefaultWorkspace
    {
        get
        {
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrWhiteSpace(documents))
                documents = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(documents, "SoufflePet", "default-workspace");
        }
    }

    /// <summary>长期记忆文件。</summary>
    public static string MemoryFile => Path.Combine(Root, "memory.json");

    /// <summary>应用设置文件。</summary>
    public static string SettingsFile => Path.Combine(Root, "SoufflePet.json");

    /// <summary>统计文件。</summary>
    public static string StatisticsFile => Path.Combine(Root, "statistics.json");

    /// <summary>定时任务日志。</summary>
    public static string ScheduledLogFile => Path.Combine(Root, "scheduled-tasks.log");

    /// <summary>主窗口几何文件。</summary>
    public static string UiWindowFile => Path.Combine(Root, "ui-window.json");

    /// <summary>附件根目录。</summary>
    public static string Attachments => Path.Combine(Root, "attachments");

    /// <summary>React UI 壁纸根目录（静态图片 / 动态视频都拷到这里，随数据根目录一起备份）。</summary>
    public static string Backgrounds => Path.Combine(Root, "backgrounds");

    /// <summary>
    /// 把壁纸文件名解析成 backgrounds/ 下的完整路径：只接受单段文件名，
    /// 拒绝目录分隔符、根路径、盘符与 . / ..；任何逃出 backgrounds/ 的输入都返回 null。
    /// </summary>
    public static string? ResolveBackgroundFile(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;

        var name = fileName.Trim();
        if (name is "." or "..") return null;
        if (Path.IsPathRooted(name)) return null;
        if (name.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }) >= 0) return null;
        if (!string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal)) return null;

        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Backgrounds));
            var full = Path.GetFullPath(Path.Combine(root, name));
            return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? full
                : null;
        }
        catch (Exception)
        {
            // 非法路径字符 / 超长路径：一律视作无效文件名
            return null;
        }
    }

    /// <summary>Live2D 模型根目录。</summary>
    public static string Models => Path.Combine(Root, "models");

    /// <summary>插件配置目录。</summary>
    public static string PluginConfigs => Path.Combine(Root, "plugin-configs");

    /// <summary>插件运行期数据目录。</summary>
    public static string PluginData => Path.Combine(Root, "plugin-data");

    /// <summary>用户导入插件目录（固定家目录，保持既有行为）。</summary>
    public static string Plugins => Path.Combine(LiteralHome, "plugins");

    /// <summary>用户技能安装目录（固定家目录，保持既有行为）。</summary>
    public static string Skills => Path.Combine(LiteralHome, "skills");

    /// <summary>MCP 配置文件（固定家目录，保持既有行为）。</summary>
    public static string McpFile => Path.Combine(LiteralHome, "mcp.json");

    /// <summary>指定会话的附件目录。</summary>
    public static string AttachmentsFor(string sessionId) => Path.Combine(Attachments, sessionId);
}
