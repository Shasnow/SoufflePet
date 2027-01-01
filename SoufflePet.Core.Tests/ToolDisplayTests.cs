// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.AI;
using SoufflePet.Core.Chat;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>工具气泡标题的生成规则：内置工具、插件模板与未知工具回退。</summary>
public sealed class ToolDisplayTests
{
    [Theory]
    [InlineData("pwsh", "{\"command\":\"Get-ChildItem\"}", "运行命令 · Get-ChildItem")]
    [InlineData("read_file", "{\"path\":\"C:\\\\tmp\\\\a.txt\"}", "读取 · a.txt")]
    [InlineData("read_file", "{\"path\":\"@D:/work/b.cs\"}", "读取 · b.cs")]
    [InlineData("read_file", "{\"path\":\"a.cs\",\"offset\":11,\"limit\":50}", "读取 · a.cs · 第 11–60 行")]
    [InlineData("read_file", "{\"path\":\"a.cs\",\"limit\":100}", "读取 · a.cs · 第 1–100 行")]
    [InlineData("read_file", "{\"path\":\"a.cs\",\"offset\":500}", "读取 · a.cs · 第 500 行起")]
    [InlineData("read_file", "{\"path\":\"a.cs\",\"offset\":0,\"limit\":10}", "读取 · a.cs · 第 1–10 行")]
    [InlineData("read_file", "{\"path\":\"a.cs\",\"limit\":100000}", "读取 · a.cs · 第 1–8000 行")]
    [InlineData("web_fetch", "{\"url\":\"https://example.com/page\"}", "抓取网页 · https://example.com/page")]
    [InlineData("set_expression", "{\"name\":\"开心\"}", "切换表情 · 开心")]
    [InlineData("set_expression", "{\"name\":\"\"}", "恢复默认表情")]
    [InlineData("take_screenshot", "{}", "截图 · 当前显示器")]
    [InlineData("write_file", "{\"path\":\"D:\\\\work\\\\a.txt\"}", "写入 · a.txt")]
    [InlineData("edit_file", "{\"path\":\"D:/work/b.cs\"}", "编辑 · b.cs")]
    [InlineData("grep", "{\"pattern\":\"SearchText\"}", "搜索内容 · SearchText")]
    [InlineData("glob", "{\"pattern\":\"*.cs\"}", "查找文件 · *.cs")]
    [InlineData("send_platform_attachment", "{\"path\":\"D:/a/b.png\"}", "发送文件 · b.png")]
    [InlineData("subagent", "{\"description\":\"探索 pwsh 调用链\",\"prompt\":\"...\"}", "子代理 · 探索 pwsh 调用链")]
    [InlineData("subagent", "{\"prompt\":\"...\"}", "子代理")]
    [InlineData("list_plugins", "{}", "列出插件")]
    [InlineData("set_plugin_enabled", "{\"pluginId\":\"browser-use\",\"enabled\":true}", "启用插件 · browser-use")]
    [InlineData("set_plugin_enabled", "{\"pluginId\":\"browser-use\",\"enabled\":false}", "停用插件 · browser-use")]
    [InlineData("reload_plugins", "{}", "重新扫描插件")]
    [InlineData("list_scheduled_tasks", "{}", "列出定时任务")]
    [InlineData("scheduled_task", "{\"action\":\"get\",\"id\":\"task-1\"}", "查看任务 · task-1")]
    [InlineData("scheduled_task", "{\"action\":\"create\",\"name\":\"喝水提醒\"}", "新建任务 · 喝水提醒")]
    [InlineData("scheduled_task", "{\"action\":\"update\",\"id\":\"task-1\"}", "修改任务 · task-1")]
    [InlineData("scheduled_task", "{\"action\":\"delete\",\"id\":\"task-1\"}", "删除任务 · task-1")]
    public void DescribesBuiltInTools(string name, string arguments, string expected) =>
        Assert.Equal(expected, ToolDisplay.Describe(name, arguments));

    [Fact]
    public void UnknownToolReturnsNull() =>
        Assert.Null(ToolDisplay.Describe("mcp__something", "{}"));

    [Fact]
    public void MalformedArgumentsKeepVerb() =>
        Assert.Equal("运行命令", ToolDisplay.Describe("pwsh", "{not json"));

    [Fact]
    public void LongSubjectIsTruncated()
    {
        var command = new string('x', 100);
        var label = ToolDisplay.Describe("pwsh", $"{{\"command\":\"{command}\"}}");
        Assert.NotNull(label);
        Assert.EndsWith("…", label);
        Assert.True(label!.Length < command.Length);
    }

    [Fact]
    public void ExpandsPluginTemplate()
    {
        Assert.Equal("翻译 · hello world",
            ToolDisplay.Expand("翻译 · {text}", "{\"text\":\"hello world\"}"));
    }

    [Fact]
    public void ExpandsNestedPathTemplate()
    {
        Assert.Equal("提问 · 选哪个",
            ToolDisplay.Expand("提问 · {questions[0].question}", "{\"questions\":[{\"question\":\"选哪个\"}]}"));
    }

    [Fact]
    public void MissingTemplateValueBecomesEmpty()
    {
        Assert.Equal("翻译", ToolDisplay.Expand("翻译 · {text}", "{}"));
        Assert.Null(ToolDisplay.Expand("", "{}"));
    }

    [Fact]
    public void PluginTemplateOverridesBuiltInRule()
    {
        var tool = AIFunctionFactory.Create(
            (string text) => text,
            new AIFunctionFactoryOptions
            {
                Name = "read_file",
                AdditionalProperties = new Dictionary<string, object?>
                {
                    [ToolDisplay.DisplayPropertyKey] = "翻译 · {text}",
                },
            });

        Assert.Equal("翻译 · 你好", ToolDisplay.Describe(tool, "read_file", "{\"text\":\"你好\"}"));
    }

    [Fact]
    public void UnknownFunctionFallsBackToNull()
    {
        var tool = AIFunctionFactory.Create(
            (string text) => text,
            new AIFunctionFactoryOptions { Name = "mcp_like" });

        Assert.Null(ToolDisplay.Describe(tool, "mcp_like", "{\"text\":\"你好\"}"));
        Assert.Equal("读取 · a.txt", ToolDisplay.Describe(tool, "read_file", "{\"path\":\"a.txt\"}"));
    }

    /// <summary>
    /// 每个注册的内置工具名都必须能生成标题：名字是 AIFunctionFactory.Create 里手写的字符串，
    /// 一旦与这里的规则表脱钩，气泡标题会静默退化成「调用工具：名称」（曾把 glob 误注册成 grob）。
    /// </summary>
    [Fact]
    public void EveryBuiltInToolHasDisplayRule()
    {
        // 只读取工具声明，构造过程不会调用任何服务，因此依赖全部传 null
        var tools = new ChatTools(
            null!, null!, null!, null!, null!,
            null!, null!, null!, null!, null!);

        // 防止列表本身是空的导致断言变成空转
        Assert.True(tools.BuiltInToolNames.Count >= 25);

        var missing = tools.BuiltInToolNames
            .Where(name => ToolDisplay.Describe(name, "{}") is null)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Empty(missing);
    }
}