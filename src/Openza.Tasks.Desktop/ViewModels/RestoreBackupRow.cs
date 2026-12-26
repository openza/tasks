using Openza.Tasks.Core.Services;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed record RestoreBackupRow
{
    public string? Heading { get; private init; }
    public BackupInfo? Local { get; private init; }
    public CloudBackupInfo? Cloud { get; private init; }
    public bool IsBackup => Heading is null;
    public bool IsEncrypted => string.Equals(Cloud?.EncryptionMode, CloudBackupEncryptionModes.Passphrase, StringComparison.OrdinalIgnoreCase);
    public string Source => Cloud is null ? "On this device" : "OneDrive";
    public string Date { get; private init; } = "";
    public string Reason { get; private init; } = "";
    public string Details { get; private init; } = "";
    public string? VersionNote { get; private init; }
    public bool HasVersionNote => VersionNote is not null;
    public string AccessibleName => Heading ?? string.Join(", ", new[] { Source, Date, Reason, Details, IsEncrypted ? "Passphrase encrypted" : null, VersionNote }
        .Where(part => !string.IsNullOrEmpty(part)));

    internal static RestoreBackupRow Group(string heading) => new() { Heading = heading };

    internal static RestoreBackupRow From(BackupInfo backup, string appVersion, DateTimeOffset now) =>
        Create(backup.CreatedAt, backup.Reason, backup.TaskCount, backup.ProjectCount, backup.SpaceCount, backup.SizeBytes,
            backup.IntegrityStatus, backup.HasMetadata ? backup.AppVersion : null, appVersion, now) with { Local = backup };

    internal static RestoreBackupRow From(CloudBackupInfo backup, string appVersion, DateTimeOffset now) =>
        Create(backup.CreatedAt, backup.Reason, backup.TaskCount, backup.ProjectCount, backup.SpaceCount, backup.DatabaseSizeBytes,
            backup.IntegrityStatus, backup.AppVersion, appVersion, now) with { Cloud = backup };

    internal static string RelativeDate(DateTimeOffset date, DateTimeOffset now)
    {
        var local = date.LocalDateTime;
        var days = (now.LocalDateTime.Date - local.Date).Days;
        return days switch
        {
            0 => $"Today {local:t}",
            1 => $"Yesterday {local:t}",
            >= 2 and <= 6 => $"{days} days ago {local:t}",
            _ => $"{local:g}",
        };
    }

    internal static string Counts(int? tasks, int? projects, int? spaces) =>
        string.Join(", ", new[] { Count(tasks, "task"), Count(projects, "project"), Count(spaces, "space") }
            .OfType<string>().DefaultIfEmpty("Counts unavailable"));

    private static string? Count(int? value, string noun) => value switch
    {
        1 => $"1 {noun}",
        int count => $"{count:N0} {noun}s",
        null => null,
    };

    private static RestoreBackupRow Create(
        DateTimeOffset created, string reason, int? tasks, int? projects, int? spaces, long bytes,
        string integrity, string? backupVersion, string appVersion, DateTimeOffset now)
    {
        var size = bytes switch
        {
            <= 0 => "Size unavailable",
            < 1024 * 1024 => $"{bytes / 1024d:0.#} KB",
            _ => $"{bytes / 1024d / 1024d:0.#} MB",
        };
        var integrityLabel = integrity switch
        {
            BackupIntegrityStatuses.Valid => "Integrity checked",
            BackupIntegrityStatuses.Invalid => "Integrity check failed",
            _ => "Integrity not checked",
        };
        return new()
        {
            Date = RelativeDate(created, now),
            Reason = reason switch
            {
                BackupReasons.Daily => "Daily",
                BackupReasons.Manual => "Manual",
                BackupReasons.PreRestore => "Before restore",
                BackupReasons.PreImport => "Before import",
                BackupReasons.PreMigration => "Before migration",
                BackupReasons.PrePairing => "Before connecting",
                BackupReasons.PreReplace => "Before replacing tasks",
                BackupReasons.Legacy => "Legacy",
                _ => "Backup",
            },
            Details = $"{Counts(tasks, projects, spaces)} · {size} · {integrityLabel}",
            VersionNote = Version.TryParse(backupVersion?.Split('-', '+')[0], out var previous)
                && Version.TryParse(appVersion.Split('-', '+')[0], out var current) && previous < current
                    ? $"Made with an older app version ({backupVersion})" : null,
        };
    }
}
