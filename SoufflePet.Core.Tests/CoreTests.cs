// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using SoufflePet.Plugin.Sdk;
using Xunit;

namespace SoufflePet.Core.Tests;

public sealed class TokenDisplayTests
{
    [Fact]
    public void FormatsCompactTokens()
    {
        Assert.Equal("999", TokenDisplay.Compact(999));
        Assert.Equal("12.5K", TokenDisplay.Compact(12_500));
        Assert.Equal("2.5M", TokenDisplay.Compact(2_500_000));
    }

    [Fact]
    public void FormatsPercent()
    {
        Assert.Equal("98.6%", TokenDisplay.Percent(0.986));
    }
}

public sealed class ChatMemoryTests : IDisposable
{
    private readonly string _root = TempDirectory.Create("soufflepet-core-tests");

    [Fact]
    public void WritesReadsAndReloadsTurns()
    {
        var settings = new SouffleSettings { ChatMemoryEnabled = true };
        var memory = new ChatMemory(settings, _root);
        memory.AddTurn(ChatMemory.UserRole, "  hello  ", requestText: "hello\n[time]");
        memory.AddTurn(ChatMemory.AssistantRole, "hi", reasoning: "think",
            inputTokens: 10, outputTokens: 2, cachedInputTokens: 8, model: "p/m");

        var turns = memory.RecentTurns(10, includeTools: true);
        Assert.Equal(2, turns.Count);
        Assert.Equal("hello", turns[0].Text);
        Assert.Equal("hello\n[time]", turns[0].RequestText);
        Assert.Equal("think", turns[1].Reasoning);
        Assert.Equal(10, turns[1].InputTokens);

        var reloaded = new ChatMemory(settings, _root);
        Assert.Equal(2, reloaded.RecentTurns(10).Count);
    }

    [Fact]
    public void PagesTurnsBeforeCursor()
    {
        var settings = new SouffleSettings { ChatMemoryEnabled = true };
        var memory = new ChatMemory(settings, _root);
        var baseTime = DateTimeOffset.Now.AddMinutes(-10);
        for (var i = 0; i < 5; i++)
        {
            var time = baseTime.AddMinutes(i);
            memory.AddTurn(ChatMemory.UserRole, $"q{i}", time: time);
            memory.AddTurn(ChatMemory.AssistantRole, $"a{i}", time: time);
        }

        // 游标是 q4 的时间：只取更早的记录，且页首对齐到用户轮
        var first = memory.ReadTurnsBefore(baseTime.AddMinutes(4), 4, includeTools: true);
        Assert.True(first.HasMore);
        Assert.Equal(["q2", "a2", "q3", "a3"], first.Turns.Select(turn => turn.Text));

        var rest = memory.ReadTurnsBefore(baseTime.AddMinutes(2), 10, includeTools: true);
        Assert.False(rest.HasMore);
        Assert.Equal(["q0", "a0", "q1", "a1"], rest.Turns.Select(turn => turn.Text));
    }

    [Fact]
    public void ReadsRecentTurnsFromDiskWithoutPreload()
    {
        var settings = new SouffleSettings { ChatMemoryEnabled = true };
        var memory = new ChatMemory(settings, _root);
        for (var i = 0; i < 3; i++)
        {
            memory.AddTurn(ChatMemory.UserRole, $"q{i}");
            memory.AddTurn(ChatMemory.AssistantRole, $"a{i}");
        }

        // 新实例不预载历史，但仍要能按页读到磁盘内容
        var reloaded = new ChatMemory(settings, _root);
        var page = reloaded.ReadRecentTurns(int.MaxValue, 4);
        Assert.True(page.HasMore);
        Assert.Equal(["q1", "a1", "q2", "a2"], page.Turns.Select(turn => turn.Text));
    }

