using System.Net;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

public sealed class TodoistMissingTaskTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-missing-task-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTodoist _todoist = new();

    public void Dispose() => TestDirectory.Delete(_directory);

    private async Task<(SqliteTaskStore Store, TaskItem Task)> LinkedAsync(string id = "one")
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".db"));
        await store.InitializeAsync();
        _todoist.Add(id, "Synthetic " + id);
        await SyncAsync(store);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        return (store, (await store.AdoptProviderSourceItemAsync(source.Id))!);
    }

    private async Task<SyncSummary> SyncAsync(SqliteTaskStore store)
    {
        var summary = await new TaskSyncEngine(store).SyncAsync(_todoist.Provider);
        Assert.True(summary.Success, summary.Error);
        return summary;
    }

    private FakeTodoist.Item Reset(string id) => _todoist.Add(id, "Synthetic " + id);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refresh_after_a_long_absence_completes_a_task_completed_in_Todoist(bool notFound)
    {
        var (store, task) = await LinkedAsync();
        await SetLastSeenAsync(store, DateTimeOffset.UtcNow.AddDays(-250));
        _todoist.CompletedTasksAreNotFound = notFound;
        Reset("one").CompletedAt = DateTimeOffset.UtcNow.AddDays(-200);

        var summary = await SyncAsync(store);

        var completed = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal(TaskCompletionState.Completed, completed.CompletionState);
        Assert.Equal("one", completed.SourceExternalId);
        Assert.Equal(0, summary.MissingTasks);
        Assert.Empty(await store.GetMissingProviderTasksAsync());

        // The next refresh asks nothing more about it and keeps the link.
        _todoist.Lookups.Clear();
        await SyncAsync(store);
        Assert.Empty(_todoist.Lookups);
        Assert.Equal("one", (await store.GetTaskAsync(task.Id))!.SourceExternalId);
        Assert.Empty(_todoist.Writes);
    }

    [Fact]
    public async Task Deleted_task_is_listed_for_review_and_keeps_its_link_until_the_user_decides()
    {
        var (store, task) = await LinkedAsync();
        Reset("one").Deleted = true;

        Assert.Equal(1, (await SyncAsync(store)).MissingTasks);

        var missing = Assert.Single(await store.GetMissingProviderTasksAsync());
        Assert.Equal((task.Id, "Synthetic one", "Todoist"), (missing.TaskId, missing.Title, missing.ProviderName));
        var kept = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal((TaskCompletionState.Open, "one"), (kept.CompletionState, kept.SourceExternalId));

        // It stays listed without asking Todoist again.
        _todoist.Lookups.Clear();
        Assert.Equal(1, (await SyncAsync(store)).MissingTasks);
        Assert.Empty(_todoist.Lookups);

        Assert.True(await store.KeepMissingProviderTaskAsync(task.Id));
        Assert.False(await store.KeepMissingProviderTaskAsync(task.Id));
        Assert.Empty(await store.GetMissingProviderTasksAsync());
        var local = (await store.GetTaskAsync(task.Id))!;
        Assert.Null(local.SourceExternalId);
        Assert.Equal("Synthetic one", local.Title);
        Assert.Equal(0, (await SyncAsync(store)).MissingTasks);
        await store.DeleteTaskAsync(task.Id);
    }

    [Fact]
    public async Task Task_restored_in_Todoist_leaves_the_review_list()
    {
        var (store, task) = await LinkedAsync();
        Reset("one").Deleted = true;
        await SyncAsync(store);
        Reset("one");

        Assert.Equal(0, (await SyncAsync(store)).MissingTasks);
        Assert.Equal("one", (await store.GetTaskAsync(task.Id))!.SourceExternalId);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Without_a_clear_answer_nothing_changes_and_the_next_refresh_asks_again(HttpStatusCode failure)
    {
        var (store, task) = await LinkedAsync();
        Reset("one").Deleted = true;
        _todoist.LookupFailure = failure;

        Assert.Equal(0, (await SyncAsync(store)).MissingTasks);
        Assert.Equal("one", (await store.GetTaskAsync(task.Id))!.SourceExternalId);

        _todoist.LookupFailure = null;
        Assert.Equal(1, (await SyncAsync(store)).MissingTasks);
    }

    [Fact]
    public async Task Not_found_is_not_a_deletion_while_older_completions_cannot_be_read()
    {
        var (store, _) = await LinkedAsync();
        await SetLastSeenAsync(store, DateTimeOffset.UtcNow.AddDays(-200));
        Reset("one").CompletedAt = DateTimeOffset.UtcNow.AddDays(-150);
        _todoist.OlderCompletionsFail = true;

        Assert.Equal(0, (await SyncAsync(store)).MissingTasks);

        _todoist.OlderCompletionsFail = false;
        await SyncAsync(store);
        Assert.Empty(await store.GetMissingProviderTasksAsync());
        Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Completed }));
    }

    [Fact]
    public async Task Lookup_separates_open_completed_and_gone_tasks_and_reads_back_only_as_far_as_needed()
    {
        _todoist.CompletedTasksAreNotFound = true;
        _todoist.Add("open", "Open");
        _todoist.Add("old", "Old").CompletedAt = DateTimeOffset.UtcNow.AddDays(-300);
        _todoist.Add("gone", "Gone").Deleted = true;
        var seen = DateTimeOffset.UtcNow.AddDays(-320);

        var states = await _todoist.Provider.LookUpTasksAsync([new("open", seen), new("old", seen), new("gone", seen)]);

        Assert.Equal(ProviderTaskState.Open, states["open"]);
        Assert.Equal(ProviderTaskState.Completed, states["old"]);
        Assert.Equal(ProviderTaskState.Gone, states["gone"]);
        Assert.InRange(_todoist.CompletedRequests, 3, 4);

        // Seen last week: the normal refresh already covered that period.
        var fresh = new FakeTodoist();
        Assert.Equal(ProviderTaskState.Gone, (await fresh.Provider.LookUpTasksAsync([new("gone", DateTimeOffset.UtcNow.AddDays(-7))]))["gone"]);
        Assert.Equal(0, fresh.CompletedRequests);
    }

    [Fact]
    public async Task Older_history_is_read_past_the_snapshot_period_and_stops_when_the_caller_has_enough()
    {
        _todoist.Add("old", "Old").CompletedAt = DateTimeOffset.UtcNow.AddDays(-300);
        var read = new List<string>();

        await _todoist.Provider.ReadCompletedHistoryAsync(id => { read.Add(id); return id != "old"; });

        Assert.Equal(["old"], read);
        Assert.InRange(_todoist.CompletedRequests, 3, 4);
    }

    [Fact]
    public async Task Task_last_seen_before_the_periods_that_were_searched_is_not_called_gone()
    {
        var states = await _todoist.Provider.LookUpTasksAsync([new("ancient", DateTimeOffset.UtcNow.AddYears(-12)), new("recent", DateTimeOffset.UtcNow)]);

        Assert.Equal(ProviderTaskState.Unknown, states.GetValueOrDefault("ancient"));
        Assert.Equal(ProviderTaskState.Gone, states["recent"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tasks_of_another_account_are_not_called_deleted(bool recordedBeforeAccountsWereKnown)
    {
        var (store, task) = await LinkedAsync();
        if (recordedBeforeAccountsWereKnown) await ExecuteAsync(store, "UPDATE provider_source_items SET source_account=NULL");
        _todoist.Account = "synthetic-account-b";

        for (var refresh = 0; refresh < 2; refresh++) Assert.Equal(0, (await SyncAsync(store)).MissingTasks);
        Assert.Equal((TaskCompletionState.Open, "one"), ((await store.GetTaskAsync(task.Id))!.CompletionState, (await store.GetTaskAsync(task.Id))!.SourceExternalId));

        // Back in the first account, a deletion is seen as before.
        _todoist.Account = "synthetic-account-a";
        Reset("one").Deleted = true;
        Assert.Equal(1, (await SyncAsync(store)).MissingTasks);
    }

    [Fact]
    public async Task Nothing_is_called_deleted_while_the_account_is_unknown()
    {
        var (store, _) = await LinkedAsync();
        Reset("one").Deleted = true;
        _todoist.AccountIsUnavailable = true;
        Assert.Equal(0, (await SyncAsync(store)).MissingTasks);

        _todoist.AccountIsUnavailable = false;
        Assert.Equal(1, (await SyncAsync(store)).MissingTasks);
    }

    [Fact]
    public async Task Shared_task_recorded_before_accounts_were_known_stays_linked_until_it_is_seen_again()
    {
        var (store, _) = await LinkedAsync();
        Reset("one").Shared = true;
        await SyncAsync(store);
        await ExecuteAsync(store, "UPDATE provider_source_items SET source_account=NULL");
        // Another account can see this project too, so the project does not say whose task it was.
        Reset("one").Deleted = true;
        Assert.Equal(0, (await SyncAsync(store)).MissingTasks);

        Reset("one").Shared = true;
        await SyncAsync(store);
        Reset("one").Deleted = true;
        Assert.Equal(1, (await SyncAsync(store)).MissingTasks);
    }

    [Fact]
    public async Task Account_is_stored_only_as_a_hash()
    {
        var (store, _) = await LinkedAsync();
        Assert.DoesNotContain("synthetic-account", (await ScalarAsync(store, "SELECT source_account FROM provider_source_items"))!);
    }

    [Fact]
    public async Task Many_missing_tasks_are_checked_over_several_refreshes()
    {
        var tasks = Enumerable.Range(0, TodoistProvider.MaxLookupsPerSync + 10).Select(index => new ProviderTaskLookup($"gone_{index}", DateTimeOffset.UtcNow)).ToArray();

        var first = await _todoist.Provider.LookUpTasksAsync(tasks);
        Assert.Equal(TodoistProvider.MaxLookupsPerSync, first.Count);

        var rest = await _todoist.Provider.LookUpTasksAsync(tasks.Where(task => !first.ContainsKey(task.ExternalId)).ToArray());
        Assert.Equal(10, rest.Count);
        Assert.All(first.Concat(rest), state => Assert.Equal(ProviderTaskState.Gone, state.Value));
    }

    [Fact]
    public async Task Finishing_one_occurrence_of_a_repeating_task_only_moves_its_date()
    {
        var (store, task) = await LinkedAsync();
        var item = Reset("one"); item.Repeats = "every day"; item.DueDate = "2026-12-01";
        await SyncAsync(store);
        item.DueDate = "2026-12-02";
        await SyncAsync(store);

        var moved = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal(TaskCompletionState.Open, moved.CompletionState);
        Assert.Equal(new DateOnly(2026, 12, 2), moved.PlannedOn);
        Assert.Empty(_todoist.Writes);
    }

    [Fact]
    public async Task Cloud_is_told_about_a_completion_or_a_dropped_link_but_not_about_a_repeating_occurrence()
    {
        var (store, task) = await LinkedAsync();
        await ExecuteAsync(store, $$"""
            INSERT INTO personal_cloud_provider_sources(instance_id,task_id,source_json) VALUES('instance_missing','{{task.Id}}',
              '{"integrationKind":"todoist","externalIdHash":"{{new string('c', 64)}}","sourceUrl":null,"title":"Synthetic one","description":null,"projectName":null,"priority":null,"plannedOn":null,"plannedAt":null,"deadlineOn":null,"deadlineAt":null,"recurrenceRule":null,"refreshedAt":"2026-12-01T00:00:00.000Z"}')
            """);
        var item = Reset("one"); item.Repeats = "every day"; item.DueDate = "2026-12-02";
        await SyncAsync(store);
        Assert.Empty(await ObservationsAsync(store));

        item.CompletedAt = DateTimeOffset.UtcNow.AddDays(-1);
        await SyncAsync(store);
        await SyncAsync(store);
        Assert.Equal(["completed"], await ObservationsAsync(store));

        Reset("one").Deleted = true;
        await ExecuteAsync(store, "UPDATE provider_source_items SET missing_since=1");
        Assert.True(await store.KeepMissingProviderTaskAsync(task.Id));
        Assert.Contains("unlink", await ObservationsAsync(store));
        Assert.Empty(_todoist.Writes);
    }

    [Fact]
    public async Task Upgrade_keeps_waiting_reopens_and_marks_nothing_as_missing()
    {
        var (store, task) = await LinkedAsync();
        await ExecuteAsync(store, $"""
            ALTER TABLE personal_cloud_provider_observed_reopens DROP COLUMN observation;
            ALTER TABLE provider_source_items DROP COLUMN missing_since;
            ALTER TABLE provider_source_items DROP COLUMN source_account;
            DROP TABLE provider_ignored_completions; DROP TABLE sync_notices;
            INSERT INTO personal_cloud_provider_observed_reopens(instance_id,task_id,observation_id,observed_at) VALUES('instance_missing','{task.Id}','mutation_before_upgrade',1);
            PRAGMA user_version=23;
            """);

        var upgraded = new SqliteTaskStore(store.DatabasePath);
        await upgraded.InitializeAsync();

        Assert.Equal(["reopen"], await ObservationsAsync(upgraded));
        Assert.Empty(await upgraded.GetMissingProviderTasksAsync());
        Assert.Equal("one", (await upgraded.GetTaskAsync(task.Id))!.SourceExternalId);
    }

    private static async Task<List<string>> ObservationsAsync(SqliteTaskStore store)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "SELECT observation FROM personal_cloud_provider_observed_reopens ORDER BY observation";
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(reader.GetString(0));
        return result;
    }

    private static async Task<string?> ScalarAsync(SqliteTaskStore store, string sql)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = sql;
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private static Task SetLastSeenAsync(SqliteTaskStore store, DateTimeOffset at) =>
        ExecuteAsync(store, $"UPDATE provider_source_items SET last_seen_at={at.ToUnixTimeMilliseconds()}");

    private static async Task ExecuteAsync(SqliteTaskStore store, string sql)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
