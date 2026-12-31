using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Core.Services;

public sealed class BackupService(
    string databasePath,
    string backupDirectory,
    BackupRetentionPolicy? retentionPolicy = null,
    BackupContext? context = null,
    Func<IDisposable>? databaseReplacementLeaseFactory = null,
    Func<bool>? personalCloudConnected = null,
    Action<string>? retentionDeleteFile = null,
    Action<string>? retentionCleanupDiagnostic = null)
{
    private static readonly JsonSerializerOptions MetadataJsonOptions = new() { WriteIndented = true };
    private static readonly string[] SqliteFileSuffixes = ["", "-journal", "-wal", "-shm"];

    private sealed record PersonalCloudRestoreState(
        HashSet<string> InstanceIds,
        HashSet<(string InstanceId, string DeviceId)> Identities);

    public string DatabasePath { get; } = databasePath;
    public string BackupDirectory { get; } = backupDirectory;
    public BackupRetentionPolicy RetentionPolicy { get; } = retentionPolicy ?? BackupRetentionPolicy.Default;
    public BackupContext Context { get; } = context ?? BackupContext.Unknown;
    private Func<IDisposable>? DatabaseReplacementLeaseFactory { get; } = databaseReplacementLeaseFactory;
    internal IDisposable? AcquireDatabaseReplacementLease() => DatabaseReplacementLeaseFactory?.Invoke();
    private Func<bool>? PersonalCloudConnected { get; } = personalCloudConnected;
    private Action<string> RetentionDeleteFile { get; } = retentionDeleteFile ?? File.Delete;
    private Action<string> RetentionCleanupDiagnostic { get; } = retentionCleanupDiagnostic ??
        (message => Trace.TraceWarning("{0}", message));

    public Task<string> CreateBackupAsync(CancellationToken cancellationToken = default) =>
        CreateBackupAsync(BackupReasons.Manual, cancellationToken);

    public async Task<string> CreateBackupAsync(string reason, CancellationToken cancellationToken = default, string? note = null)
    {
        return await CreateBackupAsync(reason, pruneAfterCreate: true, cancellationToken, note).ConfigureAwait(false);
    }

    private async Task<string> CreateBackupAsync(string reason, bool pruneAfterCreate, CancellationToken cancellationToken, string? note = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureBackupStoragePermissions();
        var backupPath = CreateUniqueBackupPath(BackupDirectory);
        await CopyDatabaseOnlineAsync(DatabasePath, backupPath, overwrite: false, cancellationToken).ConfigureAwait(false);
        await WriteMetadataAsync(backupPath, reason, DateTimeOffset.Now, cancellationToken, note).ConfigureAwait(false);
        if (pruneAfterCreate)
        {
            PruneOldBackups();
        }

        return backupPath;
    }

    /// <summary>
    /// Saves this computer's tasks before it pairs with a Personal Cloud, so nothing the pairing changes is lost.
    /// Returns null when there is nothing to keep. Throws when the copy cannot be made or checked; pairing must
    /// then not go ahead.
    /// </summary>
    public Task<string?> CreatePrePairingBackupAsync(CancellationToken cancellationToken = default) =>
        CreatePrePairingBackupAsync("Tasks on this computer before it paired with Personal Cloud", cancellationToken);

    /// <summary>
    /// Saves this computer's tasks just before the user's choice about them is applied. Kept like the copy made
    /// before pairing, because tasks edited after pairing are only in this one.
    /// </summary>
    public Task<string?> CreatePrePairingChoiceBackupAsync(CancellationToken cancellationToken = default) =>
        CreatePrePairingBackupAsync("Tasks on this computer before choosing what to do with them after pairing", cancellationToken);

    /// <summary>
    /// Saves this computer's tasks just before "Replace this computer's tasks" replaces them with the Personal
    /// Cloud's. Kept until the user deletes it, like the copy made before pairing.
    /// </summary>
    /// <summary>
    /// The copy saved before "Replace this computer's tasks". Unlike the pairing copy it is saved even for a database
    /// that looks fresh, so the restore point the app names afterwards always exists.
    /// </summary>
    public async Task<string> CreatePreReplaceBackupAsync(CancellationToken cancellationToken = default) =>
        (await CreatePrePairingBackupAsync("Tasks on this computer before they were replaced with the Personal Cloud's", cancellationToken,
            BackupReasons.PreReplace, skipFresh: false).ConfigureAwait(false))!;

    private async Task<string?> CreatePrePairingBackupAsync(string note, CancellationToken cancellationToken, string reason = BackupReasons.PrePairing,
        bool skipFresh = true)
    {
        if (skipFresh && await IsCurrentDatabaseFreshAsync(cancellationToken).ConfigureAwait(false)) return null;
        var path = await CreateBackupAsync(reason, cancellationToken, note).ConfigureAwait(false);
        if (ReadMetadata(path)?.IntegrityStatus != BackupIntegrityStatuses.Valid)
        {
            await DeleteBackupAsync(path, CancellationToken.None).ConfigureAwait(false);
            throw new IOException("The copy of this computer's tasks could not be checked.");
        }
        return path;
    }

    public IReadOnlyList<string> ListBackups()
        => ListBackups(ensureStoragePermissions: true);

    private IReadOnlyList<string> ListBackups(bool ensureStoragePermissions)
    {
        if (ensureStoragePermissions)
        {
            EnsureBackupStoragePermissions();
        }
        if (!Directory.Exists(BackupDirectory))
        {
            return [];
        }

        return Directory.GetFiles(BackupDirectory, "*.db")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToList();
    }

    public IReadOnlyList<BackupInfo> ListBackupInfo() => ListBackupInfo(ensureStoragePermissions: true);

    public IReadOnlyList<BackupInfo> ListBackupInfo(bool ensureStoragePermissions)
    {
        return ListBackups(ensureStoragePermissions)
            .Select(ReadBackupInfo)
            .OrderByDescending(info => info.CreatedAt)
            .ToList();
    }

    public async Task<int> MigrateLegacyBackupsAsync(string legacyDirectory, CancellationToken cancellationToken = default)
    {
        return await MigrateLegacyBackupsAsync([legacyDirectory], cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> MigrateLegacyBackupsAsync(IEnumerable<string> legacyDirectories, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureBackupStoragePermissions();
        var knownHashes = new HashSet<string>(
            ListBackups().Select(path => ComputeFileHash(path)),
            StringComparer.OrdinalIgnoreCase);
        var copied = 0;
        foreach (var legacyDirectory in legacyDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(legacyDirectory) || IsSameDirectory(legacyDirectory, BackupDirectory))
            {
                continue;
            }

            foreach (var sourcePath in Directory.GetFiles(legacyDirectory, "*.db"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryValidateSqliteFile(sourcePath, out _))
                {
                    continue;
                }

                var hash = ComputeFileHash(sourcePath);
                if (!knownHashes.Add(hash))
                {
                    continue;
                }

                var destinationPath = CreateUniqueBackupPath(BackupDirectory, Path.GetFileName(sourcePath));
                File.Copy(sourcePath, destinationPath, overwrite: false);
                PrivateFilePermissions.EnsureFile(destinationPath);
                if (!TryCopyMetadata(sourcePath, destinationPath))
                {
                    var createdAt = new DateTimeOffset(File.GetLastWriteTime(destinationPath));
                    await WriteMetadataAsync(destinationPath, BackupReasons.Legacy, createdAt, cancellationToken).ConfigureAwait(false);
                }

                copied++;
            }
        }

        PruneOldBackups();
        return copied;
    }

    public async Task<BackupInfo?> FindLatestRestorableBackupAsync(CancellationToken cancellationToken = default)
    {
        foreach (var backup in ListBackupInfo())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryValidateSqliteFile(backup.Path, out _))
            {
                try
                {
                    await EnsureRestoreIsSafeAsync(
                        File.Exists(DatabasePath) ? DatabasePath : null, backup.Path, cancellationToken).ConfigureAwait(false);
                }
                catch (PersonalCloudK0ContractException)
                {
                    continue;
                }
                return backup;
            }
        }

        return null;
    }

    public async Task<bool> IsCurrentDatabaseFreshAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(DatabasePath))
        {
            return true;
        }

        var snapshot = await InspectDatabaseAsync(DatabasePath, cancellationToken).ConfigureAwait(false);
        return snapshot.IntegrityStatus == BackupIntegrityStatuses.Valid &&
            snapshot.TaskCount == 0 &&
            snapshot.ProjectCount <= 1 &&
            snapshot.SpaceCount <= 1;
    }

    public async Task<bool> ShouldCreatePreMigrationBackupAsync(int currentSchemaVersion, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(DatabasePath) || !TryValidateSqliteHeader(DatabasePath))
        {
            return false;
        }

        // A live database can have a rollback journal after an interrupted exit. Open
        // read-write here so SQLite can recover it before reading schema metadata.
        await using var connection = await OpenConnectionAsync(DatabasePath, SqliteOpenMode.ReadWrite, cancellationToken).ConfigureAwait(false);
        var userVersion = Convert.ToInt32(await ExecuteScalarAsync(connection, "PRAGMA user_version", cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        if (userVersion >= currentSchemaVersion)
        {
            return false;
        }

        var hasUserTables =
            await TableExistsAsync(connection, "tasks", cancellationToken).ConfigureAwait(false) ||
            await TableExistsAsync(connection, "projects", cancellationToken).ConfigureAwait(false) ||
            await TableExistsAsync(connection, "spaces", cancellationToken).ConfigureAwait(false);
        return hasUserTables;
    }

    public async Task ExportDatabaseAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath) ?? ".");
        await CopyDatabaseOnlineAsync(DatabasePath, destinationPath, overwrite: true, cancellationToken).ConfigureAwait(false);
    }

    public Task ExportBackupAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateSqliteFile(sourcePath);
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath) ?? ".");
        File.Copy(sourcePath, destinationPath, overwrite: true);
        PrivateFilePermissions.EnsureFile(destinationPath);
        return Task.CompletedTask;
    }

    public Task DeleteBackupAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sourceDirectory = Path.GetFullPath(Path.GetDirectoryName(sourcePath) ?? string.Empty)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var backupDirectory = Path.GetFullPath(BackupDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (File.Exists(sourcePath) && string.Equals(sourceDirectory, backupDirectory, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(sourcePath);
            var metadataPath = MetadataPath(sourcePath);
            if (File.Exists(metadataPath))
            {
                File.Delete(metadataPath);
            }
        }

        return Task.CompletedTask;
    }

    public async Task<RestoreResult> RestoreBackupAsync(string sourcePath, CancellationToken cancellationToken = default,
        IProgress<RestoreStage>? progress = null)
    {
        using var replacementLease = AcquireDatabaseReplacementLease();
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(RestoreStage.Verifying);
        DeleteAbandonedRestoreCopies(sourcePath);
        ValidateSqliteFile(sourcePath);
        if (PersonalCloudConnected?.Invoke() == true)
            throw new PersonalCloudK0ContractException("cloud_connected",
                "Restore is refused while Personal Cloud is connected because rollback isn't supported with the cloud on yet. Disconnect Personal Cloud before restoring.");
        var liveDatabasePath = File.Exists(DatabasePath) ? DatabasePath : null;
        if (liveDatabasePath is not null)
            await RecoverLiveDatabaseBeforeRestoreAsync(cancellationToken).ConfigureAwait(false);
        var sameCloudDevice = await EnsureRestoreIsSafeAsync(liveDatabasePath, sourcePath, cancellationToken).ConfigureAwait(false);
        var databaseDirectory = Path.GetDirectoryName(DatabasePath) ?? ".";
        Directory.CreateDirectory(databaseDirectory);

        string? safetyBackupPath = null;
        var result = new RestoreResult();
        var restoreTempPath = Path.Combine(databaseDirectory, $".{Path.GetFileName(DatabasePath)}.restore.{Guid.NewGuid():N}.tmp");
        try
        {
            // Finish and check everything on a private copy. The live database changes only
            // in the final move, so a failed or cancelled restore cannot damage it.
            File.Copy(sourcePath, restoreTempPath, overwrite: false);
            File.SetAttributes(restoreTempPath, FileAttributes.Normal); // A copy keeps the backup's read-only flag.
            PrivateFilePermissions.EnsureFile(restoreTempPath);
            await EnsurePreparedCopyIsUsableAsync(restoreTempPath, cancellationToken).ConfigureAwait(false);
            if (!sameCloudDevice)
            {
                var (kept, cannotSend) = await RestoredProviderWrites.KeepAsync(restoreTempPath, cancellationToken).ConfigureAwait(false);
                await using var connection = await OpenConnectionAsync(restoreTempPath, SqliteOpenMode.ReadWrite, cancellationToken).ConfigureAwait(false);
                result = await PersonalCloudBackupDetachment.DetachAsync(connection, cancellationToken).ConfigureAwait(false);
                result = result with { WaitingAppChangeCount = kept, UnsendableAppChangeCount = cannotSend };
            }

            await using (var connection = await OpenConnectionAsync(restoreTempPath, SqliteOpenMode.ReadWrite, cancellationToken).ConfigureAwait(false))
                await RestoredProviderWrites.RequireNewPullAsync(connection, cancellationToken).ConfigureAwait(false);

            if (liveDatabasePath is not null)
            {
                progress?.Report(RestoreStage.CreatingSafetyPoint);
                safetyBackupPath = await CreateBackupAsync(BackupReasons.PreRestore, pruneAfterCreate: false, cancellationToken).ConfigureAwait(false);
                await PreservePersonalCloudSequenceStateAsync(safetyBackupPath, restoreTempPath, cancellationToken).ConfigureAwait(false);
                result = result with { SafetyPointCreated = true };
            }
            ValidateSqliteFile(restoreTempPath);

            progress?.Report(RestoreStage.Replacing);
            using (var stream = new FileStream(restoreTempPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                stream.Flush(flushToDisk: true);
            SqliteConnection.ClearAllPools();
            await ReplaceDatabaseFileAsync(restoreTempPath, DatabasePath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            foreach (var suffix in SqliteFileSuffixes)
                TryDeleteFile(restoreTempPath + suffix);
        }

        try
        {
            PruneOldBackups(sourcePath, safetyBackupPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            RetentionCleanupDiagnostic(
                $"Database restore completed, but restore-point retention cleanup could not finish ({exception.GetType().Name}); retention limits may not have been met.");
        }

        return result;
    }

    // A crash can leave a private copy of the user's data behind. The replacement lease
    // means no other restore can still be using one.
    private void DeleteAbandonedRestoreCopies(string sourcePath)
    {
        var directory = Path.GetFullPath(Path.GetDirectoryName(DatabasePath) ?? ".");
        if (!Directory.Exists(directory)) return;
        var name = new Regex($@"\A\.{Regex.Escape(Path.GetFileName(DatabasePath))}\.restore\.[0-9a-f]{{32}}\.tmp(-journal|-wal|-shm)?\z", RegexOptions.CultureInvariant);
        foreach (var path in Directory.GetFiles(directory).Where(path => name.IsMatch(Path.GetFileName(path))))
            if (!string.Equals(path, Path.GetFullPath(sourcePath), StringComparison.OrdinalIgnoreCase))
                TryDeleteFile(path);
    }

    // Cleanup must not hide the error that ended a restore. The next restore tries again.
    private static void TryDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("A temporary restore file could not be removed ({0}).", exception.GetType().Name);
        }
    }

    // Upgrades the copy to the current schema and reads the user's data from it. SQLite's own
    // integrity check cannot tell whether Openza can use the file.
    private static async Task EnsurePreparedCopyIsUsableAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await KeepRecentlyDeletedTasksAsync(path, cancellationToken).ConfigureAwait(false);
            var store = new SqliteTaskStore(path);
            await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
            await store.GetSpacesAsync(includeArchived: true, cancellationToken).ConfigureAwait(false);
            await store.GetProjectsAsync(includeArchived: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            await store.GetTaskAsync(string.Empty, cancellationToken).ConfigureAwait(false); // Reads every task row.
        }
        catch (Exception exception) when (exception is SqliteException or InvalidOperationException or InvalidCastException or FormatException)
        {
            throw new InvalidDataException(
                "Restore is refused because Openza can't read this backup. Your current data was not changed. Choose another backup.", exception);
        }
    }

    // Opening a store erases tasks deleted more than 30 days ago, which in an old backup can be all of
    // them. Time in the backup must not count: the newest deletion becomes today, or later when the
    // oldest would otherwise have less than a week left. All dates move by the same amount.
    private static async Task KeepRecentlyDeletedTasksAsync(string path, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(path, SqliteOpenMode.ReadWrite, cancellationToken).ConfigureAwait(false);
        if (!await TableExistsAsync(connection, "recently_deleted_tasks", cancellationToken).ConfigureAwait(false)) return;
        var now = DateTimeOffset.UtcNow;
        var command = connection.CreateCommand();
        command.CommandText = """
            WITH shift(ms) AS MATERIALIZED (
                SELECT MAX(0,@now-MAX(deleted_at),@oldest-MIN(deleted_at)) FROM recently_deleted_tasks)
            UPDATE recently_deleted_tasks SET deleted_at=deleted_at+(SELECT ms FROM shift)
            """;
        command.Parameters.AddWithValue("@now", now.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("@oldest", now.AddDays(-23).ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ReplaceDatabaseFileAsync(string preparedPath, string databasePath, CancellationToken cancellationToken)
    {
        // SQLite would apply a journal left by the old database to the new one and damage it, so
        // journals go before the move: a crash cannot leave the new database next to an old one.
        // Every attempt first finishes recovery and proves that nobody is writing. The old database
        // is therefore complete without its journals if the move fails.
        // Windows refuses the move while another reader briefly has the database open.
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (File.Exists(databasePath))
                    await FinishRecoveryWithoutOtherUsersAsync(databasePath, cancellationToken).ConfigureAwait(false);
                foreach (var suffix in SqliteFileSuffixes.Where(suffix => suffix.Length > 0))
                    File.Delete(databasePath + suffix);
                File.Move(preparedPath, databasePath, overwrite: true);
                return;
            }
            catch (Exception exception) when (attempt < 10 &&
                (exception is IOException or UnauthorizedAccessException || IsDatabaseInUse(exception)))
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
            catch (SqliteException exception) when (IsDatabaseInUse(exception))
            {
                throw new PersonalCloudK0ContractException("database_in_use",
                    "Restore is refused because another program is using your Openza data. Close other Openza windows and commands, then restore again. Nothing was changed.");
            }
        }
    }

    private static bool IsDatabaseInUse(Exception exception) => exception is SqliteException { SqliteErrorCode: 5 or 6 }; // Busy or locked.

    private static async Task FinishRecoveryWithoutOtherUsersAsync(string databasePath, CancellationToken cancellationToken)
    {
        SqliteConnection.ClearAllPools();
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 1,
        }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteScalarAsync(connection, "BEGIN EXCLUSIVE", cancellationToken).ConfigureAwait(false);
        await ExecuteScalarAsync(connection, "ROLLBACK", cancellationToken).ConfigureAwait(false);
        // In write-ahead mode, committed data can still be in the side file. This does nothing in other modes.
        if (Convert.ToInt64(await ExecuteScalarAsync(connection, "PRAGMA wal_checkpoint(TRUNCATE)", cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0)
            throw new SqliteException("The database is in use.", 5);
    }

    private static async Task PreservePersonalCloudSequenceStateAsync(
        string currentDatabasePath,
        string restoredDatabasePath,
        CancellationToken cancellationToken)
    {
        var deviceSequences = new List<(string InstanceId, string DeviceId, long NextSequence)>();
        var reportSequences = new List<(string InstanceId, string DeviceId, long ReportSequence)>();
        await using (var current = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = currentDatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString()))
        {
            await current.OpenAsync(cancellationToken).ConfigureAwait(false);
            if (await HasTableAsync(current, "personal_cloud_device_state", cancellationToken).ConfigureAwait(false))
            {
                var read = current.CreateCommand();
                read.CommandText = "SELECT instance_id,device_id,next_device_sequence FROM personal_cloud_device_state";
                await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    deviceSequences.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
            }
            if (await HasTableAsync(current, "personal_cloud_initial_sync", cancellationToken).ConfigureAwait(false))
            {
                var read = current.CreateCommand();
                read.CommandText = "SELECT instance_id,device_id,report_sequence FROM personal_cloud_initial_sync";
                await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    reportSequences.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
            }
        }
        if (deviceSequences.Count == 0 && reportSequences.Count == 0) return;

        await using var restored = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = restoredDatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        await restored.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await restored.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (deviceSequences.Count > 0)
        {
            foreach (var sequence in deviceSequences)
            {
                var upsert = restored.CreateCommand();
                upsert.CommandText = """
                    INSERT INTO personal_cloud_device_state(instance_id,device_id,next_device_sequence)
                    VALUES(@i,@d,@q)
                    ON CONFLICT(instance_id,device_id) DO UPDATE
                    SET next_device_sequence=MAX(next_device_sequence,excluded.next_device_sequence)
                    """;
                upsert.Parameters.AddWithValue("@i", sequence.InstanceId);
                upsert.Parameters.AddWithValue("@d", sequence.DeviceId);
                upsert.Parameters.AddWithValue("@q", sequence.NextSequence);
                await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        if (reportSequences.Count > 0)
        {
            // The live state was checked before this point: only completed initial syncs get here.
            foreach (var sequence in reportSequences)
            {
                var upsert = restored.CreateCommand();
                upsert.CommandText = """
                    INSERT INTO personal_cloud_initial_sync(instance_id,device_id,phase,report_sequence)
                    VALUES(@i,@d,'Complete',@q)
                    ON CONFLICT(instance_id,device_id) DO UPDATE
                    SET report_sequence=MAX(report_sequence,excluded.report_sequence)
                    """;
                upsert.Parameters.AddWithValue("@i", sequence.InstanceId);
                upsert.Parameters.AddWithValue("@d", sequence.DeviceId);
                upsert.Parameters.AddWithValue("@q", sequence.ReportSequence);
                await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RecoverLiveDatabaseBeforeRestoreAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(DatabasePath, SqliteOpenMode.ReadWrite, cancellationToken).ConfigureAwait(false);
        await ExecuteScalarAsync(connection, "PRAGMA user_version", cancellationToken).ConfigureAwait(false);
    }

    // Returns true when the restore point came from this computer's own Personal Cloud
    // device. Any other backup is restored as local data, without its cloud identity.
    private static async Task<bool> EnsureRestoreIsSafeAsync(
        string? currentDatabasePath,
        string restorePointPath,
        CancellationToken cancellationToken)
    {
        await using (var connection = await OpenConnectionAsync(restorePointPath, SqliteOpenMode.ReadOnly, cancellationToken).ConfigureAwait(false))
        {
            var version = Convert.ToInt64(await ExecuteScalarAsync(connection, "PRAGMA user_version", cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            // Opening it here would mark it as this version's schema, and the newer app could no longer upgrade it correctly.
            if (version > SqliteTaskStore.CurrentSchemaVersion)
                throw new PersonalCloudK0ContractException("backup_too_new",
                    "Restore is refused because this backup was made by a newer version of Openza Tasks. Update Openza Tasks on this computer, then restore again. Nothing was changed.");
        }
        var current = new PersonalCloudRestoreState([], []);
        if (currentDatabasePath is not null)
        {
            if (await HasPendingProviderWritesAsync(currentDatabasePath, cancellationToken).ConfigureAwait(false))
                throw new PersonalCloudK0ContractException("pending_provider_writes",
                    "Restore is refused because this computer still has changes waiting to be sent to a connected app. Sync the connected app, then restore again. Nothing was changed.");
            await EnsureNoPendingPersonalCloudIntentsAsync(currentDatabasePath, cancellationToken).ConfigureAwait(false);
            current = await ReadPersonalCloudRestoreStateAsync(currentDatabasePath, requireSettled: true, cancellationToken).ConfigureAwait(false);
        }

        var restorePoint = await ReadPersonalCloudRestoreStateAsync(restorePointPath, requireSettled: false, cancellationToken).ConfigureAwait(false);
        // Only its own cloud identity proves that a backup came from another computer. Its waiting
        // changes are then kept for the user to send or discard. This computer's may already be sent.
        var provablyOtherComputer = restorePoint.Identities.Count > 0 && !restorePoint.Identities.Overlaps(current.Identities);
        if (!provablyOtherComputer && await HasPendingProviderWritesAsync(restorePointPath, cancellationToken).ConfigureAwait(false))
            throw new PersonalCloudK0ContractException("pending_provider_writes",
                "Restore is refused because this backup contains changes that were still waiting to be sent to a connected app. Choose another backup, or sync the connected app on the computer that made this one and back up again. Nothing was changed.");

        if (current.Identities.Count == 0 ||
            !current.InstanceIds.SetEquals(restorePoint.InstanceIds) || !current.Identities.SetEquals(restorePoint.Identities))
            return false;

        await EnsureNoPendingPersonalCloudIntentsAsync(restorePointPath, cancellationToken).ConfigureAwait(false);
        await ReadPersonalCloudRestoreStateAsync(restorePointPath, requireSettled: true, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task<bool> HasPendingProviderWritesAsync(string databasePath, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(databasePath, SqliteOpenMode.ReadOnly, cancellationToken).ConfigureAwait(false);
        foreach (var table in new[] { "pending_completions", "pending_task_date_updates", "pending_task_title_updates" })
        {
            if (!await HasTableAsync(connection, table, cancellationToken).ConfigureAwait(false)) continue;
            if (Convert.ToInt64(await ExecuteScalarAsync(connection, $"SELECT EXISTS(SELECT 1 FROM {table})", cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0)
                return true;
        }
        return false;
    }

    private static async Task EnsureNoPendingPersonalCloudIntentsAsync(string databasePath, CancellationToken cancellationToken)
    {
        try
        {
            await new SqliteTaskStore(databasePath, readOnly: true)
                .EnsureNoPendingPersonalCloudIntentsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PersonalCloudK0ContractException exception) when (exception.Code == "pending_intents")
        {
            throw new PersonalCloudK0ContractException("pending_intents",
                "Restore is refused because unresolved Personal Cloud changes exist in the live database or selected restore point. Sync or resolve them before restoring. Restore points replace local data only and do not roll back Personal Cloud.", exception);
        }
    }

    private static async Task<PersonalCloudRestoreState> ReadPersonalCloudRestoreStateAsync(
        string databasePath,
        bool requireSettled,
        CancellationToken cancellationToken)
    {
        var instanceIds = new HashSet<string>(StringComparer.Ordinal);
        var identities = new HashSet<(string InstanceId, string DeviceId)>();
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        if (await HasTableAsync(connection, "personal_cloud_device_state", cancellationToken).ConfigureAwait(false))
        {
            if (!await HasColumnAsync(connection, "personal_cloud_device_state", "instance_id", cancellationToken).ConfigureAwait(false) ||
                !await HasColumnAsync(connection, "personal_cloud_device_state", "device_id", cancellationToken).ConfigureAwait(false) ||
                !await HasColumnAsync(connection, "personal_cloud_device_state", "next_device_sequence", cancellationToken).ConfigureAwait(false))
                throw CreateUncertainPersonalCloudStateException();
            var command = connection.CreateCommand();
            command.CommandText = "SELECT instance_id,device_id FROM personal_cloud_device_state";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var identity = (reader.GetString(0), reader.GetString(1));
                instanceIds.Add(identity.Item1);
                identities.Add(identity);
            }
        }

        if (await HasTableAsync(connection, "personal_cloud_outbox", cancellationToken).ConfigureAwait(false))
        {
            if (!await HasColumnAsync(connection, "personal_cloud_outbox", "acknowledged_at", cancellationToken).ConfigureAwait(false) ||
                !await HasColumnAsync(connection, "personal_cloud_outbox", "instance_id", cancellationToken).ConfigureAwait(false) ||
                !await HasColumnAsync(connection, "personal_cloud_outbox", "device_id", cancellationToken).ConfigureAwait(false))
                throw CreateUncertainPersonalCloudStateException();
            var command = connection.CreateCommand();
            command.CommandText = "SELECT DISTINCT instance_id,device_id FROM personal_cloud_outbox";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var identity = (reader.GetString(0), reader.GetString(1));
                instanceIds.Add(identity.Item1);
                identities.Add(identity);
            }
        }

        if (await HasTableAsync(connection, "personal_cloud_initial_sync", cancellationToken).ConfigureAwait(false))
        {
            if (!await HasColumnAsync(connection, "personal_cloud_initial_sync", "instance_id", cancellationToken).ConfigureAwait(false) ||
                !await HasColumnAsync(connection, "personal_cloud_initial_sync", "device_id", cancellationToken).ConfigureAwait(false) ||
                !await HasColumnAsync(connection, "personal_cloud_initial_sync", "report_sequence", cancellationToken).ConfigureAwait(false) ||
                !await HasColumnAsync(connection, "personal_cloud_initial_sync", "phase", cancellationToken).ConfigureAwait(false))
                throw CreateUncertainPersonalCloudStateException();
            var command = connection.CreateCommand();
            command.CommandText = "SELECT instance_id,device_id,phase FROM personal_cloud_initial_sync";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var identity = (reader.GetString(0), reader.GetString(1));
                if (requireSettled && !string.Equals(reader.GetString(2), "Complete", StringComparison.OrdinalIgnoreCase))
                    throw CreateUncertainPersonalCloudStateException();
                instanceIds.Add(identity.Item1);
                identities.Add(identity);
            }
        }

        // Requests to a connected app belong to the cloud, which keeps them. Restore needs Personal Cloud
        // disconnected, so a request that is still waiting or was refused must not block it.
        return new PersonalCloudRestoreState(instanceIds, identities);
    }

    private static PersonalCloudK0ContractException CreateUncertainPersonalCloudStateException() =>
        new("pending_intents",
            "Restore is refused because Personal Cloud synchronization is incomplete or its saved sequence state is ambiguous. Finish or resolve sync before restoring. Restore points replace local data only and do not roll back Personal Cloud.");

    private static async Task<bool> HasTableAsync(SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=@name)";
        command.Parameters.AddWithValue("@name", tableName);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    private static async Task<bool> HasColumnAsync(SqliteConnection connection, string tableName, string columnName, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({tableName})";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            if (string.Equals(reader.GetString(1), columnName, StringComparison.Ordinal)) return true;
        return false;
    }

    private BackupInfo ReadBackupInfo(string path)
    {
        var file = new FileInfo(path);
        var metadata = ReadMetadata(path);
        return new BackupInfo
        {
            Path = path,
            FileName = file.Name,
            CreatedAt = metadata?.CreatedAt.LocalDateTime ?? file.LastWriteTime,
            SizeBytes = file.Length,
            Reason = metadata?.Reason ?? BackupReasons.Unknown,
            Note = metadata?.Note,
            TaskCount = metadata?.TaskCount,
            ProjectCount = metadata?.ProjectCount,
            SpaceCount = metadata?.SpaceCount,
            AppFlavor = metadata?.AppFlavor ?? Context.AppFlavor,
            AppVersion = metadata?.AppVersion ?? Context.AppVersion,
            IntegrityStatus = metadata?.IntegrityStatus ?? BackupIntegrityStatuses.Unknown,
            HasMetadata = metadata is not null,
        };
    }

    private async Task WriteMetadataAsync(string backupPath, string reason, DateTimeOffset createdAt, CancellationToken cancellationToken, string? note = null)
    {
        var snapshot = await InspectDatabaseAsync(backupPath, cancellationToken).ConfigureAwait(false);
        var metadata = new BackupMetadata
        {
            BackupPath = backupPath,
            CreatedAt = createdAt,
            Reason = string.IsNullOrWhiteSpace(reason) ? BackupReasons.Manual : reason,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            AppIdentity = Context.AppIdentity,
            AppFlavor = Context.AppFlavor,
            AppVersion = Context.AppVersion,
            DatabaseSizeBytes = new FileInfo(backupPath).Length,
            TaskCount = snapshot.TaskCount,
            ProjectCount = snapshot.ProjectCount,
            SpaceCount = snapshot.SpaceCount,
            IntegrityStatus = snapshot.IntegrityStatus,
            ContentHash = ComputeFileHash(backupPath),
        };

        await using var stream = File.Create(MetadataPath(backupPath));
        await JsonSerializer.SerializeAsync(stream, metadata, MetadataJsonOptions, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Close();
        PrivateFilePermissions.EnsureFile(MetadataPath(backupPath));
    }

    private static BackupMetadata? ReadMetadata(string backupPath)
    {
        var metadataPath = MetadataPath(backupPath);
        if (!File.Exists(metadataPath))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(metadataPath);
            return JsonSerializer.Deserialize<BackupMetadata>(stream);
        }
        catch
        {
            return null;
        }
    }

    private void PruneOldBackups(params string?[] protectedPaths)
    {
        var backups = ListBackupInfo()
            .Where(info => info.HasMetadata)
            .OrderByDescending(info => info.CreatedAt)
            .ToList();
        var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var protectedBackupPaths = protectedPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool IsProtected(BackupInfo backup) => protectedBackupPaths.Contains(Path.GetFullPath(backup.Path));

        foreach (var backup in backups.Where(IsDailyBackup).Take(RetentionPolicy.DailyBackups))
        {
            retained.Add(backup.Path);
        }

        foreach (var backup in backups.Where(IsDailyBackup)
                     .GroupBy(backup => $"{ISOWeek.GetYear(backup.CreatedAt)}-{ISOWeek.GetWeekOfYear(backup.CreatedAt):D2}")
                     .Take(RetentionPolicy.WeeklyBackups)
                     .Select(group => group.First()))
        {
            retained.Add(backup.Path);
        }

        foreach (var backup in backups.Where(IsDailyBackup)
                     .GroupBy(backup => backup.CreatedAt.ToString("yyyy-MM", CultureInfo.InvariantCulture))
                     .Take(RetentionPolicy.MonthlyBackups)
                     .Select(group => group.First()))
        {
            retained.Add(backup.Path);
        }

        var safetyBackups = backups.Where(IsSafetyBackup).ToList();
        var retainedSafetyBackups = safetyBackups.Take(RetentionPolicy.SafetyBackups).ToList();
        foreach (var protectedSafetyBackup in safetyBackups.Where(IsProtected))
        {
            if (retainedSafetyBackups.Contains(protectedSafetyBackup))
                continue;
            var replaceIndex = retainedSafetyBackups.FindLastIndex(backup => !IsProtected(backup));
            if (replaceIndex >= 0)
                retainedSafetyBackups[replaceIndex] = protectedSafetyBackup;
        }
        foreach (var backup in retainedSafetyBackups)
        {
            retained.Add(backup.Path);
        }

        // A copy from before pairing is the only way back to this computer's own tasks; only the user removes it.
        foreach (var backup in backups.Where(IsPrePairingBackup))
        {
            retained.Add(backup.Path);
        }

        foreach (var backup in backups.Where(backup => !IsDailyBackup(backup) && !IsSafetyBackup(backup) && !IsPrePairingBackup(backup)).Take(RetentionPolicy.EventBackups))
        {
            retained.Add(backup.Path);
        }

        foreach (var backup in backups.Where(backup => !IsSafetyBackup(backup) && IsProtected(backup)))
        {
            retained.Add(backup.Path);
        }

        foreach (var oldBackup in backups.Where(backup => !retained.Contains(backup.Path)))
        {
            RetentionDeleteFile(oldBackup.Path);
            var metadataPath = MetadataPath(oldBackup.Path);
            if (File.Exists(metadataPath))
            {
                RetentionDeleteFile(metadataPath);
            }
        }
    }

    private static bool IsPrePairingBackup(BackupInfo backup) =>
        string.Equals(backup.Reason, BackupReasons.PrePairing, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(backup.Reason, BackupReasons.PreReplace, StringComparison.OrdinalIgnoreCase);

    private static bool IsDailyBackup(BackupInfo backup) =>
        string.Equals(backup.Reason, BackupReasons.Daily, StringComparison.OrdinalIgnoreCase);

    private static bool IsSafetyBackup(BackupInfo backup) =>
        string.Equals(backup.Reason, BackupReasons.PreRestore, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(backup.Reason, BackupReasons.PreImport, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(backup.Reason, BackupReasons.PreMigration, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(backup.Reason, BackupReasons.PreCompaction, StringComparison.OrdinalIgnoreCase);

    private static string CreateUniqueBackupPath(string backupDirectory, string? preferredFileName = null)
    {
        var baseName = string.IsNullOrWhiteSpace(preferredFileName)
            ? $"openza_tasks_{DateTimeOffset.Now:yyyyMMdd_HHmmss_fff}.db"
            : Path.GetFileName(preferredFileName);
        var stem = Path.GetFileNameWithoutExtension(baseName);
        var extension = Path.GetExtension(baseName);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = ".db";
        }

        for (var attempt = 0; attempt < 100; attempt++)
        {
            var suffix = attempt == 0 ? string.Empty : $"-{attempt:00}";
            var path = Path.Combine(backupDirectory, $"{stem}{suffix}{extension}");
            if (!File.Exists(path) && !File.Exists(MetadataPath(path)))
            {
                return path;
            }
        }

        return Path.Combine(backupDirectory, $"openza_tasks_{DateTimeOffset.UtcNow.Ticks}.db");
    }

    private static async Task CopyDatabaseOnlineAsync(
        string sourcePath,
        string destinationPath,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var finalDestinationPath = Path.GetFullPath(destinationPath);
        var destinationDirectory = Path.GetDirectoryName(finalDestinationPath) ?? ".";
        Directory.CreateDirectory(destinationDirectory);

        if (!overwrite && File.Exists(finalDestinationPath))
        {
            throw new IOException($"Backup file already exists: {finalDestinationPath}");
        }

        var tempPath = Path.Combine(destinationDirectory, $".{Path.GetFileName(finalDestinationPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using var source = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = sourcePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            await source.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var destination = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = tempPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            }.ToString());
            await destination.OpenAsync(cancellationToken).ConfigureAwait(false);

            source.BackupDatabase(destination);
            await destination.CloseAsync().ConfigureAwait(false);
            await source.CloseAsync().ConfigureAwait(false);

            File.Move(tempPath, finalDestinationPath, overwrite);
            PrivateFilePermissions.EnsureFile(finalDestinationPath);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private static void ValidateSqliteFile(string path)
    {
        if (!TryValidateSqliteFile(path, out var error))
        {
            throw new InvalidDataException(error);
        }
    }

    private static bool TryValidateSqliteFile(string path, out string error)
    {
        error = string.Empty;
        try
        {
            if (!TryValidateSqliteHeader(path))
            {
                error = "The selected file is not a valid SQLite database.";
                return false;
            }

            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA integrity_check";
            var result = command.ExecuteScalar()?.ToString();
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            {
                error = $"SQLite integrity check failed: {result}";
                return false;
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or SqliteException or UnauthorizedAccessException)
        {
            error = exception.Message;
            return false;
        }
    }

    private static bool TryValidateSqliteHeader(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        Span<byte> header = stackalloc byte[16];
        using var stream = File.OpenRead(path);
        return stream.Read(header) == header.Length && header.SequenceEqual("SQLite format 3\0"u8);
    }

    private static async Task<DatabaseSnapshot> InspectDatabaseAsync(string path, CancellationToken cancellationToken)
    {
        if (!TryValidateSqliteFile(path, out _))
        {
            return new DatabaseSnapshot(0, 0, 0, BackupIntegrityStatuses.Invalid);
        }

        var (taskCount, projectCount, spaceCount) = await ReadDatabaseCountsAsync(path, cancellationToken).ConfigureAwait(false);
        return new DatabaseSnapshot(taskCount, projectCount, spaceCount, BackupIntegrityStatuses.Valid);
    }

    public static async Task<(int Tasks, int Projects, int Spaces)> ReadDatabaseCountsAsync(
        string path, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenReadOnlyConnectionAsync(path, cancellationToken).ConfigureAwait(false);
        return (
            await CountTableRowsAsync(connection, "tasks", cancellationToken).ConfigureAwait(false),
            await CountTableRowsAsync(connection, "projects", cancellationToken).ConfigureAwait(false),
            await CountTableRowsAsync(connection, "spaces", cancellationToken).ConfigureAwait(false));
    }

    private static Task<SqliteConnection> OpenReadOnlyConnectionAsync(string path, CancellationToken cancellationToken) =>
        OpenConnectionAsync(path, SqliteOpenMode.ReadOnly, cancellationToken);

    private static async Task<SqliteConnection> OpenConnectionAsync(string path, SqliteOpenMode mode, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
        }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async Task<int> CountTableRowsAsync(SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, tableName, cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        return Convert.ToInt32(await ExecuteScalarAsync(connection, $"SELECT COUNT(*) FROM {tableName}", cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name";
        command.Parameters.AddWithValue("@name", tableName);
        var count = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        return count > 0;
    }

    private static async Task<object> ExecuteScalarAsync(SqliteConnection connection, string commandText, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0;
    }

    private static string ComputeFileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool IsSameDirectory(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static bool TryCopyMetadata(string sourcePath, string destinationPath)
    {
        var sourceMetadataPath = MetadataPath(sourcePath);
        if (!File.Exists(sourceMetadataPath))
        {
            return false;
        }

        try
        {
            File.Copy(sourceMetadataPath, MetadataPath(destinationPath), overwrite: false);
            PrivateFilePermissions.EnsureFile(MetadataPath(destinationPath));
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string MetadataPath(string backupPath) => $"{backupPath}.json";

    private void EnsureBackupStoragePermissions()
    {
        PrivateFilePermissions.EnsureFiles(BackupDirectory, "*.db");
        PrivateFilePermissions.EnsureFiles(BackupDirectory, "*.db.json");
    }

    private sealed record DatabaseSnapshot(int TaskCount, int ProjectCount, int SpaceCount, string IntegrityStatus);
}

public static class BackupReasons
{
    public const string Unknown = "unknown";
    public const string Manual = "manual";
    public const string Daily = "daily";
    public const string PreRestore = "pre-restore";
    public const string PreImport = "pre-import";
    public const string PreMigration = "pre-migration";
    public const string PreCompaction = "pre-compaction";
    /// <summary>This computer's tasks just before it paired with a Personal Cloud. Kept until the user deletes it.</summary>
    public const string PrePairing = "pre-pairing";
    /// <summary>This computer's tasks just before they were replaced with the Personal Cloud's. Kept until the user deletes it.</summary>
    public const string PreReplace = "pre-replace";
    public const string Legacy = "legacy";
}

public static class BackupIntegrityStatuses
{
    public const string Unknown = "unknown";
    public const string Valid = "valid";
    public const string Invalid = "invalid";
}

public sealed record BackupRetentionPolicy(
    int DailyBackups,
    int WeeklyBackups,
    int MonthlyBackups,
    int EventBackups,
    int SafetyBackups = 10)
{
    public static BackupRetentionPolicy Default { get; } = new(14, 8, 12, 20);
}

public sealed record BackupContext(string AppIdentity, string AppFlavor, string AppVersion)
{
    public static BackupContext Unknown { get; } = new("unknown", "unknown", string.Empty);
}

public sealed class BackupMetadata
{
    public string BackupPath { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public string Reason { get; set; } = BackupReasons.Unknown;
    public string? Note { get; set; }
    public string AppIdentity { get; set; } = string.Empty;
    public string AppFlavor { get; set; } = string.Empty;
    public string AppVersion { get; set; } = string.Empty;
    public long DatabaseSizeBytes { get; set; }
    public int TaskCount { get; set; }
    public int ProjectCount { get; set; }
    public int SpaceCount { get; set; }
    public string IntegrityStatus { get; set; } = BackupIntegrityStatuses.Unknown;
    public string ContentHash { get; set; } = string.Empty;
}

public sealed class BackupInfo
{
    public string Path { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public long SizeBytes { get; set; }
    public string Reason { get; set; } = BackupReasons.Unknown;
    public string? Note { get; set; }
    public int? TaskCount { get; set; }
    public int? ProjectCount { get; set; }
    public int? SpaceCount { get; set; }
    public string AppFlavor { get; set; } = string.Empty;
    public string AppVersion { get; set; } = string.Empty;
    public string IntegrityStatus { get; set; } = BackupIntegrityStatuses.Unknown;
    public bool HasMetadata { get; set; }

    public string DisplayName
    {
        get
        {
            var counts = TaskCount is null
                ? "counts unavailable"
                : $"{TaskCount} tasks, {ProjectCount} projects, {SpaceCount} spaces";
            return $"{CreatedAt:g} - {FormatReason(Reason)} - {counts} - {FormatSize(SizeBytes)}";
        }
    }

    private static string FormatReason(string reason) => reason switch
    {
        BackupReasons.Daily => "Daily",
        BackupReasons.Manual => "Manual",
        BackupReasons.PreRestore => "Before restore",
        BackupReasons.PreImport => "Before import",
        BackupReasons.PreMigration => "Before migration",
        BackupReasons.PreCompaction => "Before database compaction",
        BackupReasons.PrePairing => "Before connecting",
        BackupReasons.PreReplace => "Before replacing tasks",
        BackupReasons.Legacy => "Legacy",
        _ => "Backup",
    };

    private static string FormatSize(long bytes) =>
        bytes < 1024 * 1024
            ? $"{Math.Max(1, bytes / 1024)} KB"
            : $"{bytes / 1024d / 1024d:0.0} MB";
}