    [Fact]
    public void FindsUserTurnTextsInSingleScan()
    {
        var settings = new SouffleSettings { ChatMemoryEnabled = true };
        var memory = new ChatMemory(settings, _root);
        var baseTime = DateTimeOffset.Now.AddMinutes(-10);
        for (var i = 0; i < 3; i++)
        {
            var time = baseTime.AddMinutes(i);
            memory.AddTurn(ChatMemory.UserRole, $"q{i}", time: time);
            memory.AddTurn(ChatMemory.AssistantRole, $"a{i}", time: time);
        }

        var missing = baseTime.AddMinutes(99);
        var texts = memory.FindUserTurnTexts([baseTime.AddMinutes(2), baseTime, missing, baseTime]);

        Assert.Equal(2, texts.Count);
        Assert.Equal("q2", texts[baseTime.AddMinutes(2)]);
        Assert.Equal("q0", texts[baseTime]);
        Assert.False(texts.ContainsKey(missing));
    }

    [Fact]
    public void ReturnsEmptyHistoryWhenConversationFileLocked()
    {
        var settings = new SouffleSettings { ChatMemoryEnabled = true };
        var memory = new ChatMemory(settings, _root);
        memory.AddTurn(ChatMemory.UserRole, "q");
        var path = Path.Combine(_root, "conversations.jsonl");

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Empty(memory.RecentTurns(10, includeTools: true));
        }

