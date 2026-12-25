using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Migration;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

// Writes synthetic data with one Openza Tasks release (seed) and checks that another release
// opens it unchanged (verify). Uses only disposable data in the directory it is given.
if (args.Length is not (3 or 4) || args[0] is not ("seed" or "verify"))
{
    Console.Error.WriteLine("Usage: seed|verify <data directory> <snapshot file> [database file name]");
    return 2;
}

var dataDirectory = Path.GetFullPath(args[1]);
var snapshotPath = Path.GetFullPath(args[2]);
// The Windows package keeps openza_tasks.db; Linux source runs use openza-tasks.db.
var databasePath = Path.Combine(dataDirectory, args.Length == 4 ? Path.GetFileName(args[3]) : AppDataPaths.DatabaseFileName);
var connectionPath = Path.Combine(dataDirectory, "personal-cloud-connection.json");
SqliteConnection.ClearAllPools();

if (args[0] == "seed")
{
    if (File.Exists(databasePath))
    {
        Console.Error.WriteLine($"Refusing to seed: {databasePath} already exists.");
        return 5;
    }
    Directory.CreateDirectory(dataDirectory);
    await UpgradeData.SeedAsync(databasePath, connectionPath);
    var snapshot = await UpgradeData.SnapshotAsync(databasePath, connectionPath);
    await File.WriteAllTextAsync(snapshotPath, snapshot.ToJsonString(UpgradeData.Json));
    Console.WriteLine($"Seeded {snapshot["api"]!["tasks"]!.AsArray().Count} tasks at schema {snapshot["schema"]}.");
    return 0;
}

var before = JsonNode.Parse(await File.ReadAllTextAsync(snapshotPath))!.AsObject();
var after = await UpgradeData.SnapshotAsync(databasePath, connectionPath, before);
var problems = UpgradeData.Compare(before, after);
var afterPath = Path.ChangeExtension(snapshotPath, ".after.json");
await File.WriteAllTextAsync(afterPath, after.ToJsonString(UpgradeData.Json));
Console.WriteLine($"Schema {before["schema"]} -> {after["schema"]}; integrity {after["integrity"]}; foreign keys {after["foreignKeys"]}.");
foreach (var problem in problems) Console.WriteLine($"PROBLEM: {problem}");
Console.WriteLine(problems.Count == 0 ? "Upgrade check passed." : $"Upgrade check found {problems.Count} problem(s).");
return problems.Count == 0 ? 0 : 1;

internal static class UpgradeData
{
    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly DateTimeOffset Moment = new(2026, 11, 20, 9, 30, 0, TimeSpan.Zero);

