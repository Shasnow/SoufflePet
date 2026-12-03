// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System;
using System.IO;
using Xunit;

namespace SoufflePet.Core.Tests;

/// <summary>技能删除：只允许删除扫描目录内的技能，目录型与单文件型都要能正确清理。</summary>
public sealed class SkillServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "soufflepet-skill-tests", Guid.NewGuid().ToString("N"));

    public SkillServiceTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // 清理失败不影响断言结果
        }
    }

    [Fact]
    public void UninstallDeletesSkillDirectory()
    {
        using var workspace = WorkspaceContext.Enter(_root);
        var directory = Path.Combine(_root, ".agents", "skills", "demo");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "SKILL.md"),
            "---\nname: demo-delete-test\ndescription: test\n---\nbody");

        var service = new SkillService(new SouffleSettings());
        var skill = Assert.Single(service.Discover(), item => item.Name == "demo-delete-test");

        var result = service.Uninstall(skill);

        Assert.True(result.Success);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void UninstallDeletesSingleMarkdownFile()
    {
        using var workspace = WorkspaceContext.Enter(_root);
        var file = Path.Combine(_root, ".agents", "skills", "single.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "---\nname: single-delete-test\n---\nbody");

        var service = new SkillService(new SouffleSettings());
        var skill = Assert.Single(service.Discover(), item => item.Name == "single-delete-test");

        var result = service.Uninstall(skill);

        Assert.True(result.Success);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void UninstallRejectsSkillOutsideSearchDirectories()
    {
        using var workspace = WorkspaceContext.Enter(_root);
        var outside = Path.Combine(_root, "outside.md");
        File.WriteAllText(outside, "---\nname: outside-delete-test\n---\nbody");

        var service = new SkillService(new SouffleSettings());
        var result = service.Uninstall(new SkillInfo("outside-delete-test", string.Empty, string.Empty, outside));

        Assert.False(result.Success);
        Assert.True(File.Exists(outside));
    }
}