        // 文件恢复可读后，下一次读取应正常返回磁盘内容
        Assert.Single(memory.RecentTurns(10));
    }

    [Fact]
    public void SavesAndReloadsContextSummary()
    {
        var settings = new SouffleSettings { ChatMemoryEnabled = true };
        var memory = new ChatMemory(settings, _root);
        Assert.Null(memory.Summary);

        memory.SaveSummary("<conversation_summary>\n要点\n</conversation_summary>");
        Assert.Contains("要点", memory.Summary);

        var reloaded = new ChatMemory(settings, _root);
        Assert.Contains("要点", reloaded.Summary);

        reloaded.ClearSummary();
        Assert.Null(reloaded.Summary);
        Assert.Null(new ChatMemory(settings, _root).Summary);
    }

    [Fact]
    public void RestoresContextWindowAndUsage()
    {
        var settings = new SouffleSettings { ChatMemoryEnabled = true };
        var memory = new ChatMemory(settings, _root);
        memory.SaveWindowTurns(5);
        memory.SaveContextUsage(2048, 1800);

        memory.RestoreContextWindow(3, 999);

        Assert.Equal(3, memory.WindowTurns);
        Assert.Equal(999, memory.ContextInputTokens);

        var reloaded = new ChatMemory(settings, _root);
        Assert.Equal(3, reloaded.WindowTurns);
        Assert.Equal(999, reloaded.ContextInputTokens);

        reloaded.RestoreContextWindow(0, null);
        var cleared = new ChatMemory(settings, _root);
        Assert.Equal(0, cleared.WindowTurns);
        Assert.Null(cleared.ContextInputTokens);
    }

    [Fact]
    public void SaveContextUsageWritesMeasuredAndEstimateTogether()
    {
        var settings = new SouffleSettings { ChatMemoryEnabled = true };
        var memory = new ChatMemory(settings, _root);
        memory.SaveContextUsage(4096, 3000);

        // 实测值与估算基线在同一次读改写里落盘，重启后两者都能读回
        var reloaded = new ChatMemory(settings, _root);
        Assert.Equal(4096, reloaded.ContextInputTokens);
        Assert.Equal(3000, reloaded.ContextEstimateAtCount);

        // 没有实测值时估算基线不成立，跟着一起清掉
        reloaded.SaveContextUsage(null, 3000);
        var cleared = new ChatMemory(settings, _root);
        Assert.Null(cleared.ContextInputTokens);
        Assert.Null(cleared.ContextEstimateAtCount);
    }

    [Fact]
    public void SaveContextUsagePersistsPartsForRestart()
    {
        var settings = new SouffleSettings { ChatMemoryEnabled = true };
        var memory = new ChatMemory(settings, _root);
        var parts = new List<PromptPart>
        {
            new(ContextPartKinds.System, 900, [new PromptPartItem("AGENTS.md", "工作区", 900)]),
            new(ContextPartKinds.Chat, 300, [new PromptPartItem("对话历史", null, 300, Count: 3)]),
        };
        memory.SaveContextUsage(1024, 1000, parts);

        // 分项随实测值一起落盘：重启后「上下文构成」不用等下一次请求重新组装
        var reloaded = new ChatMemory(settings, _root);
        Assert.NotNull(reloaded.ContextParts);
        var restored = reloaded.ContextParts!;
        Assert.Equal(2, restored.Count);
        Assert.Equal(ContextPartKinds.System, restored[0].Kind);
        Assert.Equal(900, restored[0].Tokens);
        Assert.Equal("AGENTS.md", Assert.Single(restored[0].Items).Name);
        Assert.Equal("工作区", restored[0].Items[0].Tag);
        Assert.Equal(3, restored[1].Items[0].Count);

        // 没有实测值时分项同样不成立，与估算基线一起清掉
        reloaded.SaveContextUsage(null, 1000);
        Assert.Null(new ChatMemory(settings, _root).ContextParts);
    }

    [Fact]
    public void SummaryCoverageSurvivesRollbackOnlyWhenPrefixRemains()
    {
        var settings = new SouffleSettings { ChatMemoryEnabled = true };
        var memory = new ChatMemory(settings, _root);
        memory.SaveSummary("要点");
        memory.SaveSummaryCoverage(2);

        // 摘要覆盖前 2 轮：回滚后仍剩 2 轮及以上时前缀完整，可以保留
        Assert.True(memory.SummarySurvivesRollback(2));
        Assert.True(memory.SummarySurvivesRollback(3));
        Assert.False(memory.SummarySurvivesRollback(1));

        var reloaded = new ChatMemory(settings, _root);
        Assert.Equal(2, reloaded.SummaryCoveredTurns);
        Assert.True(reloaded.SummarySurvivesRollback(2));

        // 覆盖范围未知（旧版本摘要）时保守地不可保留，回滚会清除
        reloaded.SaveSummaryCoverage(null);
        Assert.False(reloaded.SummarySurvivesRollback(5));

        reloaded.SaveSummaryCoverage(2);
        reloaded.ClearSummary();
        Assert.Null(reloaded.SummaryCoveredTurns);
        Assert.False(new ChatMemory(settings, _root).SummarySurvivesRollback(5));
    }

    [Fact]
    public void RemembersAndForgetsProfileEntries()
    {
        var settings = new SouffleSettings { ChatMemoryEnabled = true };
        var memory = new ChatMemory(settings, _root);
        Assert.Contains("已记住", memory.Remember("称呼", "舒芙蕾"));

        var profile = new StringBuilder();
        memory.BuildMemoryBlock(profile);
        Assert.Contains("舒芙蕾", profile.ToString());
        // 记忆块应告诉模型如何维护长期记忆
        Assert.Contains("remember/forget", profile.ToString());

        Assert.Contains("已删除", memory.Forget("称呼"));
        var after = new StringBuilder();
        memory.BuildMemoryBlock(after);
        Assert.DoesNotContain("舒芙蕾", after.ToString());
    }

    [Fact]
    public void EditsProfileEntriesFromSettingsApi()
    {
        var settings = new SouffleSettings { ChatMemoryEnabled = true };
        var memory = new ChatMemory(settings, _root);

        memory.UpsertProfileEntry("称呼", "老板");
        var entries = memory.ProfileEntries();
        Assert.Single(entries);
        Assert.Equal("老板", entries[0].Value);

        // 同键覆盖，而不是新增一条
        memory.UpsertProfileEntry("称呼", "老板娘");
        entries = memory.ProfileEntries();
        Assert.Single(entries);
        Assert.Equal("老板娘", entries[0].Value);

        // 给 previousKey 时改名：旧条目被删掉，不会留下两份
        memory.UpsertProfileEntry("昵称", "老板娘", previousKey: "称呼");
        entries = memory.ProfileEntries();
        Assert.Single(entries);
        Assert.Equal("昵称", entries[0].Key);

        Assert.True(memory.DeleteProfileEntry("昵称"));
        Assert.Empty(memory.ProfileEntries());
        Assert.False(memory.DeleteProfileEntry("昵称"));

        memory.UpsertProfileEntry("常用语言", "中文");
        memory.ClearProfile();
        Assert.Empty(memory.ProfileEntries());
    }

    [Fact]
    public void EditsProfileEvenWhenMemoryDisabled()
    {
        var settings = new SouffleSettings { ChatMemoryEnabled = false };
        var memory = new ChatMemory(settings, _root);

        // 关闭记忆只停止注入，设置页仍可查看与编辑
        memory.UpsertProfileEntry("称呼", "老板");
        Assert.Single(memory.ProfileEntries());

        var profile = new StringBuilder();
        memory.BuildMemoryBlock(profile);
        Assert.DoesNotContain("老板", profile.ToString());
    }

    [Fact]
    public void SkipsCorruptJsonLines()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "conversations.jsonl"),
            "not-json" + Environment.NewLine +
            "{\"Role\":\"user\",\"Text\":\"ok\",\"Time\":\"2026-11-05T10:00:00+08:00\"}" + Environment.NewLine);

        var memory = new ChatMemory(new SouffleSettings { ChatMemoryEnabled = true }, _root);
        var turns = memory.RecentTurns(10);
        Assert.Single(turns);
        Assert.Equal("ok", turns[0].Text);
    }

    public void Dispose() => TempDirectory.Delete(_root);
}