    public static async Task SeedAsync(string databasePath, string connectionPath)
    {
        var store = new SqliteTaskStore(databasePath);
        await store.InitializeAsync();

        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_work", Name = "Work", Color = "#3366CC", SortOrder = 1, CreatedAt = Moment });
        await store.UpsertProjectAsync(new ProjectItem { Id = "project_home", Name = "Home", Color = "#2E7D32", SortOrder = 1, IsFavorite = true, CreatedAt = Moment });
        await store.UpsertProjectAsync(new ProjectItem { Id = "project_launch", SpaceId = "space_work", Name = "Launch", Description = "Q1 launch", SortOrder = 2, CreatedAt = Moment });
        await store.UpsertProjectAsync(new ProjectItem { Id = "project_old", Name = "Old project", IsArchived = true, SortOrder = 3, CreatedAt = Moment });
        await store.UpsertProjectAsync(new ProjectItem { Id = "project_parent_child", ParentId = "project_home", Name = "Garden", SortOrder = 4, CreatedAt = Moment });
        foreach (var (id, name, color) in new[] { ("label_errands", "errands", "#FF8800"), ("label_calls", "calls", "#0088FF"), ("label_deep", "deep work", "#8800FF") })
            await store.UpsertLabelAsync(new LabelItem { Id = id, Name = name, Color = color, CreatedAt = Moment });

        var service = new TaskApplicationService(store);
        await service.CreateTaskAsync(new CreateTaskRequest { Title = "Buy groceries", Notes = "Milk, eggs\nand bread", Project = "Home", Status = TaskWorkflowStatus.Next, Priority = 1, PlannedOn = new DateOnly(2026, 12, 1), Labels = ["errands"] });
        await service.CreateTaskAsync(new CreateTaskRequest { Title = "Call the bank", Status = TaskWorkflowStatus.Waiting, DeadlineOn = new DateOnly(2026, 12, 15), Labels = ["calls", "errands"] });
        await service.CreateTaskAsync(new CreateTaskRequest { Title = "Write launch plan", Space = "Work", Project = "Launch", Status = TaskWorkflowStatus.Next, Priority = 2, PlannedOn = new DateOnly(2026, 12, 3), DeadlineOn = new DateOnly(2026, 12, 10), Labels = ["deep work"] });
        await service.CreateTaskAsync(new CreateTaskRequest { Title = "Learn Rust", Status = TaskWorkflowStatus.Someday, Priority = 4 });
        await service.CreateTaskAsync(new CreateTaskRequest { Title = "Unsorted thought" });
        await service.CreateTaskAsync(new CreateTaskRequest { Title = "No status task", Status = TaskWorkflowStatus.None });
        await service.CreateTaskAsync(new CreateTaskRequest { Title = "Plain inbox task in a project", Project = "Home" });
        var done = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Finished report", Project = "Home", Status = TaskWorkflowStatus.Next });
        await service.SetCompletedAsync(done.Id, true);
        var edited = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Edited title", Notes = "first" });
        await service.UpdateTaskAsync(new UpdateTaskRequest { TaskId = edited.Id, Title = OptionalValue<string?>.Set("Edited title (renamed)"), Notes = OptionalValue<string?>.Set("Ünïcödé notes — with emoji 🎉") });

        // Shapes the 1.4 desktop app could hold but the request API cannot create directly.
        var parent = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Plan the trip", Project = "Home" });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "local_subtask_1", Title = "Book flights", ParentId = parent.Id, ProjectId = "project_home",
            WorkflowStatus = TaskWorkflowStatus.Inbox, CreatedAt = Moment, Priority = 3,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "local_legacy_repeat", Title = "Water plants (old repeat text)", RecurrenceRule = "every monday",
            WorkflowStatus = TaskWorkflowStatus.Next, PlannedOn = new DateOnly(2026, 11, 30), CreatedAt = Moment, Priority = 3,
        });

        // A Todoist task with a queued completion, as a 1.4 sync leaves it.
        await store.UpsertProviderConnectionAsync(new ProviderConnectionInfo
        {
            Id = "conn_todoist_test", IntegrationId = IntegrationIds.Todoist, DisplayName = "Todoist (test)", AccountKey = "test-account",
            Status = "connected", CreatedAt = Moment, LastSyncAt = Moment,
        });
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "todoist_p1", ExternalId = "p1", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "conn_todoist_test",
            Name = "Todoist Inbox", SortOrder = 10, CreatedAt = Moment,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "todoist_t1", ExternalId = "t1", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "conn_todoist_test",
            Title = "Todoist task", ProjectId = "todoist_p1", RecurrenceRule = "every day", PlannedOn = new DateOnly(2026, 11, 21),
            WorkflowStatus = TaskWorkflowStatus.Inbox, CreatedAt = Moment, Priority = 2,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "todoist_t2", ExternalId = "t2", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "conn_todoist_test",
            Title = "Todoist task finished here", ProjectId = "todoist_p1", WorkflowStatus = TaskWorkflowStatus.Inbox, CreatedAt = Moment, Priority = 3,
        });
        await store.SetTaskCompletionWithPendingUpdateAsync("todoist_t2", true, new PendingCompletion
        {
            Id = "pending_t2", TaskId = "todoist_t2", Provider = IntegrationIds.Todoist, ProviderTaskId = "t2", Completed = true,
            CompletedAt = Moment, CreatedAt = Moment,
        });

        // A paired Personal Cloud, then local edits that queue uploads.
        var connectionStore = new JsonPersonalCloudConnectionStore(connectionPath);
        await connectionStore.SaveAsync(new PersonalCloudConnectionProfile
        {
            ServiceOrigin = new Uri("https://openza-cloud.example.invalid/"), InstanceId = "inst_test", DeviceId = "dev_test",
            ArtifactVersion = "0.1.0-preview.9", ConnectedAt = Moment,
        });
        var connected = new TaskApplicationService(store, connectionStore.Load);
        var queued = await connected.CreateTaskAsync(new CreateTaskRequest { Title = "Made while paired", Labels = ["calls"] });
        await connected.UpdateTaskAsync(new UpdateTaskRequest { TaskId = queued.Id, Notes = OptionalValue<string?>.Set("edited while paired") });
        var toDelete = await connected.CreateTaskAsync(new CreateTaskRequest { Title = "Deleted while paired" });
        await connected.DeleteTaskAsync(toDelete.Id);
    }

    public static async Task<JsonObject> SnapshotAsync(string databasePath, string connectionPath, JsonObject? baseline = null)
    {
        var store = new SqliteTaskStore(databasePath);
        await store.InitializeAsync();
        var result = new JsonObject();
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly }.ToString()))
        {
            await connection.OpenAsync();
            result["schema"] = Scalar(connection, "PRAGMA user_version");
            result["integrity"] = Scalar(connection, "PRAGMA integrity_check");
            result["foreignKeys"] = Rows(connection, "PRAGMA foreign_key_check").Count;
            var tables = new JsonObject();
            var names = baseline?["tables"]?.AsObject().Select(pair => pair.Key).ToList()
                ?? Rows(connection, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name")
                    .Select(row => row["name"]!.GetValue<string>()).ToList();
            foreach (var name in names)
            {
                var columns = baseline?["tables"]?[name]?["columns"]?.AsArray().Select(value => value!.GetValue<string>()).ToList()
                    ?? Rows(connection, $"PRAGMA table_info(\"{name}\")").Select(row => row["name"]!.GetValue<string>()).ToList();
                var existing = Rows(connection, $"PRAGMA table_info(\"{name}\")").Select(row => row["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
                if (existing.Count == 0) { tables[name] = new JsonObject { ["missing"] = true }; continue; }
                var kept = columns.Where(existing.Contains).ToList();
                var select = kept.Count == 0 ? "1" : string.Join(", ", kept.Select(column => $"\"{column}\""));
                var rows = Rows(connection, $"SELECT {select} FROM \"{name}\"");
                var ordered = rows.Select(row => row.ToJsonString()).Order(StringComparer.Ordinal).Select(text => JsonNode.Parse(text)).ToArray();
                tables[name] = new JsonObject
                {
                    ["columns"] = new JsonArray(columns.Select(column => (JsonNode?)JsonValue.Create(column)).ToArray()),
                    ["missingColumns"] = new JsonArray(columns.Where(column => !existing.Contains(column)).Select(column => (JsonNode?)JsonValue.Create(column)).ToArray()),
                    ["rows"] = new JsonArray(ordered),
                };
            }
            result["tables"] = tables;
        }

        var tasks = (await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All, IncludeSubtasks = true }))
            .Concat(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Completed, IncludeSubtasks = true }))
            .GroupBy(task => task.Id).Select(group => group.First()).OrderBy(task => task.Id, StringComparer.Ordinal)
            .Select(task => (JsonNode)new JsonObject
            {
                ["id"] = task.Id, ["title"] = task.Title, ["notes"] = task.Notes, ["description"] = task.Description, ["space"] = task.SpaceId,
                ["project"] = task.ProjectId, ["parent"] = task.ParentId, ["priority"] = task.Priority, ["workflow"] = task.WorkflowStatus.ToString(),
                ["completed"] = task.IsCompleted, ["plannedOn"] = Date(task.PlannedOn), ["deadlineOn"] = Date(task.DeadlineOn),
                ["repeat"] = task.RecurrenceRule, ["integration"] = task.IntegrationId, ["connection"] = task.ProviderConnectionId,
                ["externalId"] = task.ExternalId, ["labels"] = new JsonArray(task.Labels.Select(label => label.Name).Order(StringComparer.Ordinal).Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
                ["createdAt"] = task.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
                ["completedAt"] = task.CompletedAt?.ToString("O", CultureInfo.InvariantCulture),
            }).ToArray();
        var spaces = (await store.GetSpacesAsync(includeArchived: true)).OrderBy(space => space.Id, StringComparer.Ordinal)
            .Select(space => (JsonNode)new JsonObject { ["id"] = space.Id, ["name"] = space.Name, ["color"] = space.Color, ["archived"] = space.IsArchived }).ToArray();
        var projects = (await store.GetProjectsAsync(includeArchived: true)).OrderBy(project => project.Id, StringComparer.Ordinal)
            .Select(project => (JsonNode)new JsonObject
            {
                ["id"] = project.Id, ["name"] = project.Name, ["space"] = project.SpaceId, ["parent"] = project.ParentId, ["color"] = project.Color,
                ["favorite"] = project.IsFavorite, ["status"] = project.EffectiveStatus, ["integration"] = project.IntegrationId,
            }).ToArray();
        var labels = (await store.GetLabelsAsync()).OrderBy(label => label.Id, StringComparer.Ordinal)
            .Select(label => (JsonNode)new JsonObject { ["id"] = label.Id, ["name"] = label.Name, ["color"] = label.Color }).ToArray();
        var pending = (await store.GetPendingCompletionsAsync(IntegrationIds.Todoist)).OrderBy(item => item.Id, StringComparer.Ordinal)
            .Select(item => (JsonNode)new JsonObject { ["id"] = item.Id, ["task"] = item.TaskId, ["completed"] = item.Completed }).ToArray();
        var profile = new JsonPersonalCloudConnectionStore(connectionPath).Load();
        result["api"] = new JsonObject
        {
            ["tasks"] = new JsonArray(tasks), ["spaces"] = new JsonArray(spaces), ["projects"] = new JsonArray(projects),
            ["labels"] = new JsonArray(labels), ["pendingTodoistCompletions"] = new JsonArray(pending),
            ["personalCloud"] = profile is null ? null : new JsonObject
            {
                ["origin"] = profile.ServiceOrigin.AbsoluteUri, ["instance"] = profile.InstanceId, ["device"] = profile.DeviceId,
                ["artifact"] = profile.ArtifactVersion, ["connectedAt"] = profile.ConnectedAt.ToString("O", CultureInfo.InvariantCulture),
            },
        };
        return result;
    }

    public static List<string> Compare(JsonObject before, JsonObject after)
    {
        var problems = new List<string>();
        if (after["integrity"]?.GetValue<string>() != "ok") problems.Add($"integrity_check returned {after["integrity"]}");
        if (after["foreignKeys"]?.GetValue<int>() != 0) problems.Add($"{after["foreignKeys"]} foreign key violation(s)");
        foreach (var (name, value) in before["api"]!.AsObject())
            if (!JsonNode.DeepEquals(value, after["api"]![name]))
                problems.Add($"{name} changed:\n  before {value?.ToJsonString()}\n  after  {after["api"]![name]?.ToJsonString()}");
        foreach (var (name, value) in before["tables"]!.AsObject())
        {
            var later = after["tables"]![name];
            if (later?["missing"] is not null) { problems.Add($"table {name} no longer exists (had {value!["rows"]!.AsArray().Count} rows)"); continue; }
            if (later!["missingColumns"]!.AsArray().Count > 0) problems.Add($"table {name} lost columns {later["missingColumns"]!.ToJsonString()}");
            if (!JsonNode.DeepEquals(value!["rows"], later["rows"]))
                problems.Add($"table {name} rows changed: {value["rows"]!.AsArray().Count} before, {later["rows"]!.AsArray().Count} after");
        }
        return problems;
    }

    private static string? Date(DateOnly? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static JsonNode? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return ToNode(command.ExecuteScalar());
    }

    private static List<JsonObject> Rows(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<JsonObject>();
        while (reader.Read())
        {
            var row = new JsonObject();
            for (var index = 0; index < reader.FieldCount; index++)
                row[reader.GetName(index)] = ToNode(reader.IsDBNull(index) ? null : reader.GetValue(index));
            rows.Add(row);
        }
        return rows;
    }

    private static JsonNode? ToNode(object? value) => value switch
    {
        null or DBNull => null,
        byte[] bytes => JsonValue.Create(Convert.ToBase64String(bytes)),
        long number => JsonValue.Create(number),
        double number => JsonValue.Create(number),
        string text => JsonValue.Create(text),
        _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture)),
    };
}
