using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

public sealed partial class CliContractTests
{
    [Fact]
    public async Task Failed_recently_deleted_cleanup_is_reported_without_blocking_cli_or_desktop()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "expired", Title = "Synthetic" });
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO recently_deleted_tasks(task_id,root_id,deleted_at,project_id) VALUES('expired','expired',0,NULL);
                CREATE TRIGGER synthetic_block BEFORE DELETE ON tasks BEGIN SELECT RAISE(ABORT,'synthetic failure'); END;
                """;
            await command.ExecuteNonQueryAsync();
        }

        var result = await RunAsync("task", "add", "Still works", "--format", "json");

        Assert.Equal(0, result.ExitCode);
        Assert.StartsWith("Warning: Some expired tasks", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Warning", result.Stdout, StringComparison.Ordinal);
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore());
        Assert.True(await vm.InitializeAsync());
        Assert.StartsWith("Some expired tasks", vm.StatusMessage, StringComparison.Ordinal);
        Assert.True(vm.IsStatusMessagePersistent);
    }

    [Fact]
    public async Task Permanent_delete_refuses_a_task_with_a_sync_conflict()
    {
        var store = await CreateStoreAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "conflicted", Title = "Synthetic" });
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO personal_cloud_task_conflicts(mutation_id,instance_id,device_id,entity_id,device_sequence,canonical_json)
                VALUES('synthetic','i','d','conflicted',1,'{}')
                """;
            await command.ExecuteNonQueryAsync();
        }

        var result = await RunAsync("task", "delete", "conflicted", "--permanent", "--yes", "--format", "json");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("pending_intents", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("deleted\":true", result.Stdout, StringComparison.Ordinal);
        Assert.NotNull(await store.GetTaskAsync("conflicted"));

        await store.UpsertTaskAsync(new TaskItem { Id = "settled", Title = "Synthetic" });
        var batch = await RunAsync("task", "delete", "conflicted", "settled", "--permanent", "--yes", "--format", "json");

        Assert.NotEqual(0, batch.ExitCode);
        using var results = JsonDocument.Parse(batch.Stdout);
        var rows = results.RootElement.GetProperty("data").EnumerateArray().ToArray();
        Assert.Equal("pending_intents", rows[0].GetProperty("code").GetString());
        Assert.Equal(0, rows[1].GetProperty("exitCode").GetInt32());
        Assert.NotNull(await store.GetTaskAsync("conflicted"));
        Assert.Null(await store.GetTaskAsync("settled"));
        Assert.Empty(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted }));
    }
}