public sealed class ScheduledTaskTests
{
    private static readonly DateTime Reference = new(2026, 11, 5, 8, 0, 0);

    [Fact]
    public void ComputesNextDaily()
    {
        var task = new ScheduledTask { Kind = ScheduledTaskKind.Daily, TimeOfDay = new TimeSpan(9, 0, 0) };
        Assert.Equal(new DateTime(2026, 11, 5, 9, 0, 0), ScheduledTaskService.ComputeNext(task, Reference));
        Assert.Equal(new DateTime(2026, 11, 6, 9, 0, 0),
            ScheduledTaskService.ComputeNext(task, new DateTime(2026, 11, 5, 10, 0, 0)));
    }

    [Fact]
    public void ComputesNextWeekly()
    {
        var task = new ScheduledTask
        {
            Kind = ScheduledTaskKind.Weekly,
            TimeOfDay = new TimeSpan(20, 0, 0),
            Weekdays = [DayOfWeek.Friday],
        };
        // 2026-11-05 是周四，下一次周五 20:00
        Assert.Equal(new DateTime(2026, 11, 6, 20, 0, 0), ScheduledTaskService.ComputeNext(task, Reference));
    }

    [Fact]
    public void ComputesNextMonthly()
    {
        var task = new ScheduledTask
        {
            Kind = ScheduledTaskKind.Monthly,
            DayOfMonth = 15,
            TimeOfDay = new TimeSpan(9, 0, 0),
        };
        Assert.Equal(new DateTime(2026, 11, 15, 9, 0, 0), ScheduledTaskService.ComputeNext(task, Reference));
        Assert.Equal(new DateTime(2026, 12, 15, 9, 0, 0),
            ScheduledTaskService.ComputeNext(task, new DateTime(2026, 11, 15, 10, 0, 0)));
    }

    [Fact]
    public void MonthlyFallsBackToLastDayOfShortMonth()
    {
        var task = new ScheduledTask
        {
            Kind = ScheduledTaskKind.Monthly,
            DayOfMonth = 31,
            TimeOfDay = new TimeSpan(9, 0, 0),
        };

        // 2026-02 只有 28 天：按当月最后一天触发
        Assert.Equal(new DateTime(2026, 2, 28, 9, 0, 0),
            ScheduledTaskService.ComputeNext(task, new DateTime(2026, 2, 1, 0, 0, 0)));
        // 当月最后一天已过，下个月恢复到 31 号
        Assert.Equal(new DateTime(2026, 3, 31, 9, 0, 0),
            ScheduledTaskService.ComputeNext(task, new DateTime(2026, 2, 28, 10, 0, 0)));
        // 闰年 2 月按 29 号
        Assert.Equal(new DateTime(2028, 2, 29, 9, 0, 0),
            ScheduledTaskService.ComputeNext(task, new DateTime(2028, 2, 1, 0, 0, 0)));
    }

