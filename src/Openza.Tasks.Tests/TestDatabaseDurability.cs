using System.Runtime.CompilerServices;
using Openza.Tasks.Core.Data;
using Xunit;

namespace Openza.Tasks.Tests;

// Waiting for the disk after every write dominated the suite. Made-up databases do not need to survive
// a power cut, so they skip it. Everything outside the temporary folder keeps the app's own setting.
internal static class TestDatabaseDurability
{
    // Backup, upgrade and recovery tests keep exactly what the app does.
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
            && !KeepsDiskFlush.Any(name => folder.StartsWith(name, StringComparison.Ordinal));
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
