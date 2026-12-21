// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

using System.IO.Compression;
using System.Text;

namespace SoufflePet.Core.Tests;

public sealed class DataBackupTests
{
    [Fact]
    public void ExportAndImport_RoundTripsWholeDataRoot()
    {
        var workspace = TempDirectory.Create("backup-roundtrip");
        try
        {
            var source = Path.Combine(workspace, "source");
            var target = Path.Combine(workspace, "target");
            var archive = Path.Combine(workspace, "backup.zip");

            Directory.CreateDirectory(Path.Combine(source, "sessions", "group", "s1"));
            File.WriteAllText(Path.Combine(source, "SoufflePet.json"), "{\"PetName\":\"桌宠\"}");
            File.WriteAllText(Path.Combine(source, "sessions", "group", "s1", "state.json"), "{\"title\":\"会话\"}");
            File.WriteAllText(Path.Combine(source, ".hidden"), "secret");

            DataBackup.Export(source, archive);

            Assert.True(File.Exists(archive));
            using (var zip = ZipFile.OpenRead(archive))
            {
                var names = zip.Entries.Select(entry => entry.FullName).ToList();
                Assert.Equal(3, names.Count);
                Assert.Contains(".souffle/SoufflePet.json", names);
                Assert.Contains(".souffle/sessions/group/s1/state.json", names);
                Assert.Contains(".souffle/.hidden", names);
                Assert.All(names, name => Assert.StartsWith(".souffle/", name));
            }

            Import(archive, target);

            Assert.Equal(
                "{\"PetName\":\"桌宠\"}",
                File.ReadAllText(Path.Combine(target, "SoufflePet.json")));
            Assert.Equal(
                "{\"title\":\"会话\"}",
                File.ReadAllText(Path.Combine(target, "sessions", "group", "s1", "state.json")));
            Assert.Equal("secret", File.ReadAllText(Path.Combine(target, ".hidden")));
            Assert.Empty(Directory.EnumerateDirectories(workspace, "target.import-*"));
            Assert.Empty(Directory.EnumerateDirectories(workspace, "target.pre-import-*"));
        }
        finally
        {
            TempDirectory.Delete(workspace);
        }
    }