    [Fact]
    public void ComputesNextIntervalAndOnce()
    {
        var interval = new ScheduledTask { Kind = ScheduledTaskKind.Interval, IntervalMinutes = 45 };
        Assert.Equal(Reference.AddMinutes(45), ScheduledTaskService.ComputeNext(interval, Reference));

        // 单次任务的日期由界面按本地时区写入，这里也用本地时区构造：
        // 写死 +08:00 会在 UTC 等其它时区的机器上被 LocalDateTime 换算成前一天
        var once = new ScheduledTask
        {
            Kind = ScheduledTaskKind.Once,
            OnceDate = new DateTimeOffset(new DateTime(2026, 11, 6, 0, 0, 0, DateTimeKind.Local)),
            TimeOfDay = new TimeSpan(9, 0, 0),
        };
        Assert.Equal(new DateTime(2026, 11, 6, 9, 0, 0), ScheduledTaskService.ComputeNext(once, Reference));
        once.Completed = true;
        Assert.Null(ScheduledTaskService.ComputeNext(once, Reference));
    }

    [Fact]
    public void CatchesUpMissedDailyTask()
    {
        var now = new DateTime(2026, 11, 5, 10, 0, 0);
        var task = new ScheduledTask { Kind = ScheduledTaskKind.Daily, TimeOfDay = new TimeSpan(9, 0, 0) };

        // 今天 09:00 已过且从未执行：需要补跑
        Assert.True(ScheduledTaskService.ShouldCatchUpDaily(task, now));

        // 今天已经在触发时刻之后跑过：不再补跑
        task.LastRunAt = new DateTime(2026, 11, 5, 9, 0, 30);
        Assert.False(ScheduledTaskService.ShouldCatchUpDaily(task, now));

        // 上次执行早于今天的触发时刻（例如昨天）：仍要补跑
        task.LastRunAt = new DateTime(2026, 11, 4, 9, 0, 0);
        Assert.True(ScheduledTaskService.ShouldCatchUpDaily(task, now));

        // 今天的触发时刻还没到：不补跑
        Assert.False(ScheduledTaskService.ShouldCatchUpDaily(task, new DateTime(2026, 11, 5, 8, 0, 0)));

        // 停用或非每日任务不参与补跑
        task.Enabled = false;
        Assert.False(ScheduledTaskService.ShouldCatchUpDaily(task, now));
        task.Enabled = true;
        task.Kind = ScheduledTaskKind.Weekly;
        Assert.False(ScheduledTaskService.ShouldCatchUpDaily(task, now));
    }

    [Fact]
    public void PreviewTaskDoesNotMutateSource()
    {
        var original = new ScheduledTask { Name = "old", Content = "a" };
        var preview = ScheduledTaskService.PreviewTask(
            original, "new", "b", new ScheduledTaskSchedule(ScheduledTaskKind.Daily, new TimeSpan(21, 0, 0)), true);

        Assert.Equal("old", original.Name);
        Assert.Equal("new", preview.Name);
        Assert.Equal(new TimeSpan(21, 0, 0), preview.TimeOfDay);
    }

