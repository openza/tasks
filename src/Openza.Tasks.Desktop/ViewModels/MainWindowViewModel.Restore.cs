using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Services;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private IReadOnlyList<RestoreBackupRow> _restoreBackups = [];
    private RestoreBackupRow? _selectedRestoreBackup;

    public IReadOnlyList<RestoreBackupRow> RestoreBackups => _restoreBackups;

    public RestoreBackupRow? SelectedRestoreBackup
    {
        get => _selectedRestoreBackup;
        set
        {
            if (ReferenceEquals(_selectedRestoreBackup, value)) return;
            _selectedRestoreBackup = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanManageSelectedRestorePoint));
        }
    }

    /// <summary>What the last successful restore did and what the user must reconnect.</summary>
    public RestoreResult? LastRestore { get; private set; }

    public bool CanManageSelectedRestorePoint => SelectedRestoreBackup?.Local is not null;

    private void RebuildRestoreBackups()
    {
        var selected = SelectedRestoreBackup;
        var now = DateTimeOffset.Now;
        var rows = new List<RestoreBackupRow> { RestoreBackupRow.Group("On this device") };
        rows.AddRange(RestorePoints.Select(point => RestoreBackupRow.From(point.Backup, AppVersion, now)));
        if (RestorePoints.Count == 0)
            rows.Add(RestoreBackupRow.Group("No local restore points."));
        rows.Add(RestoreBackupRow.Group("OneDrive"));
        rows.AddRange(CloudBackups.Select(backup => RestoreBackupRow.From(backup, AppVersion, now)));
        if (CloudBackups.Count == 0)
            rows.Add(RestoreBackupRow.Group(HasOneDriveAccount ? "No OneDrive backups listed." : "Connect a OneDrive account to see backups."));
        _restoreBackups = rows;
        OnPropertyChanged(nameof(RestoreBackups));
        SelectedRestoreBackup = rows.FirstOrDefault(row =>
            (selected?.Local is { } local && row.Local?.Path == local.Path)
            || (selected?.Cloud is { } cloud && row.Cloud?.BackupId == cloud.BackupId))
            ?? rows.FirstOrDefault(row => row.IsBackup);
    }

    public async Task<string> DescribeRestoreAsync(BackupInfo? local = null, CloudBackupInfo? cloud = null, string? file = null)
    {
        static async Task<(int? Tasks, int? Projects, int? Spaces)> ReadCountsAsync(string? path)
        {
            if (string.IsNullOrEmpty(path))
                return default;
            try { return await Task.Run(() => BackupService.ReadDatabaseCountsAsync(path)); }
            catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
            {
                return default;
            }
        }

        var now = DateTimeOffset.Now;
        var (tasks, projects, spaces) = cloud is not null
            ? (cloud.TaskCount, cloud.ProjectCount, cloud.SpaceCount)
            : local?.TaskCount is not null
                ? (local.TaskCount, local.ProjectCount, local.SpaceCount)
                : await ReadCountsAsync(local?.Path ?? file);
        var (currentTasks, currentProjects, currentSpaces) = await ReadCountsAsync(_backupService.Value?.DatabasePath);
        var snapshot = cloud is not null ? $"OneDrive backup from {RestoreBackupRow.RelativeDate(cloud.CreatedAt, now)}"
            : local is not null ? $"Restore point from {RestoreBackupRow.RelativeDate(local.CreatedAt, now)}"
            : $"Backup file {Path.GetFileName(file)}";
        var fileDate = File.Exists(file)
            ? $"\nFile last modified: {RestoreBackupRow.RelativeDate(File.GetLastWriteTime(file!), now)}."
            : "";

        var safetyPoint = File.Exists(_backupService.Value?.DatabasePath) ? " Openza creates a local safety restore point first." : "";
        return $"{snapshot}: {RestoreBackupRow.Counts(tasks, projects, spaces)}.{fileDate}\n"
            + $"Your data now: {RestoreBackupRow.Counts(currentTasks, currentProjects, currentSpaces)}.\n\n"
            + $"Changes made since the backup will be replaced.{safetyPoint}\n\n"
            + "This does not roll back Personal Cloud or connected apps. Disconnect Personal Cloud before restoring. "
            + "Sign-ins are not restored; you may need to reconnect apps. "
            + "A backup from another computer restores its data, but not its Personal Cloud connection.";
    }
}
