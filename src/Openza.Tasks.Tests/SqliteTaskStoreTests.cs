using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

public sealed class SqliteTaskStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-tasks-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    [Trait("Category", "WindowsSmoke")]
    public async Task Initialize_creates_clean_workspace_integrations_and_connections()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        var projects = await store.GetProjectsAsync();
        var integrations = await store.GetIntegrationsAsync();
        var connections = await store.GetProviderConnectionsAsync();

        Assert.Empty(projects);
        Assert.Contains(integrations, i => i.Id == IntegrationIds.Todoist);
        Assert.Contains(integrations, i => i.Id == IntegrationIds.MicrosoftToDo);
        Assert.Contains(integrations, i => i.Id == IntegrationIds.GitHub);
        Assert.DoesNotContain(integrations, i => i.Id == IntegrationIds.Obsidian);
        Assert.Contains(connections, c => c.Id == "local_default" && c.Status == "connected");
        Assert.Contains(connections, c => c.Id == "todoist_default" && c.Status == "disconnected");
        Assert.Contains(connections, c => c.Id == "mstodo_default" && c.Status == "disconnected");
        Assert.Contains(connections, c => c.Id == "github_default" && c.Status == "disconnected");
    }

    [Fact]
    public async Task Atomic_completion_rolls_back_provider_outbox_when_local_task_is_missing()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var pending = new PendingCompletion
        {
            Id = "completion_missing",
            TaskId = "missing",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "todoist-task",
            Completed = true,
            CompletedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.SetTaskCompletionWithPendingUpdateAsync("missing", completed: true, pending));

        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
    }

    [Fact]
    [Trait("Category", "WindowsSmoke")]
    public async Task Pending_write_summary_is_read_only_when_queue_tables_do_not_exist()
    {
        Directory.CreateDirectory(_directory);
        var databasePath = Path.Combine(_directory, "no-outbox-tables.db");
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA user_version = {SqliteTaskStore.CurrentSchemaVersion}";
            await command.ExecuteNonQueryAsync();
        }

        var store = new SqliteTaskStore(databasePath, readOnly: true);
        await store.InitializeAsync();
        var summary = await store.GetPendingProviderWriteSummaryAsync(IntegrationIds.Todoist);

        Assert.Equal(0, summary.Total);
    }

    [Fact]
    public async Task Initialize_makes_database_private_without_changing_an_existing_parent_on_unix()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var store = CreateStore();
        Directory.CreateDirectory(_directory);
        File.SetUnixFileMode(
            _directory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);

        await store.InitializeAsync();

        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute,
            File.GetUnixFileMode(_directory));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite,
            File.GetUnixFileMode(store.DatabasePath));
    }

    [Fact]
    public async Task Initialize_creates_current_schema_for_planning_and_sync_routes()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = store.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        await connection.OpenAsync();

        Assert.Equal(SqliteTaskStore.CurrentSchemaVersion, await ExecuteScalarAsync(connection, "PRAGMA user_version"));
        Assert.Equal(1L, await ExecuteScalarAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('tasks') WHERE name = 'revision'"));
        Assert.Equal(1L, await ExecuteScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'provider_connections'"));
        Assert.Equal(1L, await ExecuteScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'provider_source_items'"));
        Assert.Equal(1L, await ExecuteScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'sync_routes'"));
        Assert.Equal(1L, await ExecuteScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'sync_field_state'"));
        Assert.Equal(1L, await ExecuteScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'sync_operations'"));
        Assert.Equal(1L, await ExecuteScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'task_external_links'"));
        Assert.Equal(1L, await ExecuteScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'pending_task_date_updates'"));
        Assert.Equal(1L, await ExecuteScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'failed_provider_writes'"));
        Assert.Equal(1L, await ExecuteScalarAsync(connection, "SELECT COUNT(*) FROM pragma_table_info('tasks') WHERE name = 'source_description'"));
        Assert.Equal("'none'", await ExecuteScalarTextAsync(connection, "SELECT dflt_value FROM pragma_table_info('tasks') WHERE name = 'workflow_status'"));
        Assert.Equal("'active'", await ExecuteScalarTextAsync(connection, "SELECT dflt_value FROM pragma_table_info('projects') WHERE name = 'status'"));
    }

    [Fact]
    public async Task Task_external_links_roundtrip_without_changing_task_state()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_linked",
            Title = "Publish issue",
            Status = TaskItemStatus.Next,
        });

        await store.UpsertTaskExternalLinkAsync(new TaskExternalLinkInfo
        {
            Id = "link_1",
            TaskId = "task_linked",
            IntegrationId = IntegrationIds.GitHub,
            ConnectionId = "github_default",
            ExternalId = "openza/tasks#123",
            Kind = TaskExternalLinkKinds.Issue,
            DisplayName = "openza/tasks#123",
            Url = "https://github.com/openza/tasks/issues/123",
            MetadataJson = """{"number":123}""",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var links = await store.GetTaskExternalLinksAsync("task_linked");
        var task = await store.GetTaskAsync("task_linked");

        var link = Assert.Single(links);
        Assert.Equal(IntegrationIds.GitHub, link.IntegrationId);
        Assert.Equal("openza/tasks#123", link.DisplayName);
        Assert.Equal(TaskItemStatus.Next, task?.Status);
        Assert.True(task?.IsOpen);
    }

    [Fact]
    public async Task DeleteTaskExternalLink_removes_stored_link()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_link_delete",
            Title = "Remove issue link",
        });
        await store.UpsertTaskExternalLinkAsync(new TaskExternalLinkInfo
        {
            Id = "link_delete",
            TaskId = "task_link_delete",
            IntegrationId = IntegrationIds.GitHub,
            ConnectionId = "github_default",
            ExternalId = "openza/tasks#124",
            Kind = TaskExternalLinkKinds.Issue,
            DisplayName = "openza/tasks#124",
            Url = "https://github.com/openza/tasks/issues/124",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await store.DeleteTaskExternalLinkAsync("link_delete");

        Assert.Empty(await store.GetTaskExternalLinksAsync("task_link_delete"));
    }

    [Fact]
    public async Task MoveTaskToSpace_moves_task_and_preserves_local_metadata()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_target", Name = "Work" });
        await store.UpsertProjectAsync(new ProjectItem { Id = "project_default", Name = "Default project" });
        await store.UpsertLabelAsync(new LabelItem { Id = "label_focus", Name = "Focus" });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_move",
            Title = "Move me",
            ProjectId = "project_default",
            Status = TaskItemStatus.Completed,
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "todoist_1",
            SourceUrl = "https://app.todoist.com/app/task/123",
            PlannedOn = new DateOnly(2026, 5, 22),
            DeadlineOn = new DateOnly(2026, 5, 23),
            Notes = "Keep notes",
            LocalMetadataJson = """{"ack":"yes"}""",
            Labels = [new LabelItem { Id = "label_focus", Name = "Focus" }],
        });
        await store.UpsertTaskExternalLinkAsync(new TaskExternalLinkInfo
        {
            Id = "link_issue",
            TaskId = "task_move",
            IntegrationId = IntegrationIds.GitHub,
            ConnectionId = "github_default",
            ExternalId = "openza/tasks#1",
            Kind = TaskExternalLinkKinds.Issue,
            DisplayName = "openza/tasks#1",
            Url = "https://github.com/openza/tasks/issues/1",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_todoist_1",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "todoist_1",
            ProviderTaskId = "todoist_1",
            Title = "Move me",
            SourceUrl = "https://app.todoist.com/app/task/123",
            SuggestedSpaceId = SpaceIds.Default,
            CompletionState = TaskCompletionState.Completed,
            AdoptionState = ProviderSourceAdoptionStates.Adopted,
            AdoptedTaskId = "task_move",
        });

        await store.MoveTaskToSpaceAsync("task_move", "space_target");

        var moved = Assert.Single(await store.GetTasksAsync(new TaskQuery { SpaceId = "space_target", Kind = TaskListKind.All }));
        Assert.Equal("task_move", moved.Id);
        Assert.Null(moved.ProjectId);
        Assert.Equal(TaskItemStatus.Completed, moved.Status);
        Assert.Equal(IntegrationIds.Todoist, moved.SourceIntegrationId);
        Assert.Equal("todoist_1", moved.SourceExternalId);
        Assert.Equal("https://app.todoist.com/app/task/123", moved.SourceUrl);
        Assert.Equal(new DateOnly(2026, 5, 22), moved.PlannedOn);
        Assert.Equal(new DateOnly(2026, 5, 23), moved.DeadlineOn);
        Assert.Equal("Keep notes", moved.Notes);
        Assert.Equal("""{"ack":"yes"}""", moved.LocalMetadataJson);
        Assert.Single(moved.Labels, label => label.Id == "label_focus");
        Assert.Single(await store.GetTaskExternalLinksAsync("task_move"));
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        Assert.Equal("task_move", source.AdoptedTaskId);
        Assert.Equal("space_target", source.SuggestedSpaceId);
        Assert.Empty(await store.GetTasksAsync(new TaskQuery { SpaceId = SpaceIds.Default, Kind = TaskListKind.All }));
    }

    [Fact]
    public async Task LabelScopes_preserve_legacy_duplicates_and_remove_only_incompatible_links()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var global = new LabelItem { Id = "legacy_global", Name = "Legacy" };
        await store.UpsertLabelAsync(global);
        await using (var db = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await db.OpenAsync();
            var command = db.CreateCommand();
            command.CommandText = """
                ALTER TABLE labels DROP COLUMN space_id;
                """;
            await using var drop = db.CreateCommand();
            drop.CommandText = "DROP INDEX idx_labels_space_id";
            await drop.ExecuteNonQueryAsync();
            await command.ExecuteNonQueryAsync();
            command.CommandText = "INSERT INTO labels(id,integration_id,name,created_at) VALUES('legacy_duplicate','openza_tasks','LEGACY',0); PRAGMA user_version=20";
            await command.ExecuteNonQueryAsync();
        }
        await new SqliteTaskStore(store.DatabasePath).InitializeAsync();
        Assert.All(await store.GetLabelsAsync(), label => Assert.Null(label.SpaceId));
        Assert.Equal(new[] { "legacy_duplicate", "legacy_global" }, (await store.GetLabelsAsync()).Select(label => label.Id).Order());

        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_work", Name = "Work" });
        var work = new LabelItem { Id = "label_work", Name = "Focus", SpaceId = "space_work" };
        var personal = work with { Id = "label_personal", Name = "FOCUS", SpaceId = SpaceIds.Default };
        await store.UpsertLabelAsync(work);
        await store.UpsertLabelAsync(personal);
        await store.UpsertTaskAsync(new TaskItem { Id = "task_work", Title = "Work", SpaceId = "space_work", Labels = [global, work] });
        await store.UpsertTaskAsync(new TaskItem { Id = "task_personal", Title = "Personal", Labels = [personal] });
        await store.MoveTaskToSpaceAsync("task_work", SpaceIds.Default);
        Assert.Equal(global.Id, Assert.Single((await store.GetTaskAsync("task_work"))!.Labels).Id);

        var changed = new LabelItem { Id = "label_shared", Name = "Shared" };
        await store.UpsertLabelAsync(changed);
        await store.SetTaskLabelsAsync("task_work", [global, changed]);
        var workOnly = changed with { SpaceId = "space_work" };
        Assert.Equal(1, Assert.Single(await store.ChangeLabelScopeAsync(workOnly, false)).Count);
        Assert.Contains((await store.GetTaskAsync("task_work"))!.Labels, label => label.Id == changed.Id);
        Assert.Empty(await store.ChangeLabelScopeAsync(workOnly, true));
        Assert.Equal(global.Id, Assert.Single((await store.GetTaskAsync("task_work"))!.Labels).Id);
    }

    [Fact]
    public async Task MoveTaskToSpace_moves_parent_with_subtask_tree()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_target", Name = "Work" });
        await store.UpsertProjectAsync(new ProjectItem { Id = "project_default", Name = "Default project" });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_parent",
            Title = "Parent",
            ProjectId = "project_default",
            Status = TaskItemStatus.Next,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_child",
            Title = "Child",
            ParentId = "task_parent",
            ProjectId = "project_default",
            Status = TaskItemStatus.Waiting,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_grandchild",
            Title = "Grandchild",
            ParentId = "task_child",
            ProjectId = "project_default",
            Status = TaskItemStatus.Someday,
        });
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_grandchild",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "todoist_grandchild",
            ProviderTaskId = "todoist_grandchild",
            Title = "Grandchild",
            SuggestedSpaceId = SpaceIds.Default,
            AdoptionState = ProviderSourceAdoptionStates.Adopted,
            AdoptedTaskId = "task_grandchild",
        });

        await store.MoveTaskToSpaceAsync("task_parent", "space_target");

        var moved = await store.GetTasksAsync(new TaskQuery { SpaceId = "space_target", Kind = TaskListKind.All, IncludeSubtasks = true });
        var parent = Assert.Single(moved, task => task.Id == "task_parent");
        var child = Assert.Single(moved, task => task.Id == "task_child");
        var grandchild = Assert.Single(moved, task => task.Id == "task_grandchild");
        Assert.Null(parent.ProjectId);
        Assert.Null(child.ProjectId);
        Assert.Null(grandchild.ProjectId);
        Assert.Null(parent.ParentId);
        Assert.Equal("task_parent", child.ParentId);
        Assert.Equal("task_child", grandchild.ParentId);
        Assert.Equal(TaskItemStatus.Next, parent.Status);
        Assert.Equal(TaskItemStatus.Waiting, child.Status);
        Assert.Equal(TaskItemStatus.Someday, grandchild.Status);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        Assert.Equal("space_target", source.SuggestedSpaceId);
    }

    [Fact]
    public async Task MoveTaskToSpace_clears_parent_when_moving_subtask_alone()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_target", Name = "Work" });
        await store.UpsertTaskAsync(new TaskItem { Id = "task_parent", Title = "Parent" });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_child",
            Title = "Child",
            ParentId = "task_parent",
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceConnectionId = "todoist_default",
            SourceExternalId = "remote_child",
        });
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_parent",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_parent",
            ProviderTaskId = "remote_parent",
            Title = "Parent",
            AdoptionState = ProviderSourceAdoptionStates.Adopted,
            AdoptedTaskId = "task_parent",
        });
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_child",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_child",
            ProviderTaskId = "remote_child",
            ParentExternalId = "remote_parent",
            Title = "Child",
            SuggestedSpaceId = SpaceIds.Default,
            AdoptionState = ProviderSourceAdoptionStates.Adopted,
            AdoptedTaskId = "task_child",
        });

        await store.MoveTaskToSpaceAsync("task_child", "space_target");
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_child",
            ProviderTaskId = "remote_child",
            ParentExternalId = "remote_parent",
            Title = "Child refreshed",
            SuggestedSpaceId = SpaceIds.Default,
        });

        var parent = await store.GetTaskAsync("task_parent");
        var child = await store.GetTaskAsync("task_child");
        Assert.NotNull(parent);
        Assert.NotNull(child);
        Assert.Equal(SpaceIds.Default, parent.SpaceId);
        Assert.Equal("space_target", child.SpaceId);
        Assert.Null(child.ParentId);
        var childSource = Assert.Single(
            await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true),
            source => source.ExternalId == "remote_child");
        Assert.Equal("space_target", childSource.SuggestedSpaceId);
    }

    [Fact]
    public async Task MoveProject_treats_a_missing_task_parent_as_a_root()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var project = new ProjectItem { Id = "project_orphan_move", Name = "Garden" };
        var target = new SpaceItem { Id = "space_orphan_move", Name = "Work" };
        var task = new TaskItem { Id = "task_orphan_move", Title = "Water", ProjectId = project.Id, ParentId = "task_missing_parent" };
        await store.UpsertSpaceAsync(target);
        await store.UpsertProjectAsync(project);
        await store.UpsertTaskAsync(task);
        Assert.Equal(task.ParentId, (await store.GetTaskAsync(task.Id))!.ParentId);

        var preview = await store.PreviewProjectMoveAsync(project.Id, target.Id);
        Assert.Empty(preview.BlockedTasks);
        Assert.Equal(0, preview.SubtaskCount);
        await store.MoveProjectAsync(project.Id, target.Id, null, null);
        var moved = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal(target.Id, moved.SpaceId);
        Assert.Null(moved.ParentId);
    }

    [Fact]
    public async Task MoveProject_skips_a_child_already_in_another_space()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        foreach (var id in new[] { "space_project_source", "space_project_target" })
            await store.UpsertSpaceAsync(new SpaceItem { Id = id, Name = id });
        var project = new ProjectItem { Id = "project_cross_space", Name = "Trees", SpaceId = "space_project_source" };
        await store.UpsertProjectAsync(project);
        var parent = new TaskItem { Id = "task_cross_parent", Title = "Parent", SpaceId = project.SpaceId, ProjectId = project.Id };
        var child = new TaskItem { Id = "task_cross_child", Title = "Child", ParentId = parent.Id };
        await store.UpsertTaskAsync(parent);
        await store.UpsertTaskAsync(child);

        Assert.Equal(1, (await store.PreviewProjectMoveAsync(project.Id, "space_project_target")).TaskCount);
        await store.MoveProjectAsync(project.Id, "space_project_target", null, null);
        Assert.Equal("space_project_target", (await store.GetTaskAsync(parent.Id))!.SpaceId);
        var untouched = (await store.GetTaskAsync(child.Id))!;
        Assert.Equal((SpaceIds.Default, parent.Id), (untouched.SpaceId, untouched.ParentId));
    }

    [Fact]
    public async Task MoveProject_rejects_splitting_a_provider_task_tree()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var target = new SpaceItem { Id = "space_project_tree", Name = "Work" };
        var project = new ProjectItem { Id = "project_tree", Name = "Trees" };
        await store.UpsertSpaceAsync(target);
        await store.UpsertProjectAsync(project);
        ProviderSourceItem Source(string id, string? parent = null) => new()
        {
            IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "todoist_default",
            ExternalId = id, ProviderTaskId = id, ParentExternalId = parent, Title = id,
        };
        var parentSource = Source("tree_parent") with { Id = "source_tree_parent" };
        var childSource = Source("tree_child", "tree_parent");
        await store.UpsertProviderSourceItemAsync(parentSource);
        var parent = (await store.AdoptProviderSourceItemAsync(parentSource.Id))!;
        await store.UpsertProviderSourceItemAsync(childSource);
        await store.UpsertProviderSourceItemAsync(Source("tree_sibling", "tree_parent"));
        var children = (await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All, IncludeSubtasks = true }))
            .Where(task => task.ParentId == parent.Id).ToArray();
        var child = children.Single(task => task.Title == "tree_child");
        var sibling = children.Single(task => task.Title == "tree_sibling");
        await store.UpsertTaskAsync(child with { ProjectId = project.Id });

        var preview = await store.PreviewProjectMoveAsync(project.Id, target.Id);
        Assert.Equal(1, preview.TaskCount);
        Assert.Equal(new ProjectMoveBlockedTask(child.Id, child.Title, parent.Id, parent.Title), Assert.Single(preview.BlockedTasks));
        var error = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => store.MoveProjectAsync(project.Id, target.Id, null, null));
        Assert.Equal("'tree_child' is a subtask of 'tree_parent', which isn't in this project. Move or detach it first.", error.Message);
        await store.UpsertProviderSourceItemAsync(childSource with { Title = "Refreshed" });
        Assert.Equal(SpaceIds.Default, (await store.GetProjectAsync(project.Id))!.SpaceId);
        Assert.Equal(SpaceIds.Default, (await store.GetTaskAsync(parent.Id))!.SpaceId);
        var moved = (await store.GetTaskAsync(child.Id))!;
        Assert.Equal(("Refreshed", SpaceIds.Default, project.Id, parent.Id), (moved.Title, moved.SpaceId, moved.ProjectId, moved.ParentId));
        var movedSibling = (await store.GetTaskAsync(sibling.Id))!;
        Assert.Equal((SpaceIds.Default, parent.Id), (movedSibling.SpaceId, movedSibling.ParentId));
    }

    [Fact]
    public async Task MoveProject_preserves_archived_children_and_merges_shared_scoped_labels()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        const string destination = "space_move_project";
        await store.UpsertSpaceAsync(new SpaceItem { Id = destination, Name = "Work" });
        var root = new ProjectItem { Id = "project_move_root", Name = "Garden" };
        var child = new ProjectItem { Id = "project_move_child", Name = "Plants", ParentId = root.Id,
            Status = ProjectLifecycleStates.Archived, IsArchived = true };
        await store.UpsertProjectAsync(root);
        await store.UpsertProjectAsync(child);
        await store.UpsertProjectAsync(new ProjectItem { Id = "project_move_clash", Name = "garden", SpaceId = destination });
        var shared = new LabelItem { Id = "label_move_shared", Name = "Focus", SpaceId = SpaceIds.Default };
        var target = new LabelItem { Id = "label_move_target", Name = "Focus", SpaceId = destination };
        await store.UpsertLabelAsync(shared);
        await store.UpsertLabelAsync(target);
        var task = new TaskItem { Id = "task_project_move", Title = "Plant", ProjectId = child.Id, Notes = "Keep" };
        var subtask = new TaskItem { Id = "task_project_sub", Title = "Water", ParentId = task.Id };
        var outside = new TaskItem { Id = "task_project_stays", Title = "Stay" };
        foreach (var item in new[] { task, subtask, outside })
            await store.UpsertTaskAsync(item);
        await store.SetTaskLabelsAsync(task.Id, [shared]);
        await store.SetTaskLabelsAsync(outside.Id, [shared]);

        var preview = await store.PreviewProjectMoveAsync(root.Id, destination);
        Assert.Equal(2, preview.TaskCount);
        Assert.Equal(1, preview.SubtaskCount);
        Assert.Equal(1, preview.ChildProjectCount);
        Assert.Equal(["Focus"], preview.Labels);
        Assert.True(preview.HasLabelMerges);
        Assert.Equal(["Garden"], preview.NameClashes);
        Assert.Equal(SpaceIds.Default, (await store.GetProjectAsync(root.Id))!.SpaceId);

        await store.MoveProjectAsync(root.Id, destination, "Garden moved", null);
        Assert.Equal(destination, (await store.GetProjectAsync(root.Id))!.SpaceId);
        Assert.Equal(root.Id, (await store.GetProjectAsync(child.Id))!.ParentId);
        Assert.Equal(ProjectLifecycleStates.Archived, (await store.GetProjectAsync(child.Id))!.EffectiveStatus);
        var moved = (await store.GetTaskAsync(task.Id))!;
        Assert.Equal((destination, child.Id, "Keep"), (moved.SpaceId, moved.ProjectId, moved.Notes));
        Assert.Equal(target.Id, Assert.Single(moved.Labels).Id);
        Assert.Equal(shared.Id, Assert.Single((await store.GetTaskAsync(outside.Id))!.Labels).Id);
        Assert.Equal((destination, task.Id), ((await store.GetTaskAsync(subtask.Id))!.SpaceId, (await store.GetTaskAsync(subtask.Id))!.ParentId));
    }

    [Fact]
    public async Task MoveTaskToSpace_rejects_missing_or_archived_space()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task_move", Title = "Move me" });
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_archived", Name = "Old", IsArchived = true });

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.MoveTaskToSpaceAsync("task_move", "space_missing"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.MoveTaskToSpaceAsync("task_move", "space_archived"));

        var task = await store.GetTaskAsync("task_move");
        Assert.NotNull(task);
        Assert.Equal(SpaceIds.Default, task.SpaceId);
    }

    [Fact]
    public async Task UpsertTask_roundtrips_labels_and_filters_today()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var label = new LabelItem { Id = "label_test", Name = "test", IntegrationId = IntegrationIds.Local };
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_1",
            Title = "Today task",
            Priority = 1,
            PlannedOn = DateOnly.FromDateTime(DateTimeOffset.Now.LocalDateTime),
            Labels = [label],
        });

        var today = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Today });

        var task = Assert.Single(today);
        Assert.Equal("Today task", task.Title);
        Assert.Equal("test", Assert.Single(task.Labels).Name);
    }

    [Fact]
    public async Task GetTasks_applies_sort_direction()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_alpha",
            Title = "Alpha",
            CreatedAt = new DateTimeOffset(2026, 5, 1, 8, 0, 0, TimeSpan.Zero),
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_beta",
            Title = "Beta",
            CreatedAt = new DateTimeOffset(2026, 5, 2, 8, 0, 0, TimeSpan.Zero),
        });

        var ascending = await store.GetTasksAsync(new TaskQuery
        {
            Kind = TaskListKind.All,
            SortMode = TaskSortMode.Title,
            SortDirection = TaskSortDirection.Ascending,
        });
        var descending = await store.GetTasksAsync(new TaskQuery
        {
            Kind = TaskListKind.All,
            SortMode = TaskSortMode.Title,
            SortDirection = TaskSortDirection.Descending,
        });
        var newestFirst = await store.GetTasksAsync(new TaskQuery
        {
            Kind = TaskListKind.All,
            SortMode = TaskSortMode.CreatedNewest,
            SortDirection = TaskSortDirection.Ascending,
        });
        var oldestFirst = await store.GetTasksAsync(new TaskQuery
        {
            Kind = TaskListKind.All,
            SortMode = TaskSortMode.CreatedNewest,
            SortDirection = TaskSortDirection.Descending,
        });

        Assert.Equal(["Alpha", "Beta"], ascending.Select(task => task.Title));
        Assert.Equal(["Beta", "Alpha"], descending.Select(task => task.Title));
        Assert.Equal(["Beta", "Alpha"], newestFirst.Select(task => task.Title));
        Assert.Equal(["Alpha", "Beta"], oldestFirst.Select(task => task.Title));
    }

    [Fact]
    public async Task GetTaskListRefreshSnapshot_matches_existing_task_and_count_queries()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_alpha",
            Name = "Alpha",
            IntegrationId = IntegrationIds.Local,
        });
        var label = new LabelItem
        {
            Id = "label_focus",
            Name = "focus",
            IntegrationId = IntegrationIds.Local,
        };
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_inbox",
            Title = "Inbox task",
            WorkflowStatus = TaskWorkflowStatus.Inbox,
            Priority = 3,
            Labels = [label],
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_project",
            Title = "Project task",
            ProjectId = "project_alpha",
            WorkflowStatus = TaskWorkflowStatus.Next,
            Priority = 2,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_child",
            Title = "Child task",
            ParentId = "task_project",
            WorkflowStatus = TaskWorkflowStatus.Next,
            Priority = 2,
        });

        var query = new TaskQuery
        {
            Kind = TaskListKind.Open,
            SortMode = TaskSortMode.PriorityThenDate,
        };

        var snapshot = await store.GetTaskListRefreshSnapshotAsync(query);
        var visible = await store.GetTasksAsync(query);
        var allSpaceTasks = await store.GetTasksAsync(new TaskQuery
        {
            Kind = TaskListKind.All,
            IncludeSubtasks = true,
        });
        var counts = await store.GetTaskCountsAsync();

        Assert.Equal(visible.Select(task => task.Id), snapshot.VisibleTasks.Select(task => task.Id));
        Assert.Equal(allSpaceTasks.Select(task => task.Id), snapshot.AllSpaceTasks.Select(task => task.Id));
        Assert.Equal(counts.Inbox, snapshot.Counts.Inbox);
        Assert.Equal(counts.NextActions, snapshot.Counts.NextActions);
        Assert.Equal(counts.Open, snapshot.Counts.Open);
        Assert.Equal(counts.All, snapshot.Counts.All);
        Assert.Equal(counts.ActiveByProject, snapshot.Counts.ActiveByProject);
        Assert.Equal("focus", Assert.Single(snapshot.VisibleTasks.First(task => task.Id == "task_inbox").Labels).Name);
    }

    [Fact]
    public async Task Date_smart_lists_include_planned_deadline_and_routine_facets()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var today = DateOnly.FromDateTime(DateTimeOffset.Now.LocalDateTime);

        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_planned",
            Title = "Planned today",
            PlannedOn = today,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_deadline",
            Title = "Deadline today",
            DeadlineOn = today,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_routine",
            Title = "Routine today",
            PlannedOn = today,
            RecurrenceRule = "every day",
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_overdue_plan",
            Title = "Missed plan",
            PlannedOn = today.AddDays(-1),
        });

        var todayTasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Today });
        var nonRepeatingTasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Today, RepeatScope = TaskRepeatScope.Exclude });
        var routineTasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Today, RepeatScope = TaskRepeatScope.Only });
        var overdueTasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Overdue });
        var calendarTasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Calendar });

        Assert.Equal(new[] { "task_deadline", "task_planned", "task_routine" }, todayTasks.Select(task => task.Id).OrderBy(id => id));
        Assert.Equal(new[] { "task_deadline", "task_planned" }, nonRepeatingTasks.Select(task => task.Id).OrderBy(id => id));
        Assert.Equal("task_routine", Assert.Single(routineTasks).Id);
        Assert.Equal("task_overdue_plan", Assert.Single(overdueTasks).Id);
        Assert.Equal(4, calendarTasks.Count);
    }

    [Fact]
    public async Task UpsertTask_clears_stale_planned_time_when_planned_date_disagrees()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var today = DateOnly.FromDateTime(DateTimeOffset.Now.LocalDateTime);

        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_future_date_stale_time",
            Title = "Future date with stale time",
            PlannedOn = today.AddDays(5),
            PlannedAt = DateTimeOffset.Now.AddDays(-1),
        });

        var task = await store.GetTaskAsync("task_future_date_stale_time");
        var overdueTasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Overdue });

        Assert.NotNull(task);
        Assert.Equal(today.AddDays(5), task.PlannedOn);
        Assert.Null(task.PlannedAt);
        Assert.Empty(overdueTasks);
    }

    [Fact]
    public async Task Initialize_cleans_existing_stale_planned_time_when_planned_date_disagrees()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var today = DateOnly.FromDateTime(DateTimeOffset.Now.LocalDateTime);

        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_existing_stale_time",
            Title = "Existing stale time",
            PlannedOn = today.AddDays(5),
        });
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = store.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString()))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "UPDATE tasks SET planned_at = @planned_at WHERE id = 'task_existing_stale_time'";
            command.Parameters.AddWithValue("@planned_at", DateTimeOffset.Now.AddDays(-1).ToUnixTimeSeconds());
            await command.ExecuteNonQueryAsync();
        }

        await store.InitializeAsync();

        var task = await store.GetTaskAsync("task_existing_stale_time");
        var overdueTasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Overdue });
        var counts = await store.GetTaskCountsAsync();

        Assert.NotNull(task);
        Assert.Equal(today.AddDays(5), task.PlannedOn);
        Assert.Null(task.PlannedAt);
        Assert.Empty(overdueTasks);
        Assert.Equal(0, counts.Overdue);
    }

    [Fact]
    public async Task Startup_does_not_give_a_scheduled_task_a_date()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var start = new DateTimeOffset(2026, 5, 12, 9, 30, 0, TimeSpan.Zero);
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_block_only",
            Title = "Timeline block",
            ScheduledStart = start,
            ScheduledEnd = start.AddHours(1),
        });

        await store.InitializeAsync();

        var task = (await store.GetTaskAsync("task_block_only"))!;
        Assert.Null(task.PlannedOn);
        Assert.Null(task.PlannedAt);
        Assert.Equal(start, task.ScheduledStart);
        Assert.Equal(start.AddHours(1), task.ScheduledEnd);
    }

    [Fact]
    public async Task UpsertTask_roundtrips_completion_workflow_and_planner_fields()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var planned = new DateTimeOffset(2026, 5, 12, 0, 0, 0, TimeSpan.Zero);
        var scheduledStart = new DateTimeOffset(2026, 5, 12, 9, 30, 0, TimeSpan.Zero);
        var scheduledEnd = scheduledStart.AddMinutes(45);

        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_planner",
            Title = "Plan the day",
            Notes = "Local task notes",
            CompletionState = TaskCompletionState.Open,
            WorkflowStatus = TaskWorkflowStatus.Waiting,
            PlannedOn = DateOnly.FromDateTime(planned.LocalDateTime),
            PlannedAt = planned,
            DeadlineOn = DateOnly.FromDateTime(planned.AddDays(1).LocalDateTime),
            ScheduledStart = scheduledStart,
            ScheduledEnd = scheduledEnd,
            DurationMinutes = 45,
            RecurrenceRule = "FREQ=WEEKLY;BYDAY=MO",
            SourceMetadataJson = """{"provider":"test"}""",
            LocalMetadataJson = """{"local":true}""",
        });

        var task = await store.GetTaskAsync("task_planner");

        Assert.NotNull(task);
        Assert.Null(task.Description);
        Assert.Null(task.SourceDescription);
        Assert.Equal("Local task notes", task.Notes);
        Assert.Equal(TaskCompletionState.Open, task.CompletionState);
        Assert.Equal(TaskWorkflowStatus.Waiting, task.WorkflowStatus);
        Assert.Equal(TaskItemStatus.Waiting, task.Status);
        Assert.Equal(DateOnly.FromDateTime(planned.LocalDateTime), task.PlannedOn);
        Assert.Equal(planned, task.PlannedAt);
        Assert.Equal(DateOnly.FromDateTime(planned.AddDays(1).LocalDateTime), task.DeadlineOn);
        Assert.Equal(scheduledStart, task.ScheduledStart);
        Assert.Equal(scheduledEnd, task.ScheduledEnd);
        Assert.Equal(45, task.DurationMinutes);
        Assert.Equal("FREQ=WEEKLY;BYDAY=MO", task.RecurrenceRule);
        Assert.Equal("""{"provider":"test"}""", task.SourceMetadataJson);
        Assert.Equal("""{"local":true}""", task.LocalMetadataJson);
    }

    [Fact]
    public void TaskItem_defaults_to_open_inbox_workflow_status()
    {
        var task = new TaskItem
        {
            Id = "task_default",
            Title = "Default task",
        };

        Assert.Equal(TaskCompletionState.Open, task.CompletionState);
        Assert.Equal(TaskWorkflowStatus.Inbox, task.WorkflowStatus);
        Assert.Equal(TaskItemStatus.Inbox, task.Status);
    }

    [Fact]
    public async Task GetTasks_filters_by_label()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var target = new LabelItem { Id = "label_target", Name = "target", IntegrationId = IntegrationIds.Local };
        var other = new LabelItem { Id = "label_other", Name = "other", IntegrationId = IntegrationIds.Local };

        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_target",
            Title = "Target task",
            Labels = [target],
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_other",
            Title = "Other task",
            Labels = [other],
        });

        var tasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All, LabelId = "label_target" });

        var task = Assert.Single(tasks);
        Assert.Equal("task_target", task.Id);
    }

    [Fact]
    public async Task UpsertTask_reuses_existing_label_name_when_unique_name_index_exists()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertLabelAsync(new LabelItem
        {
            Id = "label_important",
            Name = "important",
            IntegrationId = IntegrationIds.Local,
        });
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = store.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString()))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "CREATE UNIQUE INDEX IF NOT EXISTS ux_labels_name_test ON labels(name)";
            await command.ExecuteNonQueryAsync();
        }

        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_existing_label",
            Title = "Existing label",
            Labels =
            [
                new LabelItem
                {
                    Id = "label_new_important",
                    Name = "important",
                    IntegrationId = IntegrationIds.Local,
                },
            ],
        });

        var task = Assert.Single(await store.GetTasksAsync(new TaskQuery { LabelId = "label_important" }));
        Assert.Equal("task_existing_label", task.Id);
        Assert.Equal("label_important", Assert.Single(task.Labels).Id);
    }

    [Fact]
    public async Task NextActions_shows_only_explicit_next_tasks()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_next",
            Title = "Next task",
            Status = TaskItemStatus.Next,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_labeled",
            Title = "Labeled but not next",
            Labels = [new LabelItem { Id = "label_next", Name = "next", IntegrationId = IntegrationIds.Local }],
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_done",
            Title = "Completed next task",
            Status = TaskItemStatus.Completed,
        });

        var tasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.NextActions });

        var task = Assert.Single(tasks);
        Assert.Equal("task_next", task.Id);
    }

    [Fact]
    public async Task Inbox_shows_capture_tasks_without_project_only()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_inbox",
            Title = "Clarify me",
            Status = TaskItemStatus.Inbox,
        });
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "proj_work",
            Name = "Work",
            IntegrationId = IntegrationIds.Local,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_project",
            Title = "Project support",
            ProjectId = "proj_work",
            Status = TaskItemStatus.None,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_project_inbox",
            Title = "Project inbox should still need clarification",
            ProjectId = "proj_work",
            Status = TaskItemStatus.Inbox,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_waiting",
            Title = "Waiting",
            Status = TaskItemStatus.Waiting,
        });

        var tasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Inbox });

        Assert.Equal(new[] { "task_inbox" }, tasks.Select(task => task.Id).ToArray());
    }

    [Fact]
    public async Task AdoptProviderSourceItem_adds_one_time_open_source_task_to_inbox()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_todoist_1",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_1",
            ProviderTaskId = "remote_1",
            Title = "Clarify provider task",
            Description = "Remote task description",
            SourceProjectName = "Todoist Inbox",
            CompletionState = TaskCompletionState.Open,
        });

        var added = await store.AdoptProviderSourceItemAsync("source_todoist_1");
        var inbox = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Inbox });

        Assert.NotNull(added);
        var task = Assert.Single(inbox);
        Assert.Equal(added.Id, task.Id);
        Assert.Equal(IntegrationIds.Local, task.IntegrationId);
        Assert.Equal(TaskItemStatus.Inbox, task.Status);
        Assert.Null(task.ProjectId);
        Assert.Null(task.Description);
        Assert.Equal("Remote task description", task.SourceDescription);
        Assert.Equal(IntegrationIds.Todoist, task.SourceIntegrationId);
        Assert.Equal("Todoist Inbox", task.SourceProjectName);
    }

    [Fact]
    public async Task ProviderSource_refresh_updates_source_description_without_overwriting_openza_notes()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var localLabel = new LabelItem
        {
            Id = "label_local",
            IntegrationId = IntegrationIds.Local,
            Name = "local",
        };
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_todoist_description",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_description",
            ProviderTaskId = "remote_description",
            Title = "Provider task",
            Description = "Remote description v1",
        });
        var adopted = await store.AdoptProviderSourceItemAsync("source_todoist_description");
        Assert.NotNull(adopted);
        await store.UpsertTaskAsync(adopted with
        {
            Notes = "Openza notes",
            Labels = [localLabel],
        });

        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_todoist_description",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_description",
            ProviderTaskId = "remote_description",
            Title = "Provider task updated",
            Description = "Remote description v2",
        });

        var task = await store.GetTaskAsync(adopted.Id);

        Assert.NotNull(task);
        Assert.Null(task.Description);
        Assert.Equal("Remote description v2", task.SourceDescription);
        Assert.Equal("Openza notes", task.Notes);
        Assert.Equal("local", Assert.Single(task.Labels).Name);
    }

    [Fact]
    public async Task AdoptProviderSourceItem_adds_recurring_dated_source_task_with_no_status()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_todoist_recurring",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_recurring",
            ProviderTaskId = "remote_recurring",
            Title = "Pay monthly bill",
            SourceProjectName = "Bills",
            CompletionState = TaskCompletionState.Open,
            PlannedOn = new DateOnly(2026, 6, 6),
            RecurrenceRule = "every 6th",
        });

        var added = await store.AdoptProviderSourceItemAsync("source_todoist_recurring");
        var inbox = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Inbox });
        var all = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All });

        Assert.NotNull(added);
        Assert.Empty(inbox);
        var task = Assert.Single(all);
        Assert.Equal(added.Id, task.Id);
        Assert.Equal(TaskWorkflowStatus.None, task.WorkflowStatus);
        Assert.Equal(TaskCompletionState.Open, task.CompletionState);
        Assert.Equal(new DateOnly(2026, 6, 6), task.PlannedOn);
        Assert.Equal("every 6th", task.SourceRecurrenceRule);
        Assert.Null(task.RecurrenceRule);

        // The date does the work: Calendar always, Today on its day, Overdue once missed,
        // and never the action lists.
        Assert.Equal(added.Id, Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Calendar })).Id);
        foreach (var kind in new[] { TaskListKind.NextActions, TaskListKind.Waiting, TaskListKind.Someday })
        {
            Assert.Empty(await store.GetTasksAsync(new TaskQuery { Kind = kind }));
        }
        Assert.Single(TaskListProjection.Build(all, new TaskQuery { Kind = TaskListKind.Today }, new DateOnly(2026, 6, 6)));
        Assert.Single(TaskListProjection.Build(all, new TaskQuery { Kind = TaskListKind.Overdue }, new DateOnly(2026, 6, 7)));
        Assert.Empty(TaskListProjection.Build(all, new TaskQuery { Kind = TaskListKind.Today }, new DateOnly(2026, 6, 5)));
    }

    [Theory]
    [InlineData(IntegrationIds.MicrosoftToDo, "mstodo_default")]
    [InlineData(IntegrationIds.Todoist, "todoist_default")]
    public async Task UpsertProviderSourceItem_leaves_recurring_dated_source_waiting_until_added(string integrationId, string connectionId)
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_recurring",
            IntegrationId = integrationId,
            ProviderConnectionId = connectionId,
            ExternalId = "remote_recurring",
            ProviderTaskId = "remote_recurring",
            Title = "Recurring bill",
            SuggestedSpaceId = SpaceIds.Default,
            PlannedOn = integrationId == IntegrationIds.Todoist ? new DateOnly(2026, 6, 6) : null,
            DeadlineOn = integrationId == IntegrationIds.MicrosoftToDo ? new DateOnly(2026, 6, 6) : null,
            RecurrenceRule = "every 6th",
        });

        var source = Assert.Single(await store.GetProviderSourceItemsAsync(integrationId, spaceId: SpaceIds.Default));
        Assert.Equal(ProviderSourceAdoptionStates.NotAdopted, source.AdoptionState);
        Assert.Null(source.AdoptedTaskId);
        Assert.Empty(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));

        var added = Assert.IsType<TaskItem>(await store.AdoptProviderSourceItemAsync(source.Id));
        Assert.Empty(await store.GetProviderSourceItemsAsync(integrationId, spaceId: SpaceIds.Default));
        Assert.Empty(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Inbox, SpaceId = SpaceIds.Default }));
        var task = Assert.Single(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All, SpaceId = SpaceIds.Default }));
        Assert.Equal(added.Id, task.Id);
        Assert.Equal(TaskWorkflowStatus.None, task.WorkflowStatus);
        Assert.Equal(source.PlannedOn, task.PlannedOn);
        Assert.Equal(source.DeadlineOn, task.DeadlineOn);
        Assert.Equal("every 6th", task.SourceRecurrenceRule);
        Assert.Null(task.RecurrenceRule);
    }

    [Fact]
    public async Task AdoptProviderSourceItem_uses_active_space_when_default_is_hidden()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = SpaceIds.Default, Name = "My space", IsArchived = true });
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_work", Name = "Work", SortOrder = 1 });

        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_todoist_visible_space",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_visible_space",
            ProviderTaskId = "remote_visible_space",
            Title = "Visible recurring bill",
            PlannedOn = new DateOnly(2026, 6, 6),
            RecurrenceRule = "every 6th",
        });

        var waiting = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        await store.AdoptProviderSourceItemAsync(waiting.Id);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        var workTasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All, SpaceId = "space_work" });
        var defaultTasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All, SpaceId = SpaceIds.Default });

        Assert.Equal(ProviderSourceAdoptionStates.Adopted, source.AdoptionState);
        Assert.Null(source.SuggestedSpaceId);
        Assert.Empty(defaultTasks);
        var task = Assert.Single(workTasks);
        Assert.Equal(source.AdoptedTaskId, task.Id);
        Assert.Equal("space_work", task.SpaceId);
        Assert.Equal(TaskWorkflowStatus.None, task.WorkflowStatus);
    }

    [Fact]
    public async Task DeleteTask_deletes_local_only_task()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_local_delete",
            Title = "Local delete",
        });

        await store.DeleteTaskAsync("task_local_delete");

        Assert.Null(await store.GetTaskAsync("task_local_delete"));
    }

    [Fact]
    public async Task DeleteTask_blocks_adopted_provider_link()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_linked_delete",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_linked_delete",
            ProviderTaskId = "remote_linked_delete",
            Title = "Linked delete",
        });
        var task = await store.AdoptProviderSourceItemAsync("source_linked_delete");
        Assert.NotNull(task);

        var exception = await Assert.ThrowsAsync<ProviderLinkedTaskDeleteException>(() => store.DeleteTaskAsync(task.Id));

        Assert.Equal(task.Id, exception.TaskId);
        Assert.Equal(IntegrationIds.Todoist, exception.Provider);
        Assert.NotNull(await store.GetTaskAsync(task.Id));
    }

    [Fact]
    public async Task DeleteTask_allows_delete_after_stale_provider_link_is_detached()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_stale_delete",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_stale_delete",
            ProviderTaskId = "remote_stale_delete",
            Title = "Stale delete",
        });
        var task = await store.AdoptProviderSourceItemAsync("source_stale_delete");
        Assert.NotNull(task);

        await store.DetachProviderSourceItemAsync("source_stale_delete");
        await store.DeleteTaskAsync(task.Id);

        Assert.Null(await store.GetTaskAsync(task.Id));
        Assert.Empty(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true, includeIgnored: true));
    }

    [Fact]
    public async Task UpsertProviderSourceItem_stores_provider_parent_reference()
    {
        var store = CreateStore();
        await store.InitializeAsync();

        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_child",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_child",
            ProviderTaskId = "remote_child",
            ParentExternalId = "remote_parent",
            Title = "Child source task",
        });

        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));

        Assert.Equal("remote_parent", source.ParentExternalId);
    }

    [Fact]
    public async Task UpsertProviderSourceItem_links_child_source_under_adopted_parent()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_parent",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_parent",
            ProviderTaskId = "remote_parent",
            Title = "Parent task",
        });
        var parent = await store.AdoptProviderSourceItemAsync("source_parent");

        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_child",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_child",
            ProviderTaskId = "remote_child",
            ParentExternalId = "remote_parent",
            Title = "Child task",
        });

        Assert.NotNull(parent);
        var childSource = Assert.Single(
            await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true),
            source => source.ExternalId == "remote_child");
        var child = await store.GetTaskAsync(childSource.AdoptedTaskId!);
        var visibleTasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All });

        Assert.Equal(ProviderSourceAdoptionStates.Adopted, childSource.AdoptionState);
        Assert.NotNull(child);
        Assert.Equal(parent.Id, child.ParentId);
        Assert.Equal(new[] { parent.Id, child.Id }, visibleTasks.Select(task => task.Id).ToArray());
    }

    [Fact]
    public async Task UpsertProviderSourceItem_does_not_nest_subtasks_under_subtasks()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_parent",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_parent",
            ProviderTaskId = "remote_parent",
            Title = "Parent task",
        });
        var parent = await store.AdoptProviderSourceItemAsync("source_parent");
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_child",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_child",
            ProviderTaskId = "remote_child",
            ParentExternalId = "remote_parent",
            Title = "Child task",
        });
        var childSource = Assert.Single(
            await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true),
            source => source.ExternalId == "remote_child");
        var child = await store.GetTaskAsync(childSource.AdoptedTaskId!);

        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_grandchild",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_grandchild",
            ProviderTaskId = "remote_grandchild",
            ParentExternalId = "remote_child",
            Title = "Grandchild stays in intake",
        });

        Assert.NotNull(parent);
        Assert.NotNull(child);
        Assert.Equal(parent.Id, child.ParentId);
        var grandchildSource = Assert.Single(
            await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true),
            source => source.ExternalId == "remote_grandchild");
        var visibleTasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All });

        Assert.Equal(ProviderSourceAdoptionStates.NotAdopted, grandchildSource.AdoptionState);
        Assert.Null(grandchildSource.AdoptedTaskId);
        Assert.Equal(new[] { parent.Id, child.Id }, visibleTasks.Select(task => task.Id).ToArray());
    }

    [Fact]
    public async Task Initialize_relinks_existing_imported_subtasks_from_source_snapshot()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_parent",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_parent",
            ProviderTaskId = "remote_parent",
            Title = "Parent task",
        });
        var parent = await store.AdoptProviderSourceItemAsync("source_parent");
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_child",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_child",
            ProviderTaskId = "remote_child",
            Title = "Existing child",
            SnapshotJson = """{"sourceTask":{"parentId":"remote_parent"}}""",
        });
        var child = await store.AdoptProviderSourceItemAsync("source_child");
        Assert.NotNull(parent);
        Assert.NotNull(child);
        Assert.Null(child.ParentId);

        await store.InitializeAsync();

        var relinked = await store.GetTaskAsync(child.Id);
        var childSource = Assert.Single(
            await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true),
            source => source.ExternalId == "remote_child");
        Assert.NotNull(relinked);
        Assert.Equal(parent.Id, relinked.ParentId);
        Assert.Equal("remote_parent", childSource.ParentExternalId);
    }

    [Fact]
    public async Task Initialize_relinked_subtasks_inherit_parent_workflow_context()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_parent",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_parent",
            ProviderTaskId = "remote_parent",
            Title = "Recurring parent",
            PlannedOn = new DateOnly(2026, 5, 15),
            RecurrenceRule = "every day",
        });
        var parent = await store.AdoptProviderSourceItemAsync("source_parent");
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_child",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_child",
            ProviderTaskId = "remote_child",
            Title = "Existing child",
            SnapshotJson = """{"sourceTask":{"parentId":"remote_parent"}}""",
        });
        var child = await store.AdoptProviderSourceItemAsync("source_child");
        Assert.NotNull(parent);
        Assert.NotNull(child);
        Assert.Equal(TaskWorkflowStatus.None, parent.WorkflowStatus);
        Assert.Equal(TaskWorkflowStatus.Inbox, child.WorkflowStatus);

        await store.InitializeAsync();

        var relinked = await store.GetTaskAsync(child.Id);
        var inbox = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Inbox });

        Assert.NotNull(relinked);
        Assert.Equal(parent.Id, relinked.ParentId);
        Assert.Equal(parent.SpaceId, relinked.SpaceId);
        Assert.Equal(parent.ProjectId, relinked.ProjectId);
        Assert.Equal(TaskWorkflowStatus.None, relinked.WorkflowStatus);
        Assert.Empty(inbox);
    }

    [Fact]
    public async Task Initialize_does_not_relink_existing_task_under_an_existing_subtask()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_parent",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_parent",
            ProviderTaskId = "remote_parent",
            Title = "Parent task",
        });
        var parent = await store.AdoptProviderSourceItemAsync("source_parent");
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_child",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_child",
            ProviderTaskId = "remote_child",
            Title = "Existing child",
            SnapshotJson = """{"sourceTask":{"parentId":"remote_parent"}}""",
        });
        var child = await store.AdoptProviderSourceItemAsync("source_child");
        Assert.NotNull(parent);
        Assert.NotNull(child);

        await store.InitializeAsync();
        child = await store.GetTaskAsync(child.Id);
        Assert.NotNull(child);
        Assert.Equal(parent.Id, child.ParentId);

        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_grandchild",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_grandchild",
            ProviderTaskId = "remote_grandchild",
            Title = "Existing grandchild",
            SnapshotJson = """{"sourceTask":{"parentId":"remote_child"}}""",
        });
        var grandchild = await store.AdoptProviderSourceItemAsync("source_grandchild");
        Assert.NotNull(grandchild);
        Assert.Null(grandchild.ParentId);

        await store.InitializeAsync();

        var unchangedGrandchild = await store.GetTaskAsync(grandchild.Id);
        Assert.NotNull(unchangedGrandchild);
        Assert.Null(unchangedGrandchild.ParentId);
    }

    [Fact]
    public async Task Task_counts_exclude_nested_subtasks()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_parent",
            Title = "Parent",
            Status = TaskItemStatus.Next,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_child",
            Title = "Child",
            ParentId = "task_parent",
            Status = TaskItemStatus.Next,
        });

        var counts = await store.GetTaskCountsAsync();
        var tasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All });

        Assert.Equal(1, counts.NextActions);
        Assert.Equal(1, counts.Open);
        Assert.Equal(1, counts.All);
        Assert.Equal(new[] { "task_parent", "task_child" }, tasks.Select(task => task.Id).ToArray());
    }

    [Fact]
    public async Task Read_only_store_initializes_and_queries_without_writing_database_directory()
    {
        if (OperatingSystem.IsWindows()) return;

        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem { Id = "task_read_only", Title = "Read only" });
        var directory = Path.GetDirectoryName(store.DatabasePath)!;
        var originalMode = File.GetUnixFileMode(directory);
        try
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var readOnlyStore = new SqliteTaskStore(store.DatabasePath, readOnly: true);

            await readOnlyStore.InitializeAsync();
            var task = Assert.Single(await readOnlyStore.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Open }));

            Assert.Equal("task_read_only", task.Id);
            Assert.False(File.Exists(Path.Combine(directory, ".runtime.lock")));
        }
        finally
        {
            File.SetUnixFileMode(directory, originalMode);
        }
    }

    [Fact]
    public async Task Initialize_moves_recurring_dated_inbox_tasks_to_no_status_when_upgrading_an_old_database()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_recurring_inbox",
            Title = "Monthly bill",
            WorkflowStatus = TaskWorkflowStatus.Inbox,
            PlannedOn = new DateOnly(2026, 6, 6),
            RecurrenceRule = "every 6th",
        });
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version = 3";
            await command.ExecuteNonQueryAsync();
        }

        await store.InitializeAsync();

        var inbox = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Inbox });
        var all = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All });

        Assert.Empty(inbox);
        Assert.Equal(TaskWorkflowStatus.None, Assert.Single(all).WorkflowStatus);
    }

    [Fact]
    public async Task Initialize_keeps_a_recurring_dated_task_in_inbox_on_a_current_database()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_recurring_inbox",
            Title = "Monthly bill",
            WorkflowStatus = TaskWorkflowStatus.Inbox,
            PlannedOn = new DateOnly(2026, 6, 6),
            RecurrenceRule = "every 6th",
        });

        await store.InitializeAsync();

        var inbox = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Inbox });
        Assert.Equal(TaskWorkflowStatus.Inbox, Assert.Single(inbox).WorkflowStatus);
    }

    [Fact]
    public async Task GetProviderSourceItems_includes_unrouted_source_items_in_space_intake()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_work", Name = "Work" });
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_personal", Name = "Personal" });
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_unrouted",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_unrouted",
            ProviderTaskId = "remote_unrouted",
            Title = "Unrouted provider task",
            SuggestedSpaceId = "space_removed",
        });
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_personal",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_personal",
            ProviderTaskId = "remote_personal",
            Title = "Personal provider task",
            SuggestedSpaceId = "space_personal",
        });

        var workItems = await store.GetProviderSourceItemsAsync(spaceId: "space_work");

        var item = Assert.Single(workItems);
        Assert.Equal("source_unrouted", item.Id);
        Assert.Null(item.SuggestedSpaceId);
    }

    [Fact]
    public async Task SkipProviderSourceItem_hides_source_item_without_creating_task()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_todoist_skip",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_skip",
            ProviderTaskId = "remote_skip",
            Title = "Do not bring into Openza",
            SourceProjectName = "Todoist Inbox",
        });

        var skipped = await store.SkipProviderSourceItemAsync("source_todoist_skip");

        Assert.True(skipped);
        Assert.Empty(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All }));
        var allSourceItems = await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true, includeIgnored: true);
        Assert.Equal(ProviderSourceAdoptionStates.Ignored, Assert.Single(allSourceItems).AdoptionState);
    }

    [Fact]
    public async Task DeleteProviderSourceItem_removes_not_adopted_intake_only()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_todoist_delete",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_delete",
            ProviderTaskId = "remote_delete",
            Title = "Stale intake task",
        });
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_todoist_adopted",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_adopted",
            ProviderTaskId = "remote_adopted",
            Title = "Adopted source",
        });
        var adoptedSource = await store.AdoptProviderSourceItemAsync("source_todoist_adopted");
        Assert.NotNull(adoptedSource);

        Assert.True(await store.DeleteProviderSourceItemAsync("source_todoist_delete"));
        Assert.False(await store.DeleteProviderSourceItemAsync("source_todoist_adopted"));
        Assert.Empty(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        Assert.NotNull(await store.GetTaskAsync(adoptedSource.Id));
    }

    [Fact]
    public async Task UpsertProviderSourceItem_relinks_missing_source_to_existing_wrapper()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_todoist_relink",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_relink",
            ProviderTaskId = "remote_relink",
            Title = "Remote title",
        });
        var adopted = await store.AdoptProviderSourceItemAsync("source_todoist_relink");
        Assert.NotNull(adopted);
        await store.UpsertTaskAsync(adopted with { Title = "Kept locally" });
        await store.DetachProviderSourceItemAsync("source_todoist_relink");

        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_todoist_relink",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_relink",
            ProviderTaskId = "remote_relink",
            Title = "Remote title updated",
        });

        var task = await store.GetTaskAsync(adopted.Id);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist, includeAdopted: true));
        Assert.NotNull(task);
        Assert.Equal("Remote title updated", task.Title);
        Assert.True(task.HasProviderSource);
        Assert.Equal(ProviderSourceAdoptionStates.Adopted, source.AdoptionState);
        Assert.Equal(adopted.Id, source.AdoptedTaskId);
    }

    [Fact]
    public async Task UnskipProviderSourceItem_restores_skipped_item_to_waiting_intake()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProviderSourceItemAsync(new ProviderSourceItem
        {
            Id = "source_todoist_restore",
            IntegrationId = IntegrationIds.Todoist,
            ProviderConnectionId = "todoist_default",
            ExternalId = "remote_restore",
            ProviderTaskId = "remote_restore",
            Title = "Bring back",
        });
        Assert.True(await store.SkipProviderSourceItemAsync("source_todoist_restore"));

        var restored = await store.UnskipProviderSourceItemAsync("source_todoist_restore");

        Assert.True(restored);
        var source = Assert.Single(await store.GetProviderSourceItemsAsync(IntegrationIds.Todoist));
        Assert.Equal(ProviderSourceAdoptionStates.NotAdopted, source.AdoptionState);
    }

    [Fact]
    public async Task GetTaskCounts_returns_smart_list_and_project_counts()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_a",
            Name = "Project A",
            IntegrationId = IntegrationIds.Local,
        });
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_b",
            Name = "Project B",
            IntegrationId = IntegrationIds.Local,
        });

        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_today",
            Title = "Today",
            ProjectId = "project_a",
            PlannedOn = DateOnly.FromDateTime(DateTimeOffset.Now.LocalDateTime),
            Status = TaskItemStatus.Next,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_overdue",
            Title = "Overdue",
            ProjectId = "project_a",
            DeadlineOn = DateOnly.FromDateTime(DateTimeOffset.Now.AddDays(-1).LocalDateTime),
            Status = TaskItemStatus.None,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_inbox",
            Title = "Inbox",
            Status = TaskItemStatus.Inbox,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_project_inbox",
            Title = "Assigned inbox task",
            ProjectId = "project_b",
            Status = TaskItemStatus.Inbox,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_waiting",
            Title = "Waiting",
            Status = TaskItemStatus.Waiting,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_someday",
            Title = "Someday",
            Status = TaskItemStatus.Someday,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_done",
            Title = "Completed",
            ProjectId = "project_a",
            Status = TaskItemStatus.Completed,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_other",
            Title = "Other project",
            ProjectId = "project_b",
            Status = TaskItemStatus.None,
        });

        var counts = await store.GetTaskCountsAsync();

        Assert.Equal(1, counts.Inbox);
        Assert.Equal(1, counts.NextActions);
        Assert.Equal(1, counts.Waiting);
        Assert.Equal(1, counts.Someday);
        Assert.Equal(1, counts.Today);
        Assert.Equal(2, counts.Calendar);
        Assert.Equal(1, counts.Overdue);
        Assert.Equal(7, counts.Open);
        Assert.Equal(8, counts.All);
        Assert.Equal(1, counts.Completed);
        Assert.Equal(2, counts.ActiveByProject["project_a"]);
        Assert.Equal(2, counts.ActiveByProject["project_b"]);
        Assert.Equal(1, counts.NextByProject["project_a"]);
        Assert.Equal(0, counts.NextByProject["project_b"]);
    }

    [Fact]
    public async Task Project_lifecycle_roundtrips_and_archived_projects_are_hidden_by_default()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_active",
            Name = "Active",
            IntegrationId = IntegrationIds.Local,
            Status = ProjectLifecycleStates.Active,
        });
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_completed",
            Name = "Completed",
            IntegrationId = IntegrationIds.Local,
            Status = ProjectLifecycleStates.Completed,
        });
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_archived",
            Name = "Archived",
            IntegrationId = IntegrationIds.Local,
            Status = ProjectLifecycleStates.Archived,
            IsArchived = true,
        });

        var visibleProjects = await store.GetProjectsAsync();
        var allProjects = await store.GetProjectsAsync(includeArchived: true);

        Assert.Contains(visibleProjects, project => project.Id == "project_active" && project.IsActive);
        Assert.Contains(visibleProjects, project => project.Id == "project_completed" && project.IsCompleted);
        Assert.DoesNotContain(visibleProjects, project => project.Id == "project_archived");
        Assert.Contains(allProjects, project => project.Id == "project_archived" && project.EffectiveStatus == ProjectLifecycleStates.Archived);
    }

    [Fact]
    public async Task Project_counts_return_factual_open_and_next_counts()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_without_next",
            Name = "Project without next",
            IntegrationId = IntegrationIds.Local,
        });
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_with_next",
            Name = "Has next",
            IntegrationId = IntegrationIds.Local,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_waiting",
            Title = "Waiting",
            ProjectId = "project_without_next",
            Status = TaskItemStatus.Waiting,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_next",
            Title = "Next",
            ProjectId = "project_with_next",
            Status = TaskItemStatus.Next,
        });

        var counts = await store.GetTaskCountsAsync();

        Assert.Equal(1, counts.ActiveByProject["project_without_next"]);
        Assert.Equal(0, counts.NextByProject["project_without_next"]);
        Assert.Equal(1, counts.ActiveByProject["project_with_next"]);
        Assert.Equal(1, counts.NextByProject["project_with_next"]);
    }

    [Fact]
    public async Task Search_finds_open_tasks_by_title_notes_and_source_description()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_title",
            Title = "Prepare vendor call",
            Notes = "General notes",
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_notes",
            Title = "Plan admin work",
            Notes = "Confirm vendor contract details",
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_source",
            Title = "Imported follow-up",
            SourceDescription = "Vendor invoice came from Todoist",
        });

        var results = await store.SearchAsync(new GlobalSearchQuery { SearchText = "vendor" });

        var taskIds = results.Where(result => result.Kind == GlobalSearchResultKind.Task).Select(result => result.Id).ToArray();
        Assert.Equal("task_title", taskIds.First());
        Assert.Equal(new[] { "task_notes", "task_source", "task_title" }, taskIds.OrderBy(id => id).ToArray());
    }

    [Fact]
    public async Task Search_finds_projects_by_name_and_description()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_title",
            Name = "Renovation",
            IntegrationId = IntegrationIds.Local,
        });
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_description",
            Name = "Home",
            Description = "Renovation paperwork",
            IntegrationId = IntegrationIds.Local,
        });

        var results = await store.SearchAsync(new GlobalSearchQuery { SearchText = "renovation" });

        Assert.Equal(
            new[] { "project_title", "project_description" },
            results.Where(result => result.Kind == GlobalSearchResultKind.Project).Select(result => result.Id).ToArray());
    }

    [Fact]
    public async Task Search_current_space_excludes_other_spaces()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_work", Name = "Work" });
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_home", Name = "Home" });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_work",
            SpaceId = "space_work",
            Title = "Budget review",
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_home",
            SpaceId = "space_home",
            Title = "Budget review",
        });

        var results = await store.SearchAsync(new GlobalSearchQuery
        {
            SearchText = "budget",
            SpaceId = "space_work",
        });

        var task = Assert.Single(results);
        Assert.Equal("task_work", task.Id);
        Assert.Equal("space_work", task.SpaceId);
    }

    [Fact]
    public async Task Search_all_spaces_includes_other_spaces_and_returns_space_id()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_work", Name = "Work" });
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_home", Name = "Home" });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_work",
            SpaceId = "space_work",
            Title = "Budget review",
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_home",
            SpaceId = "space_home",
            Title = "Budget review",
        });

        var results = await store.SearchAsync(new GlobalSearchQuery
        {
            SearchText = "budget",
            SpaceId = "space_work",
            IncludeAllSpaces = true,
        });

        Assert.Equal(new[] { "space_home", "space_work" }, results.Select(result => result.SpaceId).OrderBy(id => id).ToArray());
    }

    [Fact]
    public async Task Search_all_spaces_excludes_archived_spaces()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_active", Name = "Active" });
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_archived", Name = "Archived", IsArchived = true });
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_active",
            SpaceId = "space_active",
            Name = "Budget planning",
            IntegrationId = IntegrationIds.Local,
        });
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_archived_space",
            SpaceId = "space_archived",
            Name = "Budget archive",
            IntegrationId = IntegrationIds.Local,
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_active",
            SpaceId = "space_active",
            Title = "Budget review",
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_archived_space",
            SpaceId = "space_archived",
            Title = "Budget review hidden",
        });

        var results = await store.SearchAsync(new GlobalSearchQuery
        {
            SearchText = "budget",
            IncludeAllSpaces = true,
        });

        Assert.Contains(results, result => result.Id == "task_active");
        Assert.Contains(results, result => result.Id == "project_active");
        Assert.DoesNotContain(results, result => result.SpaceId == "space_archived");
    }

    [Fact]
    public async Task Search_excludes_completed_tasks_until_requested()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_open",
            Title = "Archive receipts",
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_completed",
            Title = "Archive receipts from April",
            Status = TaskItemStatus.Completed,
        });

        var defaultResults = await store.SearchAsync(new GlobalSearchQuery { SearchText = "archive receipts" });
        var withCompleted = await store.SearchAsync(new GlobalSearchQuery
        {
            SearchText = "archive receipts",
            IncludeCompletedTasks = true,
        });

        Assert.Equal("task_open", Assert.Single(defaultResults).Id);
        Assert.Equal(new[] { "task_open", "task_completed" }, withCompleted.Select(result => result.Id).ToArray());
    }

    [Fact]
    public async Task Search_excludes_archived_projects()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_active",
            Name = "Compliance archive",
            IntegrationId = IntegrationIds.Local,
            Status = ProjectLifecycleStates.Active,
        });
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_archived",
            Name = "Compliance archive old",
            IntegrationId = IntegrationIds.Local,
            Status = ProjectLifecycleStates.Archived,
            IsArchived = true,
        });

        var results = await store.SearchAsync(new GlobalSearchQuery { SearchText = "compliance archive" });

        Assert.Equal("project_active", Assert.Single(results).Id);
    }

    [Fact]
    public async Task Search_ranks_title_prefix_before_note_only_matches()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_notes",
            Title = "General planning",
            Notes = "Quarterly review agenda",
        });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "task_title",
            Title = "Review quarterly plan",
        });

        var results = await store.SearchAsync(new GlobalSearchQuery { SearchText = "review" });

        Assert.Equal("task_title", results.First().Id);
    }

    [Fact]
    public async Task QueueCompletion_roundtrips_and_mark_synced_removes()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.QueueCompletionAsync(new PendingCompletion
        {
            Id = "completion_1",
            TaskId = "task_1",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_1",
            Completed = true,
        });

        var pending = await store.GetPendingCompletionsAsync(IntegrationIds.Todoist);
        Assert.Single(pending);

        await store.MarkCompletionSyncedAsync("completion_1");

        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task QueueTaskDateUpdate_keeps_latest_update_per_provider_task()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.QueueTaskDateUpdateAsync(new PendingTaskDateUpdate
        {
            Id = "date_1",
            TaskId = "task_1",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_1",
            PlannedOn = new DateOnly(2026, 6, 2),
        });
        await store.QueueTaskDateUpdateAsync(new PendingTaskDateUpdate
        {
            Id = "date_2",
            TaskId = "task_1",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_1",
            PlannedOn = new DateOnly(2026, 6, 3),
        });

        var pending = await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist);
        var update = Assert.Single(pending);
        Assert.Equal("date_2", update.Id);
        Assert.Equal(new DateOnly(2026, 6, 3), update.PlannedOn);

        await store.MarkTaskDateUpdateSyncedAsync("date_2");

        Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task SyncRoute_roundtrips_route_and_run_history()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        await store.UpsertSyncRouteAsync(new SyncRouteInfo
        {
            Id = "route_todoist_obsidian",
            Name = "Todoist to Obsidian",
            SourceConnectionId = "todoist_default",
            Mode = "one_way",
            Visibility = "headless",
            ScheduleJson = """{"trigger":"manual_and_schedule"}""",
            IsEnabled = true,
        });
        var started = DateTimeOffset.UtcNow;
        await store.RecordSyncRouteRunAsync(new SyncRouteRunInfo
        {
            Id = "run_1",
            RouteId = "route_todoist_obsidian",
            StartedAt = started,
            FinishedAt = started.AddSeconds(2),
            Status = "success",
            SummaryJson = """{"created":1}""",
        });

        var route = Assert.Single(await store.GetSyncRoutesAsync());
        var run = Assert.Single(await store.GetSyncRouteRunsAsync("route_todoist_obsidian"));

        Assert.Equal("Todoist to Obsidian", route.Name);
        Assert.Equal("todoist_default", route.SourceConnectionId);
        Assert.True(route.IsEnabled);
        Assert.Equal("headless", route.Visibility);
        Assert.Equal("success", run.Status);
        Assert.Equal("""{"created":1}""", run.SummaryJson);
    }

    [Fact]
    public async Task Initialize_upgrades_existing_sqlite_schema()
    {
        Directory.CreateDirectory(_directory);
        var databasePath = Path.Combine(_directory, "legacy-openza.db");
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString()))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE integrations (
                  id TEXT PRIMARY KEY NOT NULL,
                  name TEXT NOT NULL,
                  is_active INTEGER NOT NULL DEFAULT 0,
                  created_at INTEGER NOT NULL
                );

                CREATE TABLE projects (
                  id TEXT PRIMARY KEY NOT NULL,
                  name TEXT NOT NULL,
                  description TEXT,
                  color TEXT,
                  icon TEXT,
                  parent_id TEXT,
                  sort_order INTEGER NOT NULL DEFAULT 0,
                  created_at INTEGER NOT NULL,
                  updated_at INTEGER
                );

                CREATE TABLE tasks (
                  id TEXT PRIMARY KEY NOT NULL,
                  title TEXT NOT NULL,
                  description TEXT,
                  project_id TEXT,
                  parent_id TEXT,
                  priority INTEGER NOT NULL DEFAULT 2,
                  status TEXT NOT NULL DEFAULT 'pending',
                  due_date INTEGER,
                  due_time TEXT,
                  notes TEXT,
                  integrations TEXT,
                  created_at INTEGER NOT NULL,
                  updated_at INTEGER,
                  completed_at INTEGER
                );

                CREATE TABLE labels (
                  id TEXT PRIMARY KEY NOT NULL,
                  name TEXT NOT NULL,
                  color TEXT,
                  description TEXT,
                  sort_order INTEGER NOT NULL DEFAULT 0,
                  integrations TEXT,
                  created_at INTEGER NOT NULL
                );

                CREATE TABLE task_labels (
                  task_id TEXT NOT NULL,
                  label_id TEXT NOT NULL,
                  PRIMARY KEY (task_id, label_id)
                );

                INSERT INTO projects (id, name, created_at) VALUES ('proj_old', 'Old Project', 1710000000);
                INSERT INTO tasks (id, title, project_id, status, created_at)
                VALUES ('task_old', 'Legacy local task', 'proj_old', 'pending', 1710000000);
                """;
            await command.ExecuteNonQueryAsync();
        }

        var store = new SqliteTaskStore(databasePath);
        await store.InitializeAsync();

        var tasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All });
        var task = Assert.Single(tasks, task => task.Id == "task_old");

        Assert.Equal("Legacy local task", task.Title);
        Assert.Equal(TaskItemStatus.Inbox, task.Status);
        Assert.Equal(IntegrationIds.Local, task.IntegrationId);
    }

    [Fact]
    public async Task Initialize_moves_provider_linked_description_to_source_description()
    {
        Directory.CreateDirectory(_directory);
        var databasePath = Path.Combine(_directory, "provider-linked-description.db");
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString()))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE tasks (
                  id TEXT PRIMARY KEY NOT NULL,
                  title TEXT NOT NULL,
                  description TEXT,
                  source_integration_id TEXT,
                  source_external_id TEXT,
                  created_at INTEGER NOT NULL
                );

                INSERT INTO tasks (id, title, description, source_integration_id, source_external_id, created_at)
                VALUES ('task_provider_description', 'Provider task', 'Remote provider description', 'todoist', 'remote_1', 1710000000);
                """;
            await command.ExecuteNonQueryAsync();
        }

        var store = new SqliteTaskStore(databasePath);
        await store.InitializeAsync();

        var task = await store.GetTaskAsync("task_provider_description");

        Assert.NotNull(task);
        Assert.Null(task.Description);
        Assert.Equal("Remote provider description", task.SourceDescription);
        Assert.Equal(IntegrationIds.Todoist, task.SourceIntegrationId);
        Assert.Equal("remote_1", task.SourceExternalId);
    }

    [Fact]
    public async Task Initialize_moves_local_description_to_notes()
    {
        Directory.CreateDirectory(_directory);
        var databasePath = Path.Combine(_directory, "local-description.db");
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString()))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE tasks (
                  id TEXT PRIMARY KEY NOT NULL,
                  title TEXT NOT NULL,
                  description TEXT,
                  notes TEXT,
                  created_at INTEGER NOT NULL
                );

                INSERT INTO tasks (id, title, description, notes, created_at)
                VALUES
                  ('task_description_only', 'Description only', 'Old description', NULL, 1710000000),
                  ('task_description_and_notes', 'Description and notes', 'Old description', 'Existing notes', 1710000001);
                """;
            await command.ExecuteNonQueryAsync();
        }

        var store = new SqliteTaskStore(databasePath);
        await store.InitializeAsync();

        var descriptionOnly = await store.GetTaskAsync("task_description_only");
        var descriptionAndNotes = await store.GetTaskAsync("task_description_and_notes");

        Assert.NotNull(descriptionOnly);
        Assert.Null(descriptionOnly.Description);
        Assert.Equal("Old description", descriptionOnly.Notes);
        Assert.Null(descriptionOnly.SourceDescription);

        Assert.NotNull(descriptionAndNotes);
        Assert.Null(descriptionAndNotes.Description);
        Assert.Equal("Existing notes\n\n---\nOld description", descriptionAndNotes.Notes);
        Assert.Null(descriptionAndNotes.SourceDescription);
    }

    [Fact]
    public async Task Discard_failed_provider_write_removes_matching_pending_completion_and_date_intent()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var completion = new PendingCompletion
        {
            Id = "completion_discard_pending",
            TaskId = "task_discard_completion",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_discard_completion",
            Completed = true,
            CompletedAt = DateTimeOffset.Parse("2026-11-01T09:00:00Z"),
            CreatedAt = DateTimeOffset.Parse("2026-11-01T09:01:00Z"),
        };
        await store.QueueCompletionAsync(completion);
        var pendingCompletion = Assert.Single(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = pendingCompletion.Id,
            Type = ProviderWriteTypes.Completion,
            TaskId = pendingCompletion.TaskId,
            Provider = pendingCompletion.Provider,
            ProviderTaskId = pendingCompletion.ProviderTaskId,
            Completed = pendingCompletion.Completed,
            CompletedAt = pendingCompletion.CompletedAt,
            CreatedAt = pendingCompletion.CreatedAt,
            FailedAt = DateTimeOffset.UtcNow,
            RetryCount = pendingCompletion.RetryCount,
            ErrorMessage = "Authentication required (HTTP 401). Reconnect the provider account; this write remains queued.",
        }));

        var dateUpdate = new PendingTaskDateUpdate
        {
            Id = "date_discard_pending",
            TaskId = "task_discard_date",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_discard_date",
            PlannedOn = new DateOnly(2026, 11, 2),
            CreatedAt = DateTimeOffset.Parse("2026-11-01T09:02:00Z"),
        };
        await store.QueueTaskDateUpdateAsync(dateUpdate);
        var pendingDateUpdate = Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = pendingDateUpdate.Id,
            Type = ProviderWriteTypes.DateUpdate,
            TaskId = pendingDateUpdate.TaskId,
            Provider = pendingDateUpdate.Provider,
            ProviderTaskId = pendingDateUpdate.ProviderTaskId,
            PlannedOn = pendingDateUpdate.PlannedOn,
            PlannedAt = pendingDateUpdate.PlannedAt,
            CreatedAt = pendingDateUpdate.CreatedAt,
            FailedAt = DateTimeOffset.UtcNow,
            RetryCount = pendingDateUpdate.RetryCount,
            ErrorMessage = "Permission denied (HTTP 403). Check provider access; this write remains queued.",
        }));

        Assert.True(await store.DiscardFailedProviderWriteAsync(completion.Id));
        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Single(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));

        Assert.True(await store.DiscardFailedProviderWriteAsync(dateUpdate.Id));
        Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Discard_failed_provider_write_preserves_a_superseding_pending_intent()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var failedCompletion = new PendingCompletion
        {
            Id = "completion_discard_superseded",
            TaskId = "task_discard_superseded",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_discard_superseded",
            Completed = true,
            CompletedAt = DateTimeOffset.Parse("2026-11-01T09:00:00Z"),
            CreatedAt = DateTimeOffset.Parse("2026-11-01T09:01:00Z"),
        };
        await store.QueueCompletionAsync(failedCompletion);
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = failedCompletion.Id,
            Type = ProviderWriteTypes.Completion,
            TaskId = failedCompletion.TaskId,
            Provider = failedCompletion.Provider,
            ProviderTaskId = failedCompletion.ProviderTaskId,
            Completed = failedCompletion.Completed,
            CompletedAt = failedCompletion.CompletedAt,
            CreatedAt = failedCompletion.CreatedAt,
            FailedAt = DateTimeOffset.UtcNow,
            RetryCount = failedCompletion.RetryCount,
            ErrorMessage = "Authentication required (HTTP 401). Reconnect the provider account; this write remains queued.",
        }));

        var newerCompletion = failedCompletion with
        {
            Completed = false,
            CompletedAt = null,
            CreatedAt = failedCompletion.CreatedAt.AddMinutes(1),
        };
        await store.QueueCompletionAsync(newerCompletion);

        Assert.True(await store.DiscardFailedProviderWriteAsync(failedCompletion.Id));
        Assert.Equal(newerCompletion, Assert.Single(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist)));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Delete_task_clears_pending_completion_date_title_intents_and_diagnostics()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var task = new TaskItem { Id = "task_delete_provider_intents", Title = "Synthetic task" };
        await store.UpsertTaskAsync(task);
        var completion = new PendingCompletion
        {
            Id = "delete_completion_intent", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic-provider-task", Completed = true,
        };
        var dateUpdate = new PendingTaskDateUpdate
        {
            Id = "delete_date_intent", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic-provider-task", PlannedOn = new DateOnly(2026, 11, 10),
        };
        var titleUpdate = new PendingTaskTitleUpdate
        {
            Id = "delete_title_intent", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic-provider-task", Title = "Synthetic queued title",
        };
        await store.QueueCompletionAsync(completion);
        await store.QueueTaskDateUpdateAsync(dateUpdate);
        await store.QueueTaskTitleUpdateAsync(titleUpdate);
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = completion.Id, Type = ProviderWriteTypes.Completion, TaskId = completion.TaskId,
            Provider = completion.Provider, ProviderTaskId = completion.ProviderTaskId, Completed = completion.Completed,
            CompletedAt = completion.CompletedAt, CreatedAt = completion.CreatedAt, FailedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "Synthetic completion failure.",
        }));
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = dateUpdate.Id, Type = ProviderWriteTypes.DateUpdate, TaskId = dateUpdate.TaskId,
            Provider = dateUpdate.Provider, ProviderTaskId = dateUpdate.ProviderTaskId, PlannedOn = dateUpdate.PlannedOn,
            PlannedAt = dateUpdate.PlannedAt, CreatedAt = dateUpdate.CreatedAt, FailedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "Synthetic date failure.",
        }));
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = titleUpdate.Id, Type = ProviderWriteTypes.TitleUpdate, TaskId = titleUpdate.TaskId,
            Provider = titleUpdate.Provider, ProviderTaskId = titleUpdate.ProviderTaskId, Title = titleUpdate.Title,
            CreatedAt = titleUpdate.CreatedAt, FailedAt = DateTimeOffset.UtcNow, ErrorMessage = "Synthetic title failure.",
        }));

        await store.DeleteTaskAsync(task.Id);

        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Legacy_completion_success_and_drop_clear_matching_diagnostics()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        async Task QueueWithDiagnosticAsync(PendingCompletion completion)
        {
            await store.QueueCompletionAsync(completion);
            Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
            {
                Id = completion.Id, Type = ProviderWriteTypes.Completion, TaskId = completion.TaskId,
                Provider = completion.Provider, ProviderTaskId = completion.ProviderTaskId, Completed = completion.Completed,
                CompletedAt = completion.CompletedAt, CreatedAt = completion.CreatedAt, FailedAt = DateTimeOffset.UtcNow,
                ErrorMessage = "Synthetic provider failure.",
            }));
        }

        var synced = new PendingCompletion
        {
            Id = "completion_legacy_success", TaskId = "task_legacy_success", Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_legacy_success", Completed = true,
        };
        await QueueWithDiagnosticAsync(synced);
        await store.MarkCompletionSyncedAsync(synced.Id);
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));

        var dropped = synced with { Id = "completion_legacy_drop", TaskId = "task_legacy_drop", ProviderTaskId = "remote_legacy_drop" };
        await QueueWithDiagnosticAsync(dropped);
        await store.DropPendingCompletionAsync(dropped.Id);
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Delete_project_clears_pending_completion_and_diagnostic_for_removed_tasks()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        const string projectId = "project_delete_provider_intent";
        var task = new TaskItem
        {
            Id = "task_project_delete_provider_intent", Title = "Synthetic project task",
            ProjectId = projectId, SpaceId = SpaceIds.Default,
        };
        await store.UpsertProjectAsync(new ProjectItem { Id = projectId, Name = "Synthetic project", SpaceId = SpaceIds.Default });
        await store.UpsertTaskAsync(task);
        var completion = new PendingCompletion
        {
            Id = "project_delete_completion", TaskId = task.Id, Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic-provider-task", Completed = true,
        };
        await store.QueueCompletionAsync(completion);
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(new FailedProviderWrite
        {
            Id = completion.Id, Type = ProviderWriteTypes.Completion, TaskId = completion.TaskId,
            Provider = completion.Provider, ProviderTaskId = completion.ProviderTaskId,
            Completed = completion.Completed, CompletedAt = completion.CompletedAt, CreatedAt = completion.CreatedAt,
            FailedAt = DateTimeOffset.UtcNow, ErrorMessage = "Synthetic completion failure.",
        }));

        await store.DeleteProjectAsync(projectId, moveTasksToInbox: false);

        Assert.Null(await store.GetTaskAsync(task.Id));
        Assert.Empty(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.Empty(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Clearing_stale_authorization_error_does_not_delete_superseding_intent_with_reused_id()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var createdAt = DateTimeOffset.Parse("2026-11-19T12:00:00Z");
        var oldPending = new PendingTaskTitleUpdate
        {
            Id = "reused_provider_write_id", TaskId = "task_old_intent", Provider = IntegrationIds.Todoist,
            ProviderTaskId = "remote_old_intent", Title = "Synthetic old title", CreatedAt = createdAt,
        };
        await store.QueueTaskTitleUpdateAsync(oldPending);
        var oldIntent = new FailedProviderWrite
        {
            Id = oldPending.Id, Type = ProviderWriteTypes.TitleUpdate, TaskId = oldPending.TaskId,
            Provider = oldPending.Provider, ProviderTaskId = oldPending.ProviderTaskId, Title = oldPending.Title,
            CreatedAt = createdAt, FailedAt = createdAt.AddMinutes(1), RetryCount = oldPending.RetryCount,
            ErrorMessage = "Authentication required (HTTP 401). Synthetic expired authorization.",
        };
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(oldIntent));
        Assert.True(await store.TryDropPendingTaskTitleUpdateAsync(oldPending));
        var newerPending = oldPending with
        {
            TaskId = "task_new_intent", ProviderTaskId = "remote_new_intent", Title = "Synthetic newer title",
            CreatedAt = createdAt.AddMinutes(2),
        };
        await store.QueueTaskTitleUpdateAsync(newerPending);
        var newerIntent = oldIntent with
        {
            TaskId = newerPending.TaskId, ProviderTaskId = newerPending.ProviderTaskId, Title = newerPending.Title,
            CreatedAt = newerPending.CreatedAt, FailedAt = createdAt.AddMinutes(3),
            ErrorMessage = "Permission denied (HTTP 403). Synthetic newer authorization.",
        };
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(newerIntent));

        await store.ClearPendingProviderWriteErrorAsync(oldIntent);

        var remaining = Assert.Single(await store.GetFailedProviderWritesAsync(IntegrationIds.Todoist));
        Assert.Equal("task_new_intent", remaining.TaskId);
        Assert.Equal("Synthetic newer title", remaining.Title);
        Assert.StartsWith("Permission denied (HTTP 403)", remaining.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClearOrphanedProviderWriteDiagnostics_removes_only_low_retry_auth_orphans()
    {
        var store = CreateStore();
        await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        const string authError = "Authentication required (HTTP 401). Reconnect the provider account; this write remains queued.";

        FailedProviderWrite Failure(
            string id,
            string type,
            string taskId,
            string providerTaskId,
            DateTimeOffset createdAt,
            int retryCount = 0,
            bool? completed = null,
            DateTimeOffset? completedAt = null,
            DateOnly? plannedOn = null,
            DateTimeOffset? plannedAt = null,
            string? title = null,
            string? provider = null,
            string? errorMessage = null) => new()
        {
            Id = id,
            Type = type,
            TaskId = taskId,
            Provider = provider ?? IntegrationIds.Todoist,
            ProviderTaskId = providerTaskId,
            Completed = completed,
            CompletedAt = completedAt,
            PlannedOn = plannedOn,
            PlannedAt = plannedAt,
            Title = title,
            CreatedAt = createdAt,
            FailedAt = now,
            RetryCount = retryCount,
            ErrorMessage = errorMessage ?? authError,
        };

        var queuedCompletion = new PendingCompletion
        {
            Id = "synthetic_queued_completion",
            TaskId = "synthetic_queued_completion_task",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic_queued_completion_provider_task",
            Completed = true,
            CompletedAt = now,
            CreatedAt = now,
        };
        var orphanCompletion = queuedCompletion with
        {
            Id = "synthetic_orphan_completion",
            TaskId = "synthetic_orphan_completion_task",
            ProviderTaskId = "synthetic_orphan_completion_provider_task",
            CreatedAt = now.AddSeconds(1),
        };
        var queuedDate = new PendingTaskDateUpdate
        {
            Id = "synthetic_queued_date",
            TaskId = "synthetic_queued_date_task",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic_queued_date_provider_task",
            PlannedOn = new DateOnly(2026, 10, 6),
            CreatedAt = now,
        };
        var orphanDate = queuedDate with
        {
            Id = "synthetic_orphan_date",
            TaskId = "synthetic_orphan_date_task",
            ProviderTaskId = "synthetic_orphan_date_provider_task",
            PlannedOn = new DateOnly(2026, 10, 7),
            CreatedAt = now.AddSeconds(1),
        };
        var terminalDate = queuedDate with
        {
            Id = "synthetic_terminal_date",
            TaskId = "synthetic_terminal_date_task",
            ProviderTaskId = "synthetic_terminal_date_provider_task",
            PlannedOn = new DateOnly(2026, 10, 8),
            CreatedAt = now.AddSeconds(2),
            RetryCount = TaskSyncEngine.MaxProviderWriteAttempts,
        };
        var queuedTitle = new PendingTaskTitleUpdate
        {
            Id = "synthetic_queued_title",
            TaskId = "synthetic_queued_title_task",
            Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic_queued_title_provider_task",
            Title = "Synthetic queued title",
            CreatedAt = now,
        };
        var orphanTitle = queuedTitle with
        {
            Id = "synthetic_orphan_title",
            TaskId = "synthetic_orphan_title_task",
            ProviderTaskId = "synthetic_orphan_title_provider_task",
            Title = "Synthetic orphan title",
            CreatedAt = now.AddSeconds(1),
        };
        var reusedOldTitle = queuedTitle with
        {
            Id = "synthetic_reused_title_id",
            TaskId = "synthetic_old_title_task",
            ProviderTaskId = "synthetic_old_title_provider_task",
            Title = "Synthetic old title",
            CreatedAt = now.AddSeconds(2),
        };
        var reusedNewTitle = reusedOldTitle with
        {
            TaskId = "synthetic_new_title_task",
            ProviderTaskId = "synthetic_new_title_provider_task",
            Title = "Synthetic new title",
            CreatedAt = now.AddSeconds(3),
        };
        var nonAuthOrphanDate = queuedDate with
        {
            Id = "synthetic_non_auth_orphan_date",
            TaskId = "synthetic_non_auth_orphan_task",
            ProviderTaskId = "synthetic_non_auth_orphan_provider_task",
            PlannedOn = new DateOnly(2026, 10, 9),
            CreatedAt = now.AddSeconds(4),
        };
        var otherProviderOrphan = queuedTitle with
        {
            Id = "synthetic_other_provider_orphan",
            TaskId = "synthetic_other_provider_task",
            Provider = IntegrationIds.MicrosoftToDo,
            ProviderTaskId = "synthetic_other_provider_provider_task",
            Title = "Synthetic other provider title",
            CreatedAt = now.AddSeconds(5),
        };

        await store.QueueCompletionAsync(queuedCompletion);
        await store.QueueCompletionAsync(orphanCompletion);
        await store.QueueTaskDateUpdateAsync(queuedDate);
        await store.QueueTaskDateUpdateAsync(orphanDate);
        await store.QueueTaskDateUpdateAsync(terminalDate);
        await store.QueueTaskTitleUpdateAsync(queuedTitle);
        await store.QueueTaskTitleUpdateAsync(orphanTitle);
        await store.QueueTaskTitleUpdateAsync(reusedOldTitle);
        await store.QueueTaskDateUpdateAsync(nonAuthOrphanDate);
        await store.QueueTaskTitleUpdateAsync(otherProviderOrphan);

        Assert.True(await store.RecordPendingProviderWriteErrorAsync(Failure(
            queuedCompletion.Id, ProviderWriteTypes.Completion, queuedCompletion.TaskId, queuedCompletion.ProviderTaskId,
            queuedCompletion.CreatedAt, completed: queuedCompletion.Completed, completedAt: queuedCompletion.CompletedAt)));
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(Failure(
            orphanCompletion.Id, ProviderWriteTypes.Completion, orphanCompletion.TaskId, orphanCompletion.ProviderTaskId,
            orphanCompletion.CreatedAt, completed: orphanCompletion.Completed, completedAt: orphanCompletion.CompletedAt)));
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(Failure(
            queuedDate.Id, ProviderWriteTypes.DateUpdate, queuedDate.TaskId, queuedDate.ProviderTaskId,
            queuedDate.CreatedAt, plannedOn: queuedDate.PlannedOn)));
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(Failure(
            orphanDate.Id, ProviderWriteTypes.DateUpdate, orphanDate.TaskId, orphanDate.ProviderTaskId,
            orphanDate.CreatedAt, plannedOn: orphanDate.PlannedOn,
            errorMessage: "Permission denied (HTTP 403). Reconnect the provider account; this write remains queued.")));
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(Failure(
            queuedTitle.Id, ProviderWriteTypes.TitleUpdate, queuedTitle.TaskId, queuedTitle.ProviderTaskId,
            queuedTitle.CreatedAt, title: queuedTitle.Title)));
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(Failure(
            orphanTitle.Id, ProviderWriteTypes.TitleUpdate, orphanTitle.TaskId, orphanTitle.ProviderTaskId,
            orphanTitle.CreatedAt, title: orphanTitle.Title)));
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(Failure(
            reusedOldTitle.Id, ProviderWriteTypes.TitleUpdate, reusedOldTitle.TaskId, reusedOldTitle.ProviderTaskId,
            reusedOldTitle.CreatedAt, title: reusedOldTitle.Title)));
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(Failure(
            nonAuthOrphanDate.Id, ProviderWriteTypes.DateUpdate, nonAuthOrphanDate.TaskId, nonAuthOrphanDate.ProviderTaskId,
            nonAuthOrphanDate.CreatedAt, plannedOn: nonAuthOrphanDate.PlannedOn, errorMessage: "Synthetic server failure.")));
        Assert.True(await store.RecordPendingProviderWriteErrorAsync(Failure(
            otherProviderOrphan.Id, ProviderWriteTypes.TitleUpdate, otherProviderOrphan.TaskId, otherProviderOrphan.ProviderTaskId,
            otherProviderOrphan.CreatedAt, title: otherProviderOrphan.Title, provider: IntegrationIds.MicrosoftToDo)));
        Assert.True(await store.MovePendingTaskDateUpdateToFailedAsync(terminalDate, authError, now.AddMinutes(1)));

        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM pending_completions WHERE id=@orphan_completion;
                DELETE FROM pending_task_date_updates WHERE id IN (@orphan_date, @non_auth_orphan_date);
                DELETE FROM pending_task_title_updates WHERE id IN (@orphan_title, @reused_id, @other_provider_orphan);
                """;
            command.Parameters.AddWithValue("@orphan_completion", orphanCompletion.Id);
            command.Parameters.AddWithValue("@orphan_date", orphanDate.Id);
            command.Parameters.AddWithValue("@non_auth_orphan_date", nonAuthOrphanDate.Id);
            command.Parameters.AddWithValue("@orphan_title", orphanTitle.Id);
            command.Parameters.AddWithValue("@reused_id", reusedOldTitle.Id);
            command.Parameters.AddWithValue("@other_provider_orphan", otherProviderOrphan.Id);
            await command.ExecuteNonQueryAsync();
        }
        await store.QueueTaskTitleUpdateAsync(reusedNewTitle);

        var readOnlyStore = new SqliteTaskStore(store.DatabasePath, readOnly: true);
        await readOnlyStore.InitializeAsync();
        var beforeCleanup = await readOnlyStore.GetFailedProviderWritesAsync(IntegrationIds.Todoist);
        Assert.Equal(9, beforeCleanup.Count);
        Assert.Contains(beforeCleanup, write => write.Id == orphanDate.Id);

        Assert.Equal(4, await store.ClearOrphanedProviderWriteDiagnosticsAsync(IntegrationIds.Todoist));

        var remaining = await store.GetFailedProviderWritesAsync();
        Assert.Equal(6, remaining.Count);
        Assert.Contains(remaining, write => write.Id == queuedCompletion.Id);
        Assert.Contains(remaining, write => write.Id == queuedDate.Id);
        Assert.Contains(remaining, write => write.Id == queuedTitle.Id);
        Assert.Contains(remaining, write => write.Id == terminalDate.Id && write.RetryCount == TaskSyncEngine.MaxProviderWriteAttempts);
        Assert.Contains(remaining, write => write.Id == nonAuthOrphanDate.Id);
        Assert.Contains(remaining, write => write.Id == otherProviderOrphan.Id);
        Assert.DoesNotContain(remaining, write => write.Id == orphanCompletion.Id);
        Assert.DoesNotContain(remaining, write => write.Id == orphanDate.Id);
        Assert.DoesNotContain(remaining, write => write.Id == orphanTitle.Id);
        Assert.DoesNotContain(remaining, write => write.Id == reusedOldTitle.Id);
        Assert.Contains(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist),
            update => update.Id == reusedNewTitle.Id && update.Title == reusedNewTitle.Title);
    }

    private SqliteTaskStore CreateStore()
    {
        Directory.CreateDirectory(_directory);
        return new SqliteTaskStore(Path.Combine(_directory, "openza_tasks.db"));
    }

    private static async Task<long> ExecuteScalarAsync(SqliteConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    private static async Task<string?> ExecuteScalarTextAsync(SqliteConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    public void Dispose()
    {
        TestDirectory.Delete(_directory);
    }
}