    [Fact]
    public void RoutesTasksToSpecifiedSession()
    {
        var settings = new SouffleSettings();
        using var service = new ScheduledTaskService(settings, new SyncDispatcher());
        var schedule = new ScheduledTaskSchedule(ScheduledTaskKind.Daily, new TimeSpan(9, 0, 0));

        var created = service.CreateScheduledTask("日报", "总结今天的进展", schedule, sessionId: "session-a");
        Assert.Equal("session-a", created.SessionId);

        // 指定会话时工作区不再生效：即使同时传了工作区也会被清掉，任务只保留一个投递目标
        var routed = service.CreateScheduledTask(
            "巡检", "检查服务状态", schedule, workspacePath: "D:\\ws", sessionId: "session-a");
        Assert.Equal("session-a", routed.SessionId);
        Assert.Null(routed.WorkspacePath);

        // 不传 sessionId（null）保持原值
        Assert.Equal("session-a",
            service.UpdateScheduledTask(created.Id, null, null, null, null)!.SessionId);

        // 空字符串清空，回到任务独立会话
        Assert.Null(service.UpdateScheduledTask(created.Id, null, null, null, null, sessionId: "")!.SessionId);

        // 改投另一个会话
        var updated = service.UpdateScheduledTask(created.Id, null, null, null, null, sessionId: "session-b")!;
        Assert.Equal("session-b", updated.SessionId);

        // 更新为指定会话时同样清空已有工作区
        var withWorkspace = service.CreateScheduledTask("备份", "备份数据", schedule, workspacePath: "D:\\ws");
        var moved = service.UpdateScheduledTask(
            withWorkspace.Id, null, null, null, null, sessionId: "session-c")!;
        Assert.Equal("session-c", moved.SessionId);
        Assert.Null(moved.WorkspacePath);

        // 预览复制任务时保留未改动的投递会话
        Assert.Equal("session-b", ScheduledTaskService.PreviewTask(updated, "新名", null, null, null).SessionId);
    }

    [Fact]
    public void CreatesTaskWithRequestedEnabledState()
    {
        var settings = new SouffleSettings();
        using var service = new ScheduledTaskService(settings, new SyncDispatcher());
        var schedule = new ScheduledTaskSchedule(ScheduledTaskKind.Daily, new TimeSpan(9, 0, 0));

        // create 现在接受启用状态：显式传 false 建出的任务必须是停用，不传沿用默认的启用
        Assert.False(service.CreateScheduledTask("暂停", "先别跑", schedule, enabled: false).Enabled);
        Assert.True(service.CreateScheduledTask("启用", "正常跑", schedule).Enabled);
        Assert.True(service.CreateScheduledTask("显式启用", "正常跑", schedule, enabled: true).Enabled);
    }

    [Fact]
    public void ExplainsDuplicateTaskNamesInsteadOfMissingId()
    {
        var first = new ScheduledTask { Id = "task-1", Name = "日报" };
        var second = new ScheduledTask { Id = "task-2", Name = "日报" };

        // 名称命中多个任务：提示改用 id，而不是含糊地说「没有找到」
        var ambiguous = ChatTools.TaskLookupFailed("日报", [first, second]);
        Assert.Contains("2 个定时任务", ambiguous);
        Assert.Contains("id=task-1", ambiguous);
        Assert.Contains("id=task-2", ambiguous);

        // 名称只命中一个或什么都没命中：走统一的未找到提示
        Assert.Contains("没有找到", ChatTools.TaskLookupFailed("巡检", [first]));
        Assert.Contains("没有找到", ChatTools.TaskLookupFailed("task-9", [first]));
        Assert.Contains("请提供任务 id", ChatTools.TaskLookupFailed("  ", [first]));
    }

    [Fact]
    public void TriggerCarriesSpecifiedSession()
    {
        var settings = new SouffleSettings();
        using var service = new ScheduledTaskService(settings, new SyncDispatcher());
        var task = service.CreateScheduledTask(
            "日报", "总结今天的进展",
            new ScheduledTaskSchedule(ScheduledTaskKind.Daily, new TimeSpan(9, 0, 0)),
            sessionId: "session-a");

        ScheduledTaskTrigger? fired = null;
        service.Triggered += (_, trigger) => fired = trigger;
        service.RunNow(task);

        Assert.NotNull(fired);
        Assert.Equal("session-a", fired.SessionId);
    }

    [Fact]
    public void DescribesSingleTaskWithFullContent()
    {
        // 列表只给 80 字预览，查看单条任务要给出内容全文与运行态信息
        var content = new string('要', 200);
        var task = new ScheduledTask
        {
            Id = "task-1",
            Name = "日报",
            Content = content,
            Kind = ScheduledTaskKind.Daily,
            TimeOfDay = new TimeSpan(9, 0, 0),
            SessionId = "session-a",
            ModelKey = "gpt-x",
            LastRunAt = new DateTime(2026, 12, 14, 9, 0, 0),
        };

        var text = ChatTools.DescribeTask(task);

        Assert.Contains("定时任务「日报」", text);
        Assert.Contains("id=task-1", text);
        Assert.Contains("状态：启用", text);
        Assert.Contains("调度：每日 09:00", text);
        Assert.Contains("上次触发：2026-12-14 09:00", text);
        Assert.Contains("模型：gpt-x", text);
        // 内容全文都在，没有被列表预览长度截断
        Assert.Contains(content, text);
        Assert.DoesNotContain("…", text);
    }

