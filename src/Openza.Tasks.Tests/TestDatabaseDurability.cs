using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Data;
using Xunit;

namespace Openza.Tasks.Tests;

// Waiting for the disk after every write dominated the suite. Made-up databases do not need to survive
// a power cut, so they skip it. Everything outside the temporary folder keeps the app's own setting.
internal static class TestDatabaseDurability
{
    // Backup and recovery tests keep exactly what the app does. So does any database that needs an upgrade.
    private static readonly string[] KeepsDiskFlush =
    [
        "openza-backup-tests", "openza-cloud-backup-tests", "openza-windows-transition-", "openza-continuity-",
        "openza-personal-cloud-k4-tests", "openza-quota", "openza-write-budget",
    ];

    [ModuleInitializer]
    internal static void Configure() => SqliteTaskStore.SkipDiskFlushForTests = CanSkipDiskFlush;

    internal static bool CanSkipDiskFlush(string databasePath)
    {
        var relative = Path.GetRelativePath(Path.GetTempPath(), Path.GetFullPath(databasePath));
        if (Path.IsPathRooted(relative)) return false;
        var folder = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return folder.StartsWith("openza-", StringComparison.Ordinal)
            && !KeepsDiskFlush.Any(name => folder.StartsWith(name, StringComparison.Ordinal))
            && !HasAnotherSchema(databasePath);
    }

    // Reads the schema version from the SQLite file header. An empty or missing file is a new database.
    private static bool HasAnotherSchema(string databasePath)
    {
        try
        {
            using var file = new FileStream(databasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length == 0) return false;
            Span<byte> header = stackalloc byte[64];
            return file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length
                || BinaryPrimitives.ReadInt32BigEndian(header[60..]) != SqliteTaskStore.CurrentSchemaVersion;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return true; }
    }
}

public sealed class TestDatabaseDurabilityTests
{
    private const string Safe = "PRAGMA synchronous = FULL";

    [Fact]
    public void Only_made_up_temporary_databases_skip_the_disk_flush()
    {
        var temp = Path.GetTempPath();
        Assert.Equal("PRAGMA synchronous = OFF", SqliteTaskStore.SynchronousPragma(Path.Combine(temp, "openza-tasks-tests", "a", "tasks.db")));

        Assert.Equal(Safe, SqliteTaskStore.SynchronousPragma(Path.Combine(temp, "other", "tasks.db")));
        Assert.Equal(Safe, SqliteTaskStore.SynchronousPragma(Path.Combine(temp, "..", "openza-tasks-tests", "tasks.db")));
        Assert.Equal(Safe, SqliteTaskStore.SynchronousPragma(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Openza", "Tasks", "tasks.db")));
        Assert.Equal(Safe, SqliteTaskStore.SynchronousPragma(Path.Combine(temp, "openza-backup-tests", "a", "tasks.db")));
        Assert.Equal(Safe, SqliteTaskStore.SynchronousPragma(Path.Combine(temp, "openza-windows-transition-a", "tasks.db")));
    }

    [Fact]
    public async Task A_database_that_needs_an_upgrade_keeps_the_disk_flush_until_it_is_current()
    {
        var directory = Path.Combine(Path.GetTempPath(), "openza-durability-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "tasks.db");
        try
        {
            await using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await connection.OpenAsync();
                var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE marker(id INTEGER); PRAGMA user_version = 5";
                await command.ExecuteNonQueryAsync();
            }
            Assert.Equal(Safe, SqliteTaskStore.SynchronousPragma(path));

            await new SqliteTaskStore(path).InitializeAsync();
            Assert.Equal("PRAGMA synchronous = OFF", SqliteTaskStore.SynchronousPragma(path));
        }
        finally { TestDirectory.Delete(directory); }
    }

    [Fact]
    public void App_default_waits_for_the_disk_even_in_the_temporary_folder()
    {
        var path = Path.Combine(Path.GetTempPath(), "openza-tasks-tests", "a", "tasks.db");
        var configured = SqliteTaskStore.SkipDiskFlushForTests;
        try
        {
            // The app and CLI leave the switch unset.
            SqliteTaskStore.SkipDiskFlushForTests = null;
            Assert.Equal(Safe, SqliteTaskStore.SynchronousPragma(path));
        }
        finally { SqliteTaskStore.SkipDiskFlushForTests = configured; }
    }
}
