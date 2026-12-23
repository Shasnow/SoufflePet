// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>文件检查点：按轮快照、整轮/单文件回滚与保留数量。</summary>
public sealed class SessionCheckpointTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 10, 0, 0, TimeSpan.FromHours(8));

    private readonly string _root = TempDirectory.Create("soufflepet-checkpoint-tests");
    private readonly string _session;
    private readonly string _workspace;

    public SessionCheckpointTests()
    {
        _session = Path.Combine(_root, "session");
        _workspace = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(_session);
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose() => TempDirectory.Delete(_root);

    private TurnCheckpoint NewTurn(DateTimeOffset at) => new(_session, at);

    private static string Write(string path, string text)
    {
        File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    [Fact]
    public void RestoreLatestUndoesOnlyLastTurn()
    {
        var file = Write(Path.Combine(_workspace, "a.txt"), "v1");

        var first = NewTurn(Start);
        first.Record(file);
        Write(file, "v2");

        var second = NewTurn(Start.AddMinutes(1));
        second.Record(file);
        Write(file, "v3");

        var result = SessionCheckpoints.Restore(_session, null, null, CancellationToken.None);

        Assert.Equal(second.Id, result.CheckpointId);
        Assert.Equal("v2", File.ReadAllText(file));
        Assert.Single(result.Restored);
        Assert.Empty(result.Deleted);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public void RestoreOlderCheckpointUndoesAllLaterTurns()
    {
        var file = Write(Path.Combine(_workspace, "a.txt"), "v1");

        var first = NewTurn(Start);
        first.Record(file);
        Write(file, "v2");

        var second = NewTurn(Start.AddMinutes(1));
        second.Record(file);
        Write(file, "v3");

        var third = NewTurn(Start.AddMinutes(2));
        third.Record(file);
        Write(file, "v4");

        var result = SessionCheckpoints.Restore(_session, first.Id, null, CancellationToken.None);

        Assert.Equal(first.Id, result.CheckpointId);
        Assert.Equal("v1", File.ReadAllText(file));
    }

    [Fact]
    public void RestoreDeletesFilesCreatedAfterCheckpoint()
    {
        var file = Path.Combine(_workspace, "created.txt");

        var turn = NewTurn(Start);
        turn.Record(file); // 此时文件还不存在
        Write(file, "new");

        var result = SessionCheckpoints.Restore(_session, null, null, CancellationToken.None);

        Assert.False(File.Exists(file));
        Assert.Single(result.Deleted);
        Assert.Empty(result.Restored);
    }

    [Fact]
    public void RestorePreservesOriginalBytesAndEncoding()
    {
        var file = Path.Combine(_workspace, "utf16.txt");
        var original = new byte[] { 0xFF, 0xFE }
            .Concat(Encoding.Unicode.GetBytes("原内容"))
            .ToArray();

        File.WriteAllBytes(file, original);
        var turn = NewTurn(Start);
        turn.Record(file);
        File.WriteAllText(file, "changed", Encoding.Unicode);

        SessionCheckpoints.Restore(_session, null, null, CancellationToken.None);

        Assert.Equal(original, File.ReadAllBytes(file));
    }

    [Fact]
    public void SingleFileRestoreOnlyTouchesThatFile()
    {
        var a = Write(Path.Combine(_workspace, "a.txt"), "a1");
        var b = Write(Path.Combine(_workspace, "b.txt"), "b1");

        var turn = NewTurn(Start);
        turn.Record(a);
        turn.Record(b);
        Write(a, "a2");
        Write(b, "b2");

        var result = SessionCheckpoints.Restore(_session, turn.Id, a, CancellationToken.None);

        Assert.Equal("a1", File.ReadAllText(a));
        Assert.Equal("b2", File.ReadAllText(b));
        Assert.Single(result.Restored);
    }

    [Fact]
    public void SingleFileRestoreUndoesAllLaterTurnsForThatFile()
    {
        var a = Write(Path.Combine(_workspace, "a.txt"), "a1");
        var b = Write(Path.Combine(_workspace, "b.txt"), "b1");

        var first = NewTurn(Start);
        first.Record(a);
        first.Record(b);
        Write(a, "a2");
        Write(b, "b2");

        var second = NewTurn(Start.AddMinutes(1));
        second.Record(a);
        Write(a, "a3");

        var result = SessionCheckpoints.Restore(_session, first.Id, a, CancellationToken.None);

        Assert.Equal("a1", File.ReadAllText(a));
        Assert.Equal("b2", File.ReadAllText(b));
        Assert.Single(result.Restored);
    }

    [Fact]
    public void SingleFileRestoreUnknownPathIsNoOp()
    {
        var a = Write(Path.Combine(_workspace, "a.txt"), "a1");
        var b = Write(Path.Combine(_workspace, "b.txt"), "b1");

        var turn = NewTurn(Start);
        turn.Record(a);
        Write(a, "a2");

        var result = SessionCheckpoints.Restore(_session, turn.Id, b, CancellationToken.None);

        Assert.Null(result.CheckpointId);
        Assert.Contains("没有改动记录", result.SkippedReason);
        Assert.Equal("b1", File.ReadAllText(b));
    }

    [Fact]
    public void FormatListCapsCheckpointsAndFiles()
    {
        var file = Write(Path.Combine(_workspace, "a.txt"), "v0");
        for (var index = 0; index < 10; index++)
        {
            var turn = NewTurn(Start.AddMinutes(index));
            turn.Record(file);
            Write(file, $"v{index + 1}");
        }

        // 最新一轮记录 6 个文件：列表只展示前 5 个
        var newest = NewTurn(Start.AddMinutes(20));
        for (var index = 0; index < 6; index++)
            newest.Record(Write(Path.Combine(_workspace, $"n{index}.txt"), "x"));

        var text = SessionCheckpoints.FormatList(SessionCheckpoints.Load(_session));

        Assert.Contains("另有 1 个文件", text);
        Assert.Contains("另有 1 个更早的检查点", text);
    }

    [Fact]
    public void FormatRestoreReportsCountsOnly()
    {
        var a = Write(Path.Combine(_workspace, "a.txt"), "a1");
        var created = Path.Combine(_workspace, "created.txt");

        var turn = NewTurn(Start);
        turn.Record(a);
        turn.Record(created);
        Write(a, "a2");
        Write(created, "new");

        var result = SessionCheckpoints.Restore(_session, null, null, CancellationToken.None);
        var text = SessionCheckpoints.FormatRestore(result, null);

        Assert.True(result.Changed);
        Assert.Contains("还原 1 个文件，删除 1 个文件", text);
        Assert.DoesNotContain(a, text);
        Assert.DoesNotContain(created, text);
    }

    [Fact]
    public void RetentionKeepsNewestFiftyCheckpoints()
    {
        var file = Write(Path.Combine(_workspace, "a.txt"), "v0");
        var ids = new List<string>();

        for (var index = 0; index < 55; index++)
        {
            var turn = NewTurn(Start.AddMinutes(index));
            turn.Record(file);
            ids.Add(turn.Id!);
            Write(file, $"v{index + 1}");
        }

        var checkpoints = SessionCheckpoints.Load(_session);

        Assert.Equal(SessionCheckpoints.MaxRetained, checkpoints.Count);
        Assert.Equal(ids[^1], checkpoints[0].Id);
        Assert.All(ids.Take(5), removed => Assert.DoesNotContain(checkpoints, item => item.Id == removed));
        Assert.All(ids.Skip(5), kept => Assert.Contains(checkpoints, item => item.Id == kept));
    }

    [Fact]
    public void TurnCheckpointStartsWithTurnTimeAndNoFiles()
    {
        var turnTime = Start.AddSeconds(1);
        var turn = new TurnCheckpoint(_session, turnTime);

        Assert.NotNull(turn.Id);
        var stored = Assert.Single(SessionCheckpoints.Load(_session));
        Assert.Equal(turnTime, stored.Manifest.TurnTime);
        Assert.Empty(stored.Manifest.Files);
        Assert.Equal(stored.Id, SessionCheckpoints.FindByTurnTime(_session, turnTime)!.Id);
    }

    [Fact]
    public void TurnCheckpointRecordsContextPolicyAtStart()
    {
        var turn = new TurnCheckpoint(_session, Start.AddSeconds(1),
            contextPolicy: new ContextPolicy(StartTurn: 3, SummaryCoversThroughTurn: 7), contextInputTokens: 1234);

        Assert.NotNull(turn.Id);
        var stored = Assert.Single(SessionCheckpoints.Load(_session));
        Assert.Equal(3, stored.Manifest.ContextPolicy!.StartTurn);
        Assert.Equal(7, stored.Manifest.ContextPolicy.SummaryCoversThroughTurn);
        Assert.Equal(1234, stored.Manifest.ContextInputTokens);
    }

    [Fact]
    public void UnknownCheckpointReturnsReadableError()
    {
        var file = Write(Path.Combine(_workspace, "a.txt"), "v1");
        var turn = NewTurn(Start);
        turn.Record(file);

        var result = SessionCheckpoints.Restore(_session, "not-exist", null, CancellationToken.None);

        Assert.Null(result.CheckpointId);
        Assert.Contains("没有找到", result.SkippedReason);
    }

    [Fact]
    public void EmptySessionReturnsReadableError()
    {
        var result = SessionCheckpoints.Restore(_session, null, null, CancellationToken.None);

        Assert.Null(result.CheckpointId);
        Assert.Contains("还没有", result.SkippedReason);
        Assert.Equal(
            "当前会话还没有检查点：开始一轮对话后才会生成。",
            SessionCheckpoints.FormatList(SessionCheckpoints.Load(_session)));
    }

    [Fact]
    public void DropFromTurnTimeKeepsOnlyEarlierCheckpoints()
    {
        var ids = new List<string>();
        for (var index = 0; index < 4; index++)
            ids.Add(NewTurn(Start.AddMinutes(index)).Id!);

        // 回滚到第 3 轮之前：该轮及之后（第 3、4 轮）的检查点都该被删掉
        SessionCheckpoints.DropFromTurnTime(_session, Start.AddMinutes(2));

        var remaining = SessionCheckpoints.Load(_session);
        Assert.Equal(2, remaining.Count);
        Assert.DoesNotContain(remaining, item => item.Id == ids[2]);
        Assert.DoesNotContain(remaining, item => item.Id == ids[3]);
        Assert.Contains(remaining, item => item.Id == ids[1]);
        // 目录也要真的删掉，而不只是从列表里过滤
        var directories = Directory
            .EnumerateDirectories(Path.Combine(_session, SessionCheckpoints.RootDirectoryName))
            .Select(Path.GetFileName)
            .ToList();
        Assert.DoesNotContain(ids[2], directories);
        Assert.DoesNotContain(ids[3], directories);
    }

    [Fact]
    public void DropFromTurnTimeLeavesLegacyCheckpointsWithoutTurnTime()
    {
        var legacy = Path.Combine(_session, SessionCheckpoints.RootDirectoryName, "20200101-000000-000-legacy");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, SessionCheckpoints.ManifestFileName),
            """{"Id":"20200101-000000-000-legacy","Files":[]}""");
        var current = NewTurn(Start);

        SessionCheckpoints.DropFromTurnTime(_session, Start);

        var remaining = SessionCheckpoints.Load(_session);
        Assert.DoesNotContain(remaining, item => item.Id == current.Id);
        Assert.Contains(remaining, item => item.Id == "20200101-000000-000-legacy");
    }
}