    [Fact]
    public void DescribesStoppedTaskWithoutLastRun()
    {
        var task = new ScheduledTask { Name = "巡检", Content = "检查服务", Enabled = false };

        var text = ChatTools.DescribeTask(task);

        Assert.Contains("状态：停用", text);
        Assert.Contains("下次触发：已停用", text);
        Assert.Contains("上次触发：从未触发", text);
        Assert.Contains("投递：默认分组", text);
        Assert.DoesNotContain("模型：", text);
    }

    [Fact]
    public void DescribesCompletedOnceTaskWithEmptyContent()
    {
        var task = new ScheduledTask
        {
            Name = "一次性提醒",
            Content = "  ",
            Kind = ScheduledTaskKind.Once,
            Completed = true,
            Enabled = false,
        };

        var text = ChatTools.DescribeTask(task);

        Assert.Contains("（单次任务已执行完毕）", text);
        Assert.Contains("内容：(空)", text);
    }

    /// <summary>测试用同步调度：调用即执行，不需要真实 UI 线程。</summary>
    private sealed class SyncDispatcher : IUiDispatcher
    {
        public bool IsUiThread => true;

        public void Post(Action action) => action();

        public void Invoke(Action action) => action();
    }
}

public sealed class SettingsSaveTests
{
    [Fact]
    public void ConcurrentSavesLeaveCompleteJson()
    {
        // 用户数据目录由 TestEnvironment 在模块初始化时指到临时目录，这里直接读设置文件
        var settings = new SouffleSettings { PetName = "initial" };

        Parallel.For(0, 16, index =>
        {
            settings.PetName = $"pet-{index}";
            settings.Save();
        });

        using var document = JsonDocument.Parse(File.ReadAllText(SouffleSettings.SettingsFilePath));
        Assert.True(document.RootElement.TryGetProperty("PetName", out var name));
        Assert.StartsWith("pet-", name.GetString());

        // 继承 ObservableValidator 后，校验状态（HasErrors / ErrorsChanged 等）不得混进配置文件
        Assert.False(document.RootElement.TryGetProperty("HasErrors", out _), "设置文件不应包含 HasErrors");
        Assert.False(document.RootElement.TryGetProperty("ErrorsChanged", out _));

        // IgnoreReadOnlyProperties 不能误伤配置项：可写的集合属性仍必须落盘
        Assert.True(document.RootElement.TryGetProperty("Live2DModels", out _), "Live2DModels 应写入设置文件");
        Assert.True(document.RootElement.TryGetProperty("ChatProviders", out _), "ChatProviders 应写入设置文件");
        Assert.True(document.RootElement.TryGetProperty("ScheduledTasks", out _), "ScheduledTasks 应写入设置文件");
        // 只读派生属性本来就用 JsonIgnore 排除，这里确认没有重新出现
        Assert.False(document.RootElement.TryGetProperty("ChatModels", out _));
        Assert.False(document.RootElement.TryGetProperty("ActiveLive2DModel", out _));
    }
}

public sealed class FileTokenStoreTests
{
    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    [Fact]
    public void ReusesTokenForSamePath()
    {
        var root = TempDirectory.Create("soufflepet-token-tests");
        var file = Path.Combine(root, "a.png");
        File.WriteAllBytes(file, [1, 2, 3]);
        try
        {
            var clock = new FakeClock();
            var store = new FileTokenStore(clock, TimeSpan.FromMinutes(1));
            var first = store.RegisterFile(file, TimeSpan.FromHours(12));
            var second = store.RegisterFile(file, TimeSpan.FromHours(12));

            Assert.Equal(first, second);
            Assert.Equal(1, store.Count);
            Assert.Equal(1, store.PathCount);
        }
        finally
        {
            TempDirectory.Delete(root);
        }
    }