    [Fact]
    public void Import_ReplacesExistingRootInsteadOfMerging()
    {
        var workspace = TempDirectory.Create("backup-replace");
        try
        {
            var source = Path.Combine(workspace, "source");
            var target = Path.Combine(workspace, "target");
            var archive = Path.Combine(workspace, "backup.zip");

            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "new.txt"), "new");
            DataBackup.Export(source, archive);

            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "old.txt"), "old");

            Import(archive, target);

            Assert.False(File.Exists(Path.Combine(target, "old.txt")));
            Assert.Equal("new", File.ReadAllText(Path.Combine(target, "new.txt")));
            Assert.Empty(Directory.EnumerateDirectories(workspace, "target.pre-import-*"));
        }
        finally
        {
            TempDirectory.Delete(workspace);
        }
    }

    [Fact]
    public void Export_RejectsDestinationInsideDataRoot()
    {
        var root = TempDirectory.Create("backup-inside");
        try
        {
            File.WriteAllText(Path.Combine(root, "data.txt"), "data");
            var destination = Path.Combine(root, "backup.zip");

            var error = Assert.Throws<ArgumentException>(() => DataBackup.Export(root, destination));

            Assert.Contains("数据目录内部", error.Message);
            Assert.False(File.Exists(destination));
        }
        finally
        {
            TempDirectory.Delete(root);
        }
    }

    [Fact]
    public void Export_RejectsEmptyDataRootAndPreservesExistingDestination()
    {
        var workspace = TempDirectory.Create("backup-empty-export");
        try
        {
            var root = Path.Combine(workspace, "source");
            Directory.CreateDirectory(root);
            var archive = Path.Combine(workspace, "backup.zip");
            File.WriteAllText(archive, "previous");

            var error = Assert.Throws<InvalidOperationException>(() => DataBackup.Export(root, archive));

            Assert.Contains("数据目录为空", error.Message);
            Assert.Equal("previous", File.ReadAllText(archive));
            Assert.Empty(Directory.EnumerateFiles(workspace, "backup.zip.tmp-*"));
        }
        finally
        {
            TempDirectory.Delete(workspace);
        }
    }

    [Fact]
    public void Export_FailureKeepsExistingDestinationAndCleansTempFile()
    {
        var workspace = TempDirectory.Create("backup-locked");
        try
        {
            var root = Path.Combine(workspace, "source");
            var archive = Path.Combine(workspace, "backup.zip");
            Directory.CreateDirectory(root);
            var locked = Path.Combine(root, "locked.dat");
            File.WriteAllText(locked, "locked");
            File.WriteAllText(archive, "previous");

            IOException? error;
            using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                error = Assert.Throws<IOException>(() => DataBackup.Export(root, archive));
            }

            Assert.NotNull(error);
            Assert.Equal("previous", File.ReadAllText(archive));
            Assert.Empty(Directory.EnumerateFiles(workspace, "backup.zip.tmp-*"));
        }
        finally
        {
            TempDirectory.Delete(workspace);
        }
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("/evil.txt")]
    [InlineData("C:/evil.txt")]
    [InlineData("a//b.txt")]
    public void PrepareImport_RejectsUnsafeOrForeignEntriesAndKeepsOldData(string suffix)
    {
        var workspace = TempDirectory.Create("backup-invalid");
        try
        {
            var archive = Path.Combine(workspace, "bad.zip");
            WriteZip(archive, (".souffle/" + suffix, "evil"));
            var target = Path.Combine(workspace, "target");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");

            Assert.Throws<InvalidDataException>(() => DataBackup.PrepareImport(archive, target));

            Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "keep.txt")));
            Assert.False(File.Exists(Path.Combine(workspace, "evil.txt")));
            Assert.Empty(Directory.EnumerateDirectories(workspace, "target.import-*"));
        }
        finally
        {
            TempDirectory.Delete(workspace);
        }
    }

    [Fact]
    public void PrepareImport_RejectsCorruptedEntryContentAndKeepsOldData()
    {
        var workspace = TempDirectory.Create("backup-corrupted-content");
        try
        {
            var archive = Path.Combine(workspace, "backup.zip");
            var target = Path.Combine(workspace, "target");
            var content = new string('A', 64 * 1024);
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry(".souffle/data.txt", CompressionLevel.Optimal);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(content);
            }

            Import(archive, target);
            Assert.Equal(content, File.ReadAllText(Path.Combine(target, "data.txt")));

            var bytes = File.ReadAllBytes(archive);
            var central = FindCentralDirectoryOffset(bytes);
            var compressedSize = BitConverter.ToInt32(bytes, central + 20);
            var localOffset = BitConverter.ToInt32(bytes, central + 42);
            var nameLength = BitConverter.ToUInt16(bytes, localOffset + 26);
            var extraLength = BitConverter.ToUInt16(bytes, localOffset + 28);
            var dataOffset = localOffset + 30 + nameLength + extraLength;
            bytes[dataOffset + compressedSize / 2] ^= 0x5A;
            File.WriteAllBytes(archive, bytes);

            var error = Assert.Throws<InvalidDataException>(() => DataBackup.PrepareImport(archive, target));

            Assert.Contains("备份条目无法解压", error.Message);
            Assert.Equal(content, File.ReadAllText(Path.Combine(target, "data.txt")));
            Assert.Empty(Directory.EnumerateDirectories(workspace, "target.import-*"));
        }
        finally
        {
            TempDirectory.Delete(workspace);
        }
    }

    [Fact]
    public void PrepareImport_RejectsEntriesOutsideSouffleRoot()
    {
        var workspace = TempDirectory.Create("backup-foreign");
        try
        {
            var archive = Path.Combine(workspace, "bad.zip");
            var target = Path.Combine(workspace, "target");
            WriteZip(archive, (".souffle/ok.txt", "ok"), ("other/evil.txt", "evil"));

            Assert.Throws<InvalidDataException>(() => DataBackup.PrepareImport(archive, target));
            Assert.Empty(Directory.EnumerateDirectories(workspace, "target.import-*"));
        }
        finally
        {
            TempDirectory.Delete(workspace);
        }
    }

    [Fact]
    public void PrepareImport_RejectsDuplicateEntriesCaseInsensitively()
    {
        var workspace = TempDirectory.Create("backup-duplicate");
        try
        {
            var archive = Path.Combine(workspace, "bad.zip");
            WriteZip(archive, (".souffle/config.json", "a"), (".souffle/Config.json", "b"));
            var target = Path.Combine(workspace, "target");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");

            Assert.Throws<InvalidDataException>(() => DataBackup.PrepareImport(archive, target));

            Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "keep.txt")));
        }
        finally
        {
            TempDirectory.Delete(workspace);
        }
    }

    [Fact]
    public void PrepareImport_RejectsEmptyArchiveAndFilePathConflict()
    {
        var workspace = TempDirectory.Create("backup-shape");
        try
        {
            var target = Path.Combine(workspace, "target");
            var empty = Path.Combine(workspace, "empty.zip");
            using (ZipFile.Open(empty, ZipArchiveMode.Create)) { }
            Assert.Throws<InvalidDataException>(() => DataBackup.PrepareImport(empty, target));

            var conflict = Path.Combine(workspace, "conflict.zip");
            WriteZip(conflict, (".souffle/a", "file"), (".souffle/a/b.txt", "nested"));
            Assert.Throws<InvalidDataException>(() => DataBackup.PrepareImport(conflict, target));
            Assert.Empty(Directory.EnumerateDirectories(workspace, "target.import-*"));
        }
        finally
        {
            TempDirectory.Delete(workspace);
        }
    }

    private static void Import(string archive, string target)
    {
        var prepared = DataBackup.PrepareImport(archive, target);
        DataBackup.ApplyPrepared(prepared, target);
    }

    private static int FindCentralDirectoryOffset(byte[] bytes)
    {
        for (var index = 0; index <= bytes.Length - 4; index++)
        {
            if (bytes[index] == 0x50 && bytes[index + 1] == 0x4B
                && bytes[index + 2] == 0x01 && bytes[index + 3] == 0x02)
                return index;
        }
        throw new InvalidOperationException("未找到 ZIP 中央目录");
    }

    private static void WriteZip(string path, params (string Name, string Content)[] entries)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = archive.CreateEntry(name);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
    }
}
