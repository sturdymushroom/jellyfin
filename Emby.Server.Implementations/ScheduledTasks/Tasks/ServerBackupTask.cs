using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Emby.Server.Implementations.ScheduledTasks.Tasks;

/// <summary>
/// Scheduled task that backs up the server state (configuration, database and associated state files)
/// to a timestamped folder under the server's backup directory.
/// </summary>
public class ServerBackupTask : IScheduledTask
{
    /// <summary>
    /// The number of backups to retain. Older backups are deleted after each successful run.
    /// </summary>
    public const int DefaultRetentionCount = 10;

    private const string BackupFolderPrefix = "server-";

    private readonly ILogger<ServerBackupTask> _logger;
    private readonly IApplicationPaths _applicationPaths;

    /// <summary>
    /// Initializes a new instance of the <see cref="ServerBackupTask"/> class.
    /// </summary>
    /// <param name="logger">Instance of the <see cref="ILogger{ServerBackupTask}"/> interface.</param>
    /// <param name="applicationPaths">Instance of the <see cref="IApplicationPaths"/> interface.</param>
    public ServerBackupTask(
        ILogger<ServerBackupTask> logger,
        IApplicationPaths applicationPaths)
    {
        _logger = logger;
        _applicationPaths = applicationPaths;
    }

    /// <inheritdoc />
    public string Name => "Server Backup";

    /// <inheritdoc />
    public string Description => "Backs up the server state (configuration, database and user data) to a timestamped folder.";

    /// <inheritdoc />
    public string Category => "Maintenance";

    /// <inheritdoc />
    public string Key => "ServerBackupTask";

    /// <inheritdoc />
    public bool IsHidden => false;

    /// <inheritdoc />
    public bool IsEnabled => true;