    [Fact]
    public void ExpiresTokensAndDropsPathCache()
    {
        var root = TempDirectory.Create("soufflepet-token-tests");
        var file = Path.Combine(root, "b.png");
        File.WriteAllBytes(file, [1]);
        try
        {
            var clock = new FakeClock();
            var store = new FileTokenStore(clock, TimeSpan.Zero);
            var token = store.RegisterFile(file, TimeSpan.FromMinutes(5));
            Assert.NotNull(store.Take(token));

            clock.Advance(TimeSpan.FromMinutes(6));
            Assert.Null(store.Take(token));

            // 过期后再登记同一路径应拿到新 token，而不是复用已失效的那个
            var refreshed = store.RegisterFile(file, TimeSpan.FromMinutes(5));
            Assert.NotEqual(token, refreshed);
            Assert.Equal(file, store.Take(refreshed)!.FilePath);
        }
        finally
        {
            TempDirectory.Delete(root);
        }
    }

    [Fact]
    public void ConsumesJsonTokensOnce()
    {
        var store = new FileTokenStore(new FakeClock(), TimeSpan.FromMinutes(1));
        var token = store.RegisterJson("{\"a\":1}", TimeSpan.FromMinutes(5));

        Assert.NotNull(store.Take(token));
        store.Consume(token);
        Assert.Null(store.Take(token));

        var file = Path.Combine(Path.GetTempPath(), $"soufflepet-token-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, "x");
        try
        {
            var fileToken = store.RegisterFile(file, TimeSpan.FromMinutes(5));
            store.Consume(fileToken);
            Assert.NotNull(store.Take(fileToken)); // 文件 token 可重复读
        }
        finally
        {
            try { File.Delete(file); } catch { /* ignore */ }
        }
    }
}

public sealed class PluginManifestTests
{
    [Fact]
    public void ParsesApprovalToolsAndValidatesThem()
    {
        var manifest = PluginManifest.Parse(
            """
            {
              "id": "demo",
              "assembly": "Demo.dll",
              "approvalTools": ["mouse_click", "keyboard_type"]
            }
            """);

        Assert.Equal(["mouse_click", "keyboard_type"], manifest.ApprovalTools);
        Assert.Null(manifest.Validate());
    }

    [Fact]
    public void RejectsBlankApprovalToolName()
    {
        var manifest = PluginManifest.Parse(
            """{"id":"demo","assembly":"Demo.dll","approvalTools":[" "] }""");

        Assert.Equal("approvalTools 中存在空工具名", manifest.Validate());
    }
}

public sealed class ShellHostNoticeTests
{
    [Fact]
    public void FallbackNoteGoesToFirstLineOnly()
    {
        // 首行是退出码，输出正文不能被追加的说明污染（模型可能对输出做机器解析）
        var text = "退出码 0\n输出：\n你好";

        Assert.Equal("退出码 0（Windows PowerShell：未找到 pwsh.exe）\n输出：\n你好",
            ChatTools.WithShellNote(text, "Windows PowerShell：未找到 pwsh.exe"));
    }

    [Fact]
    public void FallbackNoteKeepsCrlfLineEnding()
    {
        Assert.Equal("退出码 1（PowerShell 7）\r\n输出：\r\nx",
            ChatTools.WithShellNote("退出码 1\r\n输出：\r\nx", "PowerShell 7"));
    }

    [Fact]
    public void FallbackNoteAppendsToSingleLineResult()
    {
        Assert.Equal("命令超过 30 秒未结束，已终止。（PowerShell 7）",
            ChatTools.WithShellNote("命令超过 30 秒未结束，已终止。", "PowerShell 7"));
    }

    [Fact]
    public void MissingHostsMessageListsEveryHost()
    {
        Assert.Equal("未找到 pwsh.exe 或 powershell.exe：请安装 PowerShell 后重试。",
            ChatTools.MissingHostsMessage());
    }
}