using System;
using System.IO;
using System.Linq;
using Emby.Server.Implementations.ScheduledTasks.Tasks;
using Xunit;

namespace Jellyfin.Server.Implementations.Tests.ScheduledTasks;

/// <summary>
/// Tests for <see cref="ServerBackupTask"/> file selection and retention logic.
/// </summary>
public sealed class ServerBackupTaskTests : IDisposable
{
    private readonly string _testRoot;
    private readonly string _configDir;
    private readonly string _dataDir;

    public ServerBackupTaskTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "jellyfin-serverbackup-tests-" + Guid.NewGuid().ToString("N"));
        _configDir = Path.Combine(_testRoot, "config");
        _dataDir = Path.Combine(_testRoot, "data");
        Directory.CreateDirectory(_configDir);
        Directory.CreateDirectory(_dataDir);
    }

    [Fact]
    public void EnumerateBackupSources_IncludesConfigFilesDatabaseAndStateFolders()
    {
        File.WriteAllText(Path.Combine(_configDir, "system.xml"), "<system/>");
        File.WriteAllText(Path.Combine(_configDir, "encoding.xml"), "<encoding/>");
        Directory.CreateDirectory(Path.Combine(_configDir, "users"));
        File.WriteAllText(Path.Combine(_configDir, "users", "admin.json"), "{}");
        File.WriteAllText(Path.Combine(_dataDir, "jellyfin.db"), "db");
        File.WriteAllText(Path.Combine(_dataDir, "jellyfin.db-wal"), "wal");
        File.WriteAllText(Path.Combine(_dataDir, "jellyfin.db-shm"), "shm");
        Directory.CreateDirectory(Path.Combine(_dataDir, "brand"));
        File.WriteAllText(Path.Combine(_dataDir, "brand", "login-background.png"), "png");

        var sources = ServerBackupTask.EnumerateBackupSources(_configDir, _dataDir);

        Assert.Contains(sources, s => s.RelativeDestination == Path.Combine("config", "system.xml"));
        Assert.Contains(sources, s => s.RelativeDestination == Path.Combine("config", "encoding.xml"));
        Assert.Contains(sources, s => s.RelativeDestination == Path.Combine("config", "users", "admin.json"));
        Assert.Contains(sources, s => s.RelativeDestination == Path.Combine("data", "jellyfin.db"));
        Assert.Contains(sources, s => s.RelativeDestination == Path.Combine("data", "jellyfin.db-wal"));
        Assert.Contains(sources, s => s.RelativeDestination == Path.Combine("data", "jellyfin.db-shm"));
        Assert.Contains(sources, s => s.RelativeDestination == Path.Combine("data", "brand", "login-background.png"));
        Assert.Equal(7, sources.Count);
    }

    [Fact]
    public void EnumerateBackupSources_MissingFilesAndFoldersAreSkippedGracefully()
    {
        File.WriteAllText(Path.Combine(_configDir, "system.xml"), "<system/>");

        var sources = ServerBackupTask.EnumerateBackupSources(_configDir, _dataDir);

        Assert.Single(sources);
        Assert.Equal(Path.Combine("config", "system.xml"), sources[0].RelativeDestination);
    }

    [Fact]
    public void EnumerateBackupSources_SkipsNonStateConfigFiles()
    {
        File.WriteAllText(Path.Combine(_configDir, "system.xml"), "<system/>");
        File.WriteAllText(Path.Combine(_configDir, "notes.txt"), "not backed up");
        Directory.CreateDirectory(Path.Combine(_configDir, "subfolder"));
        File.WriteAllText(Path.Combine(_configDir, "subfolder", "nested.xml"), "<nested/>");

        var sources = ServerBackupTask.EnumerateBackupSources(_configDir, _dataDir);

        var destinations = sources.Select(s => s.RelativeDestination).ToList();
        Assert.DoesNotContain(destinations, d => d!.EndsWith("notes.txt", StringComparison.Ordinal));
        Assert.DoesNotContain(destinations, d => d!.EndsWith("nested.xml", StringComparison.Ordinal));
    }

    [Fact]
    public void EnumerateBackupSources_MissingDirectoriesReturnsEmptyList()
    {
        var sources = ServerBackupTask.EnumerateBackupSources(
            Path.Combine(_testRoot, "does-not-exist"),
            Path.Combine(_testRoot, "also-does-not-exist"));

        Assert.Empty(sources);
    }

    [Fact]
    public void GetBackupsToDelete_KeepsNewestBackupsAndDeletesOlderOnes()
    {
        var backupRoot = Path.Combine(_testRoot, "backups");
        CreateBackupFolder(backupRoot, "20260101-000000");
        CreateBackupFolder(backupRoot, "20260102-000000");
        CreateBackupFolder(backupRoot, "20260103-000000");

        var toDelete = ServerBackupTask.GetBackupsToDelete(backupRoot, 2);

        Assert.Single(toDelete);
        Assert.Equal(Path.Combine(backupRoot, "server-20260101-000000"), toDelete[0]);
    }

    [Fact]
    public void GetBackupsToDelete_NoneDeletedWhenUnderLimit()
    {
        var backupRoot = Path.Combine(_testRoot, "backups");
        CreateBackupFolder(backupRoot, "20260101-000000");

        var toDelete = ServerBackupTask.GetBackupsToDelete(backupRoot, 10);

        Assert.Empty(toDelete);
    }

    [Fact]
    public void GetBackupsToDelete_IgnoresFoldersNotMatchingBackupScheme()
    {
        var backupRoot = Path.Combine(_testRoot, "backups");
        CreateBackupFolder(backupRoot, "20260101-000000");
        CreateBackupFolder(backupRoot, "jellyfin-backup-20260101000000");
        Directory.CreateDirectory(Path.Combine(backupRoot, "server-random-name"));
        Directory.CreateDirectory(Path.Combine(backupRoot, "server-991201-000000"));

        var toDelete = ServerBackupTask.GetBackupsToDelete(backupRoot, 1);

        Assert.Empty(toDelete);
    }

    [Fact]
    public void GetBackupsToDelete_MissingDirectoryReturnsEmptyList()
    {
        Assert.Empty(ServerBackupTask.GetBackupsToDelete(Path.Combine(_testRoot, "missing"), 10));
    }

    [Fact]
    public void TryParseBackupTimestamp_ParsesValidAndRejectsInvalidNames()
    {
        Assert.True(ServerBackupTask.TryParseBackupTimestamp("server-20260103-123456") is DateTime dt && dt.Year == 2026 && dt.Month == 1 && dt.Day == 3);
        Assert.Null(ServerBackupTask.TryParseBackupTimestamp("server-20260103-1234567"));
        Assert.Null(ServerBackupTask.TryParseBackupTimestamp("server-not-a-date"));
        Assert.Null(ServerBackupTask.TryParseBackupTimestamp("jellyfin-backup-2026"));
        Assert.Null(ServerBackupTask.TryParseBackupTimestamp(null));
    }

    private static void CreateBackupFolder(string backupRoot, string timestamp)
    {
        Directory.CreateDirectory(Path.Combine(backupRoot, "server-" + timestamp));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_testRoot, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