    /// <inheritdoc />
    public bool IsLogged => true;

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.IntervalTrigger,
            IntervalTicks = TimeSpan.FromHours(24).Ticks
        };
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var backupRoot = Path.Combine(_applicationPaths.DataPath, "backups");
        try
        {
            Directory.CreateDirectory(backupRoot);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Cannot create backup directory {BackupRoot}. Server backup aborted.", backupRoot);
            return;
        }

        var sources = EnumerateBackupSources(_applicationPaths.ConfigurationDirectoryPath, _applicationPaths.DataPath);
        var backupFolder = Path.Combine(backupRoot, BackupFolderPrefix + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));

        try
        {
            Directory.CreateDirectory(backupFolder);

            // The database files must be copied back-to-back in a single pass so that the
            // resulting jellyfin.db/-wal/-shm triple forms a consistent snapshot.
            var dbFiles = sources.Where(s => Path.GetFileName(s.Source).StartsWith("jellyfin.db", StringComparison.Ordinal)).ToArray();
            var otherFiles = sources.Except(dbFiles).ToArray();

            var total = sources.Count;
            var done = 0;
            foreach (var file in otherFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CopyFile(backupFolder, file);
                done++;
                progress.Report(100d * done / total);
            }

            foreach (var file in dbFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CopyFile(backupFolder, file);
                done++;
                progress.Report(100d * done / total);
            }
        }
        catch (OperationCanceledException)
        {
            TryDeleteDirectory(backupFolder);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Server backup failed while writing to {BackupFolder}. Removing partial backup.", backupFolder);
            TryDeleteDirectory(backupFolder);
            return;
        }

        ApplyRetention(backupRoot, DefaultRetentionCount);
        _logger.LogInformation("Server backup completed in {BackupFolder}", backupFolder);
        progress.Report(100);
    }

    /// <summary>
    /// Enumerates the source files that make up a server backup, together with their relative
    /// destination path inside the backup folder.
    /// </summary>
    /// <param name="configurationDirectoryPath">The server configuration directory (contains system.xml, encoding.xml, users/...).</param>
    /// <param name="dataDirectoryPath">The server data directory (contains jellyfin.db and state subfolders).</param>
    /// <returns>A list of source/relative-destination file tuples.</returns>
    public static List<(string Source, string RelativeDestination)> EnumerateBackupSources(string configurationDirectoryPath, string dataDirectoryPath)
    {
        var result = new List<(string, string)>();

        // Configuration files: *.xml and *.json in the top-level configuration directory.
        if (Directory.Exists(configurationDirectoryPath))
        {
            foreach (var pattern in new[] { "*.xml", "*.json" })
            {
                foreach (var file in Directory.EnumerateFiles(configurationDirectoryPath, pattern, SearchOption.TopDirectoryOnly))
                {
                    result.Add((file, Path.Combine("config", Path.GetFileName(file))));
                }
            }

            result.AddRange(CopyDirectoryRelative(
                Path.Combine(configurationDirectoryPath, "users"),
                "config/users"));
        }

        if (Directory.Exists(dataDirectoryPath))
        {
            foreach (var name in new[] { "jellyfin.db", "jellyfin.db-shm", "jellyfin.db-wal" })
            {
                var dbFile = Path.Combine(dataDirectoryPath, name);
                if (File.Exists(dbFile))
                {
                    result.Add((dbFile, Path.Combine("data", name)));
                }
            }

            foreach (var subFolder in new[] { "users", "brand" })
            {
                result.AddRange(CopyDirectoryRelative(
                    Path.Combine(dataDirectoryPath, subFolder),
                    Path.Combine("data", subFolder)));
            }
        }

        return result;
    }

    /// <summary>
    /// Computes the list of backup folders to delete, keeping only the newest <paramref name="keepCount"/>
    /// backups. Backups are identified by folders named <c>server-yyyyMMdd-HHmmss</c>; folders that do not
    /// match the naming scheme are left untouched.
    /// </summary>
    /// <param name="backupRoot">The directory containing the backup folders.</param>
    /// <param name="keepCount">The number of backups to retain.</param>
    /// <returns>The full paths of the backup folders to delete, oldest first.</returns>
    public static List<string> GetBackupsToDelete(string backupRoot, int keepCount)
    {
        if (!Directory.Exists(backupRoot))
        {
            return [];
        }

        var backups = Directory.EnumerateDirectories(backupRoot, BackupFolderPrefix + "*")
            .Select(d => (Path: d, Timestamp: TryParseBackupTimestamp(Path.GetFileName(d))))
            .Where(b => b.Timestamp is not null)
            .OrderByDescending(b => b.Timestamp)
            .ToArray();

        return backups.Skip(Math.Max(keepCount, 0)).Select(b => b.Path).ToList();
    }

    /// <summary>
    /// Parses a backup folder name of the form <c>server-yyyyMMdd-HHmmss</c> into its timestamp.
    /// </summary>
    /// <param name="folderName">The folder name to parse.</param>
    /// <returns>The parsed timestamp, or null when the name does not match the scheme.</returns>
    public static DateTime? TryParseBackupTimestamp(string? folderName)
    {
        if (string.IsNullOrEmpty(folderName)
            || !folderName.StartsWith(BackupFolderPrefix, StringComparison.Ordinal)
            || folderName.Length != BackupFolderPrefix.Length + 15) // 8 date + 1 dash + 6 time chars
        {
            return null;
        }

        return DateTime.TryParseExact(
            folderName.AsSpan(BackupFolderPrefix.Length),
            "yyyyMMdd-HHmmss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var timestamp) ? timestamp : null;
    }

    private static IEnumerable<(string Source, string RelativeDestination)> CopyDirectoryRelative(string sourceDirectory, string relativeDestinationPrefix)
    {
        if (!Directory.Exists(sourceDirectory))
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDirectory, file);
            yield return (file, Path.Combine(relativeDestinationPrefix, relative));
        }
    }

    private void CopyFile(string backupFolder, (string Source, string RelativeDestination) file)
    {
        var destination = Path.Combine(backupFolder, file.RelativeDestination);
        var destinationDirectory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(destinationDirectory);
        File.Copy(file.Source, destination, overwrite: true);
    }

    private void ApplyRetention(string backupRoot, int keepCount)
    {
        try
        {
            foreach (var backupFolder in GetBackupsToDelete(backupRoot, keepCount))
            {
                _logger.LogInformation("Deleting old server backup {BackupFolder}", backupFolder);
                TryDeleteDirectory(backupFolder);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to apply backup retention to {BackupRoot}", backupRoot);
        }
    }

    [SuppressMessage("Performance", "CA1849:Call async methods when in a async method", Justification = "Deletion of directories on best effort.")]
    private void TryDeleteDirectory(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath))
            {
                Directory.Delete(directoryPath, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not delete directory {DirectoryPath}", directoryPath);
        }
    }
}
