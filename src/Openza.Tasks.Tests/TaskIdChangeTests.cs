using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

/// <summary>Design step 7: changing a task's ID moves every reference, or changes nothing.</summary>
public sealed class TaskIdChangeTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"openza-task-id-{Guid.NewGuid():N}");

    // Columns whose name looks like a task reference but that name something else.
    private static readonly (string Table, string Column)[] NotTaskReferences =
    [
        ("projects", "parent_id"),
    ];

    [Fact]
    public async Task Every_task_column_in_the_schema_is_moved_or_blocks_the_change()
    {
        var store = await StoreAsync();
        var known = SqliteTaskStore.TaskIdChangeMovedColumns.Concat(SqliteTaskStore.TaskIdChangeBlockingColumns).Concat(NotTaskReferences).ToHashSet();
        var missing = (await TaskColumnsAsync(store)).Where(column => !known.Contains(column)).ToList();

        Assert.True(missing.Count == 0, "Add these to the moved or blocking columns: " + string.Join(", ", missing.Select(c => $"{c.Table}.{c.Column}")));
        // And every listed column still exists, so the list cannot quietly go stale.
        Assert.All(SqliteTaskStore.TaskIdChangeMovedColumns.Concat(SqliteTaskStore.TaskIdChangeBlockingColumns), column =>
            Assert.Contains(column, TaskColumnsAsync(store).Result.Append(("tasks", "id"))));
    }

    [Fact]
    public async Task A_task_and_its_subtasks_change_ids_with_every_reference_and_nothing_keeps_the_old_id()
    {
        var store = await StoreAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task_old", Title = "Parent" });
        await store.UpsertTaskAsync(new TaskItem { Id = "task_child_old", Title = "Child with its own match", ParentId = "task_old" });
        await store.UpsertTaskAsync(new TaskItem { Id = "task_grandchild", Title = "Grandchild", ParentId = "task_child_old" });
        await store.UpsertTaskAsync(new TaskItem { Id = "task_child_kept", Title = "Child without a match", ParentId = "task_old" });
        await store.UpsertLabelAsync(new LabelItem { Id = "label_test", Name = "Example" });
        await store.UpsertSyncRouteAsync(new() { Id = "route_test", Name = "Synthetic", SourceConnectionId = "todoist_default" });
        foreach (var (table, column) in SqliteTaskStore.TaskIdChangeMovedColumns.Where(c => c.Table != "tasks"))
            await InsertRowAsync(store, table, column, "task_old");
        // The same fact under both IDs is kept once.
        await ExecuteAsync(store, "INSERT INTO sync_notices(kind,entity_id,message) VALUES('synthetic_sync_notices_kind','task_new','Same notice')");

        await store.ChangeTaskIdsAsync(new Dictionary<string, string> { ["task_old"] = "task_new", ["task_child_old"] = "task_child_new" });

        // Read the rows directly: the made-up Recently deleted rows hide these tasks from lists.
        Assert.Equal(0L, await ScalarAsync(store, "SELECT COUNT(*) FROM tasks WHERE id='task_old'"));
        Assert.Equal("Parent", await ScalarAsync(store, "SELECT title FROM tasks WHERE id='task_new'"));
        Assert.Equal("task_new", await ScalarAsync(store, "SELECT parent_id FROM tasks WHERE id='task_child_new'"));
        Assert.Equal("task_new", await ScalarAsync(store, "SELECT parent_id FROM tasks WHERE id='task_child_kept'"));
        Assert.Equal("task_child_new", await ScalarAsync(store, "SELECT parent_id FROM tasks WHERE id='task_grandchild'"));
        Assert.Equal("label_test", await ScalarAsync(store, "SELECT label_id FROM task_labels WHERE task_id='task_new'"));
        foreach (var (table, column) in SqliteTaskStore.TaskIdChangeMovedColumns.Where(c => c.Table != "tasks"))
            Assert.Equal(1L, await ScalarAsync(store, $"SELECT COUNT(*) FROM {table} WHERE {column}='task_new'"));
        Assert.Empty(await PlacesHoldingAsync(store, "task_old"));
        Assert.Empty(await PlacesHoldingAsync(store, "task_child_old"));
        Assert.Null(await ScalarAsync(store, "PRAGMA foreign_key_check"));
    }

    [Fact]
    public async Task A_task_tied_to_Personal_Cloud_keeps_its_id_and_nothing_changes()
    {
        var store = await StoreAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task_old", Title = "Sent" });
        await store.UpsertTaskAsync(new TaskItem { Id = "task_other", Title = "Local", ParentId = "task_old" });
        await ExecuteAsync(store, "INSERT INTO personal_cloud_entity_versions(instance_id,product,entity_id,entity_version,updated_at) VALUES('instance_test','tasks','task_old',1,1)");

        var refused = await Assert.ThrowsAsync<TaskIdChangeRefusedException>(() =>
            store.ChangeTaskIdsAsync(new Dictionary<string, string> { ["task_other"] = "task_other_new", ["task_old"] = "task_new" }));

        Assert.Equal("personal_cloud", refused.Code);
        Assert.NotNull(await store.GetTaskAsync("task_old"));
        Assert.NotNull(await store.GetTaskAsync("task_other"));
        Assert.Null(await store.GetTaskAsync("task_other_new"));
    }

    [Theory]
    [InlineData("task_missing", "task_new", "task_not_found")]
    [InlineData("task_a", "task_b", "id_in_use")]
    [InlineData("task_a", "task_a", "invalid_id")]
    [InlineData("task_a", "not valid!", "invalid_id")]
    public async Task Invalid_changes_are_refused(string oldId, string newId, string code)
    {
        var store = await StoreAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task_a", Title = "A" });
        await store.UpsertTaskAsync(new TaskItem { Id = "task_b", Title = "B" });

        var refused = await Assert.ThrowsAsync<TaskIdChangeRefusedException>(() =>
            store.ChangeTaskIdsAsync(new Dictionary<string, string> { [oldId] = newId }));

        Assert.Equal(code, refused.Code);
        Assert.NotNull(await store.GetTaskAsync("task_a"));
        Assert.NotNull(await store.GetTaskAsync("task_b"));
    }

    [Fact]
    public async Task Two_tasks_cannot_take_the_same_new_id()
    {
        var store = await StoreAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task_a", Title = "A" });
        await store.UpsertTaskAsync(new TaskItem { Id = "task_b", Title = "B" });

        var refused = await Assert.ThrowsAsync<TaskIdChangeRefusedException>(() =>
            store.ChangeTaskIdsAsync(new Dictionary<string, string> { ["task_a"] = "task_new", ["task_b"] = "task_new" }));

        Assert.Equal("duplicate_id", refused.Code);
    }

    /// <summary>Columns named like a task reference, from the live schema.</summary>
    private static async Task<List<(string Table, string Column)>> TaskColumnsAsync(SqliteTaskStore store)
    {
        await using var connection = await OpenAsync(store);
        var tables = new List<string>();
        var list = connection.CreateCommand();
        list.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        await using (var reader = await list.ExecuteReaderAsync())
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        var result = new List<(string, string)>();
        foreach (var table in tables)
            foreach (var column in await ColumnsAsync(connection, table))
                if (column.Name is "task_id" or "entity_id" or "root_id" || column.Name.EndsWith("_task_id", StringComparison.Ordinal) &&
                    column.Name is not "provider_task_id" and not "source_provider_task_id" || column.Name == "parent_id")
                    result.Add((table, column.Name));
        return result;
    }

    /// <summary>Every table and text column that still holds the value.</summary>
    private static async Task<List<string>> PlacesHoldingAsync(SqliteTaskStore store, string value)
    {
        await using var connection = await OpenAsync(store);
        var tables = new List<string>();
        var list = connection.CreateCommand();
        list.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'";
        await using (var reader = await list.ExecuteReaderAsync())
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        var places = new List<string>();
        foreach (var table in tables)
            foreach (var column in await ColumnsAsync(connection, table))
            {
                var command = connection.CreateCommand();
                command.CommandText = $"SELECT COUNT(*) FROM \"{table}\" WHERE \"{column.Name}\"=@v";
                command.Parameters.AddWithValue("@v", value);
                if ((long)(await command.ExecuteScalarAsync())! > 0) places.Add($"{table}.{column.Name}");
            }
        return places;
    }

    private static async Task<List<(string Name, string Type, bool NotNull, bool HasDefault, bool Key)>> ColumnsAsync(SqliteConnection connection, string table)
    {
        var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\")";
        var columns = new List<(string, string, bool, bool, bool)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            columns.Add((reader.GetString(1), reader.GetString(2), reader.GetInt64(3) != 0, !reader.IsDBNull(4), reader.GetInt64(5) != 0));
        return columns;
    }

    /// <summary>Adds one row naming the task, with made-up values in the other required columns.</summary>
    private static async Task InsertRowAsync(SqliteTaskStore store, string table, string taskColumn, string taskId)
    {
        await using var connection = await OpenAsync(store);
        var foreignKeys = new Dictionary<string, (string Table, string Column)>();
        var keys = connection.CreateCommand();
        keys.CommandText = $"PRAGMA foreign_key_list(\"{table}\")";
        await using (var reader = await keys.ExecuteReaderAsync())
            while (await reader.ReadAsync()) foreignKeys[reader.GetString(3)] = (reader.GetString(2), reader.GetString(4));
        var names = new List<string>();
        var command = connection.CreateCommand();
        var index = 0;
        foreach (var column in await ColumnsAsync(connection, table))
        {
            object? value;
            if (column.Name == taskColumn) value = taskId;
            else if (column.Name == "id" && column.Type.Contains("INTEGER", StringComparison.OrdinalIgnoreCase)) continue;
            else if (foreignKeys.TryGetValue(column.Name, out var parent))
            {
                if (!column.NotNull && !column.Key) continue;
                var pick = connection.CreateCommand();
                pick.CommandText = $"SELECT \"{parent.Column}\" FROM \"{parent.Table}\" WHERE \"{parent.Column}\"<>@task LIMIT 1";
                pick.Parameters.AddWithValue("@task", taskId);
                value = await pick.ExecuteScalarAsync();
            }
            else if (!column.NotNull && !column.Key || column.HasDefault) continue;
            else value = column.Type.Contains("INT", StringComparison.OrdinalIgnoreCase) ? 1L : $"synthetic_{table}_{column.Name}";
            names.Add(column.Name);
            command.Parameters.AddWithValue($"@p{index++}", value ?? DBNull.Value);
        }
        command.CommandText = $"INSERT INTO \"{table}\"({string.Join(',', names.Select(n => $"\"{n}\""))}) VALUES({string.Join(',', Enumerable.Range(0, index).Select(i => $"@p{i}"))})";
        await command.ExecuteNonQueryAsync();
    }

    private async Task<SqliteTaskStore> StoreAsync()
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, "tasks.db"));
        await store.InitializeAsync();
        return store;
    }

    private static async Task<SqliteConnection> OpenAsync(SqliteTaskStore store)
    {
        var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON";
        await pragma.ExecuteNonQueryAsync();
        return connection;
    }

    private static async Task ExecuteAsync(SqliteTaskStore store, string sql)
    {
        await using var connection = await OpenAsync(store);
        var command = connection.CreateCommand(); command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(SqliteTaskStore store, string sql)
    {
        await using var connection = await OpenAsync(store);
        var command = connection.CreateCommand(); command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TestDirectory.Delete(_directory);
    }
}
