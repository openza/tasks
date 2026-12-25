using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

public sealed partial class PersonalCloudBatchSyncTests : IDisposable
{
    private const string Instance = "instance_batch_synthetic";
    private const string Device = "device_batch_synthetic";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-batch-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Schema9_upgrade_preserves_pending_envelopes_and_creates_observation_fencing_and_initial_marker_tables()
    {
        var (store, _, _) = await CreateAsync();
        var original = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE personal_cloud_initial_sync; DROP TABLE personal_cloud_source_observations; DROP INDEX idx_personal_cloud_outbox_source_history; PRAGMA user_version=9;";
            await command.ExecuteNonQueryAsync();
        }
        var upgraded = new SqliteTaskStore(store.DatabasePath);
        await upgraded.InitializeAsync();
        Assert.Equal(original, await upgraded.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Null(await upgraded.GetPersonalCloudInitialSyncProgressAsync(Instance, Device));
        await upgraded.BeginPersonalCloudInitialSyncAsync(Instance, Device);
        Assert.NotNull(await upgraded.GetPersonalCloudInitialSyncProgressAsync(Instance, Device));
        await using var read = new SqliteConnection($"Data Source={store.DatabasePath};Mode=ReadOnly");
        await read.OpenAsync();
        var inspect = read.CreateCommand();
        inspect.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('personal_cloud_source_observations','idx_personal_cloud_outbox_source_history')";
        Assert.Equal(2L, await inspect.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Old_cloud_uploads_independent_edits_then_replays_scoped_label_dependencies_after_upgrade()
    {
        var (store, client, handler) = await CreateAsync(1);
        static string Workspace(int schema) => $$"""{"workspace":{"protocolVersion":1,"path":"/v1/tasks/mutations","schemaVersion":{{schema}} }""";
        handler.SchemaVersion = 23;
        handler.CapabilityOverride = Workspace(handler.SchemaVersion) + "}";
        handler.StrictSequencing = true;
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, false);
        const string independent = "local_batch_00000000";
        const string scopedTask = "local_batch_scoped";
        const string child = "local_batch_child";
        var label = new LabelItem { Id = "label_batch_scoped", Name = "Scoped", SpaceId = SpaceIds.Default };
        await store.CreateRichTaskWithPersonalCloudIntentAsync(
            new TaskItem { Id = scopedTask, Title = "Scoped task", SpaceId = SpaceIds.Default, Labels = [label] }, Instance, Device);
        await store.CreateRichTaskWithPersonalCloudIntentAsync(
            new TaskItem { Id = child, Title = "Child task", SpaceId = SpaceIds.Default, ParentId = scopedTask }, Instance, Device);
        await store.UpdateTaskTitleWithPersonalCloudIntentAsync(independent, "Independent edit", 1, Instance, Device);
        await store.BeginPersonalCloudInitialSyncAsync(Instance, Device);
        await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        var original = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE personal_cloud_outbox DROP COLUMN deferred_label_seed;
                PRAGMA user_version=21;
                """;
            await command.ExecuteNonQueryAsync();
        }
        await store.InitializeAsync();
        Assert.Equal(original, await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));

        var first = await client.SyncAsync();
        Assert.Equal(PersonalCloudSyncResult.LabelSpacesUpgradeCode, first.BlockedCode);
        Assert.True(first.CanContinueOtherWork);
        Assert.Equal(4, first.PushedMutations);
        Assert.Equal([independent, child, independent, SpaceIds.Default], handler.Envelopes.Select(EntityId));
        Assert.All(handler.Envelopes, json => Assert.DoesNotContain(label.Id, json));
        Assert.Equal(4, (await store.GetPersonalCloudInitialSyncProgressAsync(Instance, Device))!.Acknowledged);
        Assert.Equal(original.Count, (await store.GetPersonalCloudInitialSyncProgressAsync(Instance, Device))!.Total);

        store = new SqliteTaskStore(store.DatabasePath);
        await store.InitializeAsync();
        var pending = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => store.EnsureNoPendingPersonalCloudIntentsAsync());
        Assert.Equal("pending_intents", pending.Code);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        await store.UpdateTaskTitleWithPersonalCloudIntentAsync(scopedTask, "Deferred edit", 1, Instance, Device);
        await store.UpdateTaskTitleWithPersonalCloudIntentAsync(child, "Dependent child edit", 2, Instance, Device);
        await store.UpdateTaskTitleWithPersonalCloudIntentAsync(independent, "Another independent edit", 2, Instance, Device);
        client = await CreateClientAsync(store, handler);
        var retry = await client.SyncAsync();
        Assert.Equal(1, retry.PushedMutations);
        Assert.Equal(PersonalCloudSyncResult.LabelSpacesUpgradeCode, retry.BlockedCode);
        Assert.Equal(independent, EntityId(handler.Envelopes[4]));

        handler.SchemaVersion = 29;
        handler.CapabilityOverride = Workspace(handler.SchemaVersion) + ""","labelSpaces":{"protocolVersion":1}}""";
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "UPDATE personal_cloud_workspace_capabilities SET hydrated=1";
            await command.ExecuteNonQueryAsync();
        }
        var upgraded = await client.SyncAsync();
        Assert.Null(upgraded.BlockedCode);
        Assert.Equal(5, upgraded.PushedMutations);
        Assert.Equal([label.Id, scopedTask, child, scopedTask, child], handler.Envelopes.Skip(5).Select(EntityId));
        Assert.Equal(original.Where(entry => entry.Operation is "label.put" or "task.setParent" || entry.EntityId == scopedTask)
            .Select(entry => entry.MutationId), handler.Envelopes.Skip(5).Take(3).Select(json => Field(json, "mutationId")));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal(original.Count, (await store.GetPersonalCloudInitialSyncProgressAsync(Instance, Device))!.Acknowledged);
        await store.EnsureNoPendingPersonalCloudIntentsAsync();

        static string EntityId(string json) => Field(json, "entityId");
        static string Field(string json, string name)
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.GetProperty(name).GetString()!;
        }
    }

    [Fact]
    public async Task Label_scope_edit_queued_after_deferral_replays_after_the_older_edit()
    {
        var (store, _, _) = await CreateAsync(0);
        var label = new LabelItem { Id = "label_scope_order", Name = "Ordered", SpaceId = SpaceIds.Default };
        await store.ChangeLabelScopeAsync(label, false, cloud: LabelQueueProfile());
        var first = Assert.Single((await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)));

        var old = await store.PreparePersonalCloudLabelQueueAsync(Instance, Device, false, default);
        Assert.True(old.Deferred);
        Assert.Empty(old.Pending);
        await store.ChangeLabelScopeAsync(label with { SpaceId = null }, false, cloud: LabelQueueProfile());
        var newer = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));

        var upgraded = await store.PreparePersonalCloudLabelQueueAsync(Instance, Device, true, default);
        Assert.False(upgraded.Deferred);
        Assert.Equal([first.MutationId, newer.MutationId], upgraded.Pending.Select(m => m.MutationId));
        Assert.Equal([1L, 2L], upgraded.Pending.Select(m => m.DeviceSequence));
    }

    [Fact]
    public async Task Deferred_parent_project_delete_keeps_child_updates_in_order()
    {
        var (store, _, _) = await CreateAsync(0);
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, false);
        var parent = new ProjectItem { Id = "project_parent", Name = "Parent" };
        var child = new ProjectItem { Id = "project_child", Name = "Child", ParentId = parent.Id };
        await store.UpsertProjectWithPersonalCloudIntentAsync(parent, Instance, Device);
        await store.UpsertProjectWithPersonalCloudIntentAsync(child, Instance, Device);
        var label = new LabelItem { Id = "label_project_dependency", Name = "Focus", SpaceId = SpaceIds.Default };
        await store.CreateRichTaskWithPersonalCloudIntentAsync(
            new TaskItem { Id = "task_project_dependency", Title = "Held", SpaceId = SpaceIds.Default, ProjectId = parent.Id, Labels = [label] },
            Instance, Device);
        await store.DeleteProjectWithPersonalCloudIntentAsync(parent.Id, Instance, Device);
        await store.UpsertProjectWithPersonalCloudIntentAsync(child with { ParentId = null, Name = "Renamed" }, Instance, Device);
        var unrelated = new ProjectItem { Id = "project_unrelated", Name = "Unrelated" };
        await store.UpsertProjectWithPersonalCloudIntentAsync(unrelated, Instance, Device);

        var old = await store.PreparePersonalCloudLabelQueueAsync(Instance, Device, false, default);
        Assert.Equal([parent.Id, child.Id, unrelated.Id], old.Pending.Select(m => m.EntityId));
        var upgraded = await store.PreparePersonalCloudLabelQueueAsync(Instance, Device, true, default);
        Assert.Equal(["label.put", "task.createRich", "project.delete", "project.put"], upgraded.Pending.Skip(3).Select(m => m.Operation));
        Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L, 7L], upgraded.Pending.Select(m => m.DeviceSequence));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Task_move_waits_for_label_scope_even_after_the_local_link_is_removed(bool tree)
    {
        var (store, client, _) = await CreateAsync(1);
        var taskId = "local_batch_00000000";
        var label = new LabelItem { Id = "label_move_dependency", Name = "Focus", SpaceId = SpaceIds.Default };
        var target = new SpaceItem { Id = "space_move_dependency", Name = "Destination" };
        await store.UpsertSpaceAsync(target);
        await store.MutateTaskRelationshipWithPersonalCloudIntentAsync(
            taskId, "task.addLabel", label.Id, label.Name, 1, Instance, Device);
        Assert.Equal(2, (await client.SyncAsync()).PushedMutations);
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, tree, false);
        await store.ChangeLabelScopeAsync(label, false, cloud: LabelQueueProfile());
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM personal_cloud_outbox WHERE operation='task.addLabel'";
            await command.ExecuteNonQueryAsync();
        }
        if (tree)
            await store.MoveTaskTreeToSpaceWithPersonalCloudIntentAsync(taskId, target.Id, target.Name,
                new Dictionary<string, long> { [taskId] = 2 }, Instance, Device);
        else
            await store.MutateTaskRelationshipWithPersonalCloudIntentAsync(taskId, "task.move", target.Id, target.Name, 2, Instance, Device);
        Assert.Empty((await store.GetTaskAsync(taskId))!.Labels);

        var old = await store.PreparePersonalCloudLabelQueueAsync(Instance, Device, false, default);
        Assert.True(old.Deferred);
        Assert.Empty(old.Pending);
        var upgraded = await store.PreparePersonalCloudLabelQueueAsync(Instance, Device, true, default);
        Assert.Equal(["label.put", tree ? "task.moveTree" : "task.move"], upgraded.Pending.Select(m => m.Operation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deferred_task_move_holds_edits_to_its_old_project_parent_and_space(bool tree)
    {
        var (store, client, handler) = await CreateAsync(0);
        handler.SchemaVersion = 23;
        handler.CapabilityOverride = """{"workspace":{"protocolVersion":1,"path":"/v1/tasks/mutations","schemaVersion":23}}""";
        var source = new SpaceItem { Id = "space_move_source", Name = "Source" };
        var target = new SpaceItem { Id = "space_move_target", Name = "Target" };
        var project = new ProjectItem { Id = "project_move_source", SpaceId = source.Id, Name = "Project" };
        const string parent = "task_move_source_parent";
        const string task = "task_move_source_child";
        var label = new LabelItem { Id = "label_move_source", Name = "Focus", SpaceId = source.Id };
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, false);
        await store.UpsertSpaceWithPersonalCloudIntentAsync(source, Instance, Device);
        await store.UpsertSpaceWithPersonalCloudIntentAsync(target, Instance, Device);
        await store.UpsertProjectWithPersonalCloudIntentAsync(project, Instance, Device);
        await store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem { Id = parent, Title = "Parent", SpaceId = source.Id }, Instance, Device);
        await store.CreateRichTaskWithPersonalCloudIntentAsync(
            new TaskItem { Id = task, Title = "Child", SpaceId = source.Id, ProjectId = project.Id, ParentId = parent, Labels = [label with { SpaceId = null }] },
            Instance, Device);
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "UPDATE personal_cloud_workspace_capabilities SET hydrated=1";
            await command.ExecuteNonQueryAsync();
        }
        Assert.Equal(6, (await client.SyncAsync()).PushedMutations);
        var taskVersion = (await store.GetPersonalCloudEntityVersionAsync(Instance, task))!.Value;
        await store.ChangeLabelScopeAsync(label, false, cloud: LabelQueueProfile());
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, tree, false);
        if (tree)
            await store.MoveTaskTreeToSpaceWithPersonalCloudIntentAsync(task, target.Id, target.Name,
                new Dictionary<string, long> { [task] = taskVersion }, Instance, Device);
        else
            await store.MutateTaskRelationshipWithPersonalCloudIntentAsync(task, "task.move", target.Id, target.Name, taskVersion, Instance, Device);
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, false);
        await store.DeleteProjectWithPersonalCloudIntentAsync(project.Id, Instance, Device);
        await store.UpdateTaskTitleWithPersonalCloudIntentAsync(parent, "New parent title", 1, Instance, Device);
        await store.UpsertSpaceWithPersonalCloudIntentAsync(source with { Name = "Renamed source" }, Instance, Device);
        await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "task_move_unrelated", Title = "Independent", SpaceId = SpaceIds.Default }, Instance, Device);

        var old = await store.PreparePersonalCloudLabelQueueAsync(Instance, Device, false, default);
        Assert.Equal("task_move_unrelated", Assert.Single(old.Pending).EntityId);
        var upgraded = await store.PreparePersonalCloudLabelQueueAsync(Instance, Device, true, default);
        Assert.Equal([label.Id, task, project.Id, parent, source.Id], upgraded.Pending.Skip(1).Select(m => m.EntityId));
        Assert.Equal(["label.put", tree ? "task.moveTree" : "task.move", "project.delete", PersonalCloudK0Protocol.UpdateOpenzaFieldsOperation, "space.put"],
            upgraded.Pending.Skip(1).Select(m => m.Operation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stale_project_move_holds_all_uploads_until_resolved(bool acceptedParkedSequence)
    {
        var (store, client, handler) = await CreateAsync(0);
        handler.SchemaVersion = 30;
        handler.CapabilityOverride = """{"workspace":{"protocolVersion":1,"path":"/v1/tasks/mutations","schemaVersion":30},"labelSpaces":{"protocolVersion":1},"projectMove":{"protocolVersion":1}}""";
        handler.StrictSequencing = true;
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, false);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(1,
            spaces: [PersonalCloudWorkspaceTests.Space(), PersonalCloudWorkspaceTests.Space("space_conflict_target", name: "Work")],
            projects: [PersonalCloudWorkspaceTests.Project()], tasks: [PersonalCloudWorkspaceTests.TaskRecord()]));
        var project = (await store.GetProjectAsync("project_test"))!;
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "UPDATE personal_cloud_workspace_capabilities SET hydrated=1";
            await command.ExecuteNonQueryAsync();
        }
        if (acceptedParkedSequence)
        {
            await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "task_accepted_before_move", Title = "Accepted" }, Instance, Device);
            handler.CurrentCheckpoint = 1;
            Assert.Equal(1, (await client.SyncAsync()).PushedMutations);
            handler.Envelopes.Clear();
        }
        await store.MoveProjectAsync(project.Id, "space_conflict_target", null, LabelQueueProfile());
        await store.UpsertProjectWithPersonalCloudIntentAsync(project with { Name = "Rename after move", SpaceId = "space_conflict_target" }, Instance, Device);
        await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "task_conflict_independent", Title = "Independent" }, Instance, Device);
        handler.ConflictEntity = project.Id;
        handler.ConflictOperation = "project.move";
        handler.CurrentCheckpoint = 2;
        var renamed = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.Project(2))!.AsObject();
        renamed["name"] = "Cloud rename";
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, projects: [renamed]);

        var sync = await client.SyncAsync();
        Assert.Equal(PersonalCloudSyncResult.ProjectMoveConflictCode, sync.BlockedCode);
        Assert.Equal(0, sync.PushedMutations);
        Assert.Equal(1, sync.TaskConflictCount);
        Assert.Empty(handler.Envelopes);
        Assert.Equal(2, (await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).Count);
        Assert.Equal(0, (await client.SyncAsync()).PushedMutations);
        var conflict = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.False(conflict.CanKeepDesktop);
        Assert.Contains("Move project: Cloud rename", conflict.Title);
        Assert.Equal("space_conflict_target", (await store.GetProjectAsync(project.Id))!.SpaceId);
        if (acceptedParkedSequence)
        {
            // Older clients could retain a conflict's former sequence after using that slot for another upload.
            await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}");
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE personal_cloud_task_conflicts SET device_sequence=1,
                    canonical_json=json_set(canonical_json,'$.deviceSequence',1)
                """;
            await command.ExecuteNonQueryAsync();
            conflict = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        }

        await store.ResolvePersonalCloudTaskConflictAsync(Instance, project.Id, false, expectedRevision: conflict.RevisionToken);
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        var restored = (await store.GetProjectAsync(project.Id))!;
        Assert.Equal(("Cloud rename", "space_test"), (restored.Name, restored.SpaceId));
        Assert.Equal("space_test", (await store.GetTaskAsync("task_test"))!.SpaceId);
        Assert.Equal(1, (await client.SyncAsync()).PushedMutations);
        Assert.Contains("task_conflict_independent", Assert.Single(handler.Envelopes));
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("second-move")]
    [InlineData("create")]
    [InlineData("scoped-label")]
    [InlineData("detached-scoped-label")]
    [InlineData("subtask")]
    [InlineData("unassigned")]
    [InlineData("parent-move")]
    [InlineData("merge")]
    [InlineData("return-move")]
    [InlineData("stale-rename")]
    [InlineData("stale-rename-keep-desktop")]
    [InlineData("stale-rename-cross-space-parent")]
    [InlineData("stale-rename-then-delete")]
    [InlineData("schedule-edit")]
    [InlineData("space-create-order")]
    [InlineData("subtask-base-version")]
    public async Task Resolving_a_project_move_preserves_cloud_tasks_and_unrelated_intents(string scenario)
    {
        var (store, client, handler) = await CreateAsync(0);
        const string target = "space_conflict_target";
        const string otherProject = "project_other";
        const string newTask = "task_after_move";
        handler.SchemaVersion = 30;
        handler.CapabilityOverride = """{"workspace":{"protocolVersion":1,"path":"/v1/tasks/mutations","schemaVersion":30},"labelSpaces":{"protocolVersion":1},"projectMove":{"protocolVersion":1}}""";
        handler.StrictSequencing = true;
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, false);
        var other = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.Project())!.AsObject();
        other["id"] = otherProject;
        other["name"] = "Other project";
        var root = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.Project())!.AsObject();
        if (scenario == "parent-move")
            root["parentId"] = otherProject;
        var formerParent = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.Project())!.AsObject();
        formerParent["id"] = "project_former_parent";
        formerParent["name"] = "Former parent";
        if (scenario is "stale-rename-cross-space-parent" or "stale-rename-then-delete")
            other["parentId"] = "project_former_parent";
        if (scenario == "stale-rename-then-delete")
        {
            formerParent["parentId"] = otherProject;
            other["parentId"] = null;
        }
        var rootTask = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.TaskRecord())!.AsObject();
        var otherTask = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.TaskRecord("task_other", projectId: otherProject))!.AsObject();
        if (scenario == "subtask-base-version")
        {
            otherTask["projectId"] = null;
            otherTask["parentId"] = "task_other_parent";
        }
        if (scenario == "merge")
        {
            other["spaceId"] = "space_other";
            otherTask["spaceId"] = "space_other";
            rootTask["labels"] = JsonNode.Parse("""[{"id":"label_first","name":"Shared"}]""");
            otherTask["labels"] = JsonNode.Parse("""[{"id":"label_second","name":"Shared"}]""");
        }
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(1,
            spaces: [PersonalCloudWorkspaceTests.Space(), PersonalCloudWorkspaceTests.Space(target, name: "Work"), PersonalCloudWorkspaceTests.Space("space_other", name: "Other")],
            projects: scenario == "stale-rename-cross-space-parent" ? [formerParent, other, root]
                : scenario == "stale-rename-then-delete" ? [other, formerParent, root]
                : [other, root], tasks: scenario == "subtask-base-version"
                ? [rootTask, otherTask, PersonalCloudWorkspaceTests.TaskRecord("task_other_parent", projectId: otherProject)]
                : [rootTask, otherTask],
            labels: scenario == "merge" ?
            [
                new { id = "label_first", name = "Shared", spaceId = "space_test", entityVersion = 1, deletedAt = (string?)null },
                new { id = "label_second", name = "Shared", spaceId = "space_other", entityVersion = 1, deletedAt = (string?)null },
            ] : null));
        var destinationLabel = new LabelItem { Id = "label_destination", Name = "Destination", SpaceId = target };
        if (scenario is "scoped-label" or "detached-scoped-label")
            await store.UpsertLabelAsync(destinationLabel);
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "UPDATE personal_cloud_workspace_capabilities SET hydrated=1";
            await command.ExecuteNonQueryAsync();
        }
        const string project = "project_test";
        await store.MoveProjectAsync(project, target, null, LabelQueueProfile());
        PersonalCloudK1OutboxEntry? original = null;
        switch (scenario)
        {
            case "return-move":
                await store.MoveProjectAsync(project, "space_test", null, LabelQueueProfile());
                break;
            case "stale-rename":
            case "stale-rename-keep-desktop":
            case "stale-rename-cross-space-parent":
            case "stale-rename-then-delete":
                var desktop = (await store.GetProjectAsync(otherProject))! with { Name = "Desktop rename" };
                await store.UpsertProjectWithPersonalCloudIntentAsync(desktop, Instance, Device);
                original = (await store.GetPendingPersonalCloudOutboxAsync(Instance, Device))[1];
                other["name"] = "Cloud rename";
                other["entityVersion"] = 2;
                if (scenario == "stale-rename-cross-space-parent")
                {
                    other["spaceId"] = target;
                    other["parentId"] = null;
                }
                await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(2, projects: [other]));
                break;
            case "schedule-edit":
            case "subtask-base-version":
                if (scenario == "schedule-edit")
                    await store.MoveProjectAsync(otherProject, target, null, LabelQueueProfile());
                var edited = (await store.GetTaskAsync("task_other"))!;
                original = await store.PatchTaskWithPersonalCloudIntentAsync(edited.Id,
                    new Dictionary<string, object?> { ["durationMinutes"] = 75 }, edited.Revision, Instance, Device);
                if (scenario == "subtask-base-version")
                    await store.MoveProjectAsync(otherProject, target, null, LabelQueueProfile());
                break;
            case "space-create-order":
                await store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem
                {
                    Id = newTask, Title = "Created before Space", SpaceId = "space_test",
                }, Instance, Device);
                await store.UpsertSpaceWithPersonalCloudIntentAsync(new SpaceItem { Id = "space_created_later", Name = "New Space" }, Instance, Device);
                await store.MutateTaskRelationshipWithPersonalCloudIntentAsync(newTask, "task.move", "space_created_later", "New Space", 1, Instance, Device);
                break;
            case "delete":
                await store.DeleteTaskWithPersonalCloudIntentAsync("task_test", DateTimeOffset.UtcNow, 2, Instance, Device);
                Assert.Null(await store.GetTaskAsync("task_test"));
                break;
            case "second-move":
            case "parent-move":
            case "merge":
                await store.MoveProjectAsync(otherProject, target, null, LabelQueueProfile());
                break;
            case "create":
            case "scoped-label":
            case "detached-scoped-label":
            case "subtask":
            case "unassigned":
                await store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem
                {
                    Id = newTask, Title = "Created after move", SpaceId = target, ProjectId = scenario == "subtask" ? null : project,
                    ParentId = scenario == "subtask" ? "task_test" : null,
                    Labels = scenario is "scoped-label" or "detached-scoped-label" ? [destinationLabel] : [],
                }, Instance, Device);
                if (scenario == "detached-scoped-label")
                    await store.SetTaskLabelsAsync(newTask, []);
                if (scenario == "create")
                    await store.UpdateTaskTitleWithPersonalCloudIntentAsync(newTask, "Edited after creation", 1, Instance, Device);
                if (scenario == "unassigned")
                    await store.MutateTaskRelationshipWithPersonalCloudIntentAsync(newTask, "task.setProject", null, null, 1, Instance, Device);
                break;
        }
        handler.ConflictEntity = project;
        handler.ConflictOperation = "project.move";
        var staleRename = scenario is "stale-rename" or "stale-rename-keep-desktop" or "stale-rename-cross-space-parent" or "stale-rename-then-delete";
        handler.CurrentCheckpoint = staleRename ? 2 : 1;
        var result = await client.SyncAsync();
        Assert.Equal(PersonalCloudSyncResult.ProjectMoveConflictCode, result.BlockedCode);
        Assert.Equal(0, result.PushedMutations);
        Assert.Empty(handler.Envelopes);
        var conflict = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, project, false, expectedRevision: conflict.RevisionToken);
        Assert.Equal("space_test", (await store.GetTaskAsync("task_test"))!.SpaceId);
        var released = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        if (scenario == "return-move")
        {
            Assert.Empty(released);
            Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
            Assert.Equal("space_test", (await store.GetProjectAsync(project))!.SpaceId);
        }
        if (original is not null)
        {
            var replayed = Assert.Single(released, m => m.Operation == original.Operation);
            using var before = JsonDocument.Parse(original.CanonicalJson);
            using var after = JsonDocument.Parse(replayed.CanonicalJson);
            Assert.Equal(before.RootElement.GetProperty("baseEntityVersion").GetInt64(), after.RootElement.GetProperty("baseEntityVersion").GetInt64());
            Assert.Equal(before.RootElement.GetProperty("payload").GetRawText(), after.RootElement.GetProperty("payload").GetRawText());
            if (staleRename)
            {
                Assert.Equal("Desktop rename", (await store.GetProjectAsync(otherProject))!.Name);
                handler.ConflictEntity = otherProject;
                handler.ConflictOperation = "project.put";
                var renameResult = await client.SyncAsync();
                Assert.Null(renameResult.BlockedCode);
                Assert.Equal(1, renameResult.TaskConflictCount);
                Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
                var rename = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
                Assert.False(rename.IsProjectMove);
                Assert.True(rename.CanKeepDesktop);
                Assert.Contains(rename.Fields, field => field.Name == "name" &&
                    field.DesktopValue == "Desktop rename" && field.CloudValue == "Cloud rename");
                if (scenario == "stale-rename-then-delete")
                {
                    await store.DeleteProjectWithPersonalCloudIntentAsync(otherProject, Instance, Device);
                    Assert.Null((await store.GetTaskAsync("task_other"))!.ProjectId);
                    Assert.Null((await store.GetProjectAsync("project_former_parent"))!.ParentId);
                    Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
                    rename = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
                    Assert.False(rename.CanKeepDesktop);
                }
                else if (scenario != "stale-rename-cross-space-parent")
                {
                    var notes = (await store.GetProjectAsync(otherProject))! with { Description = "Edited after parking" };
                    await store.UpsertProjectWithPersonalCloudIntentAsync(notes, Instance, Device);
                    handler.ConflictEntity = null;
                    Assert.Equal(0, (await client.SyncAsync()).PushedMutations);
                    Assert.Empty(handler.Envelopes);
                    rename = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
                    Assert.Contains(rename.Fields, field => field.Name == "description" && field.DesktopValue == "Edited after parking");
                }
                var keepDesktop = scenario is "stale-rename-keep-desktop" or "stale-rename-cross-space-parent";
                await store.ResolvePersonalCloudTaskConflictAsync(Instance, otherProject, keepDesktop, expectedRevision: rename.RevisionToken);
                Assert.Equal(keepDesktop ? "Desktop rename" : "Cloud rename", (await store.GetProjectAsync(otherProject))!.Name);
                Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
                handler.ConflictEntity = null;
                Assert.Equal(keepDesktop ? 1 : 0, (await client.SyncAsync()).PushedMutations);
                if (scenario == "stale-rename-then-delete")
                {
                    Assert.Equal(otherProject, (await store.GetTaskAsync("task_other"))!.ProjectId);
                    Assert.Equal(otherProject, (await store.GetProjectAsync("project_former_parent"))!.ParentId);
                }
                if (scenario == "stale-rename-cross-space-parent")
                {
                    var kept = (await store.GetProjectAsync(otherProject))!;
                    Assert.Equal(target, kept.SpaceId);
                    Assert.Null(kept.ParentId);
                    using var upload = JsonDocument.Parse(Assert.Single(handler.Envelopes));
                    Assert.Equal(JsonValueKind.Null, upload.RootElement.GetProperty("payload").GetProperty("project").GetProperty("parentId").ValueKind);
                }
            }
            else
                Assert.Equal(75, (await store.GetTaskAsync("task_other"))!.DurationMinutes);
            if (scenario == "subtask-base-version")
                Assert.Equal(["task.patch", "project.move"], released.Select(m => m.Operation));
        }
        if (scenario == "space-create-order")
        {
            Assert.Equal(["task.createRich", "space.put", "task.move"], released.Select(m => m.Operation));
            using var create = JsonDocument.Parse(released[0].CanonicalJson);
            Assert.Equal("space_test", create.RootElement.GetProperty("payload").GetProperty("task").GetProperty("spaceId").GetString());
            Assert.Equal("space_created_later", (await store.GetTaskAsync(newTask))!.SpaceId);
        }
        if (scenario == "parent-move")
        {
            Assert.Equal(otherProject, (await store.GetProjectAsync(project))!.ParentId);
            var parentConflict = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
            Assert.Equal(otherProject, parentConflict.TaskId);
            Assert.False(parentConflict.CanKeepDesktop);
            Assert.Equal(PersonalCloudSyncResult.ProjectMoveConflictCode, (await client.SyncAsync()).BlockedCode);
            await store.ResolvePersonalCloudTaskConflictAsync(Instance, otherProject, false);
            Assert.Equal(1, (await store.PreviewProjectMoveAsync(otherProject, target)).ChildProjectCount);
        }
        if (scenario is "second-move" or "merge")
        {
            var later = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
            Assert.Equal(otherProject, later.EntityId);
            if (scenario == "merge")
            {
                using var envelope = JsonDocument.Parse(later.CanonicalJson);
                var label = Assert.Single(envelope.RootElement.GetProperty("payload").GetProperty("labels").EnumerateArray());
                Assert.Equal("label_second", label.GetProperty("targetId").GetString());
            }
            Assert.Equal(1, (await client.SyncAsync()).PushedMutations);
        }
        if (scenario is "scoped-label" or "detached-scoped-label" or "subtask" or "unassigned")
        {
            var local = (await store.GetTaskAsync(newTask))!;
            var expectedSpace = scenario == "unassigned" ? target : "space_test";
            Assert.Equal(expectedSpace, local.SpaceId);
            Assert.Empty(local.Labels);
            var pending = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
            using var create = JsonDocument.Parse(Assert.Single(pending, m => m.Operation == "task.createRich").CanonicalJson);
            var wire = create.RootElement.GetProperty("payload").GetProperty("task");
            Assert.Equal(expectedSpace, wire.GetProperty("spaceId").GetString());
            Assert.Empty(wire.GetProperty("labels").EnumerateArray());
            Assert.Equal(local.ProjectId, wire.GetProperty("projectId").GetString());
            if (scenario == "subtask")
            {
                Assert.Equal("task_test", local.ParentId);
                Assert.Contains(pending, m => m.Operation == "task.setParent");
            }
            Assert.Equal(pending.Count, (await client.SyncAsync()).PushedMutations);
        }
        if (scenario == "create")
        {
            var local = (await store.GetTaskAsync(newTask))!;
            Assert.Equal(("space_test", project, "Edited after creation"), (local.SpaceId, local.ProjectId, local.Title));
            var pending = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
            Assert.Equal(["task.createRich", PersonalCloudK0Protocol.UpdateOpenzaFieldsOperation], pending.Select(m => m.Operation));
            using var create = JsonDocument.Parse(pending[0].CanonicalJson);
            Assert.Equal("space_test", create.RootElement.GetProperty("payload").GetProperty("task").GetProperty("spaceId").GetString());
            Assert.Equal(2, (await client.SyncAsync()).PushedMutations);
        }
    }

    [Fact]
    public async Task Old_cloud_defers_one_project_move_and_uploads_unrelated_writes_before_upgrade()
    {
        var (store, client, handler) = await CreateAsync(0);
        const string workspace = "\"workspace\":{\"protocolVersion\":1,\"path\":\"/v1/tasks/mutations\",\"schemaVersion\":";
        const string labelSpaces = ",\"labelSpaces\":{\"protocolVersion\":1}";
        handler.SchemaVersion = 29;
        handler.CapabilityOverride = "{" + workspace + "29}" + labelSpaces + "}";
        handler.StrictSequencing = true;
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, false);
        var project = new ProjectItem { Id = "project_move_deferred", Name = "Garden" };
        var target = new SpaceItem { Id = "space_move_deferred", Name = "Work" };
        await store.UpsertSpaceWithPersonalCloudIntentAsync(target, Instance, Device);
        await store.UpsertProjectWithPersonalCloudIntentAsync(project, Instance, Device);
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "UPDATE personal_cloud_workspace_capabilities SET hydrated=1";
            await command.ExecuteNonQueryAsync();
        }
        Assert.Equal(2, (await client.SyncAsync()).PushedMutations);
        await store.MoveProjectAsync(project.Id, target.Id, null, LabelQueueProfile());
        await store.UpsertProjectWithPersonalCloudIntentAsync(project with { Name = "New name", SpaceId = target.Id }, Instance, Device);
        await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "task_move_independent", Title = "Independent" }, Instance, Device);

        var old = await client.SyncAsync();
        Assert.Equal(PersonalCloudSyncResult.ProjectMoveUpgradeCode, old.BlockedCode);
        Assert.True(old.CanContinueOtherWork);
        Assert.Equal(1, old.PushedMutations);
        Assert.DoesNotContain(handler.Envelopes.Skip(2), envelope => envelope.Contains(project.Id, StringComparison.Ordinal));

        handler.SchemaVersion = 30;
        handler.CapabilityOverride = "{" + workspace + "30}" + labelSpaces + ",\"projectMove\":{\"protocolVersion\":1}}";
        var upgraded = await (await CreateClientAsync(store, handler)).SyncAsync();
        Assert.Equal(2, upgraded.PushedMutations);
        var operations = handler.Envelopes.Skip(3).Select(envelope =>
        {
            using var document = JsonDocument.Parse(envelope);
            return document.RootElement.GetProperty("operation").GetString();
        });
        Assert.Equal(["project.move", "project.put"], operations);
    }

    private static PersonalCloudConnectionProfile LabelQueueProfile() => new()
    {
        ServiceOrigin = new Uri("https://synthetic.example.test/"), InstanceId = Instance, DeviceId = Device,
        ArtifactVersion = "test", ConnectedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task Ordered_batches_acknowledge_exact_intents_and_keep_the_existing_hundred_change_pass()
    {
        var (store, client, handler) = await CreateAsync(103);
        var original = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        var first = await client.SyncAsync();
        Assert.Equal(100, first.PushedMutations);
        Assert.Equal(50, handler.BatchPosts);
        Assert.Equal(0, handler.SinglePosts);
        Assert.Equal(original.Take(100).Select(item => item.CanonicalJson), handler.Envelopes);
        Assert.Equal(3, (await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).Count);
        Assert.Equal(3, (await client.SyncAsync()).PushedMutations);
        Assert.Equal(52, handler.BatchPosts);
        Assert.Equal(2, handler.HealthRequests);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.All(handler.BatchSizes, size => Assert.InRange(size, 1, 2));
        Assert.All(handler.BatchBytes, bytes => Assert.InRange(bytes, 1, 16384));
    }

    [Theory]
    [InlineData(404)] [InlineData(405)] [InlineData(501)]
    public async Task Unsupported_route_falls_back_once_to_exact_persisted_single_envelopes(int status)
    {
        var (store, client, handler) = await CreateAsync();
        var original = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        handler.RouteStatus = (HttpStatusCode)status;
        Assert.Equal(3, (await client.SyncAsync()).PushedMutations);
        Assert.Equal(1, handler.BatchPosts);
        Assert.Equal(3, handler.SinglePosts);
        Assert.Equal(original.Select(item => item.CanonicalJson), handler.Envelopes);
    }

    [Fact]
    public async Task Missing_capability_uses_single_delivery_even_on_schema22()
    {
        var (_, client, handler) = await CreateAsync();
        handler.AdvertiseBatch = false;
        Assert.Equal(3, (await client.SyncAsync()).PushedMutations);
        Assert.Equal(0, handler.BatchPosts);
        Assert.Equal(3, handler.SinglePosts);
    }
    [Fact]
    public async Task Scoped_envelopes_are_preserved_when_current_cloud_only_advertises_legacy_catalog()
    {
        var (store, client, handler) = await CreateAsync(0);
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true, providerCatalogProtocolVersion: 2);
        await store.EnqueuePersonalCloudProviderScopeAsync(Instance, Device, IntegrationIds.Todoist, "todoist_default", true, [], []);
        var original = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        handler.SchemaVersion = 23;
        handler.CapabilityOverride = """{"workspace":{"protocolVersion":1,"path":"/v1/tasks/mutations","schemaVersion":23},"providerCatalog":{"protocolVersion":1,"path":"/v1/provider/catalog","intentsPath":"/v1/provider/intents"}}""";
        Assert.Equal("health_mismatch", (await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => client.SyncAsync())).Code);
        Assert.True(await store.SupportsPersonalCloudProviderScopesAsync(Instance));
        Assert.Equal(original, Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device))); Assert.Equal(0, handler.SinglePosts); Assert.Equal(0, handler.BatchPosts);
    }

    [Fact]
    public async Task Oversized_compound_rejection_preserves_the_exact_ordered_outbox_and_reports_the_bound()
    {
        var (store, client, handler) = await CreateAsync(); handler.AdvertiseBatch = false; handler.SingleError = "response_too_large";
        var original = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        var result = await client.SyncAsync();
        Assert.Equal("response_too_large", result.BlockedCode); Assert.Equal(0, result.PushedMutations);
        Assert.Equal(original.Select(e => e.CanonicalJson), (await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).Select(e => e.CanonicalJson));
    }

    [Theory]
    [InlineData(400)] [InlineData(401)] [InlineData(500)]
    public async Task Ambiguous_or_auth_failure_preserves_exact_intents_and_never_blindly_falls_back(int status)
    {
        var (store, client, handler) = await CreateAsync();
        var original = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        handler.RouteStatus = (HttpStatusCode)status;
        if (status == 400)
            Assert.Equal("invalid_request", (await client.SyncAsync()).BlockedCode);
        else
            await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => client.SyncAsync());
        Assert.Equal(0, handler.SinglePosts);
        Assert.Equal(original, await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        handler.RouteStatus = null;
        Assert.Equal(3, (await client.SyncAsync()).PushedMutations);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
    }

    [Theory]
    [InlineData("version_conflict")] [InlineData("mutation_id_reused")] [InlineData("mutation_id_reuse")]
    public async Task Partial_semantic_rejection_acknowledges_only_the_durable_ordered_prefix(string code)
    {
        var (store, client, handler) = await CreateAsync();
        var original = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        handler.PartialFailure = code;
        var blocked = await client.SyncAsync();
        Assert.Equal(1, blocked.PushedMutations);
        Assert.Equal(code, blocked.BlockedCode);
        Assert.Equal(original.Skip(1), await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal(0, handler.SinglePosts);
        handler.PartialFailure = null;
        var restarted = await CreateClientAsync(new SqliteTaskStore(store.DatabasePath), handler);
        Assert.Equal(2, (await restarted.SyncAsync()).PushedMutations);
    }

    [Fact]
    public async Task Single_delivery_recognizes_public_mutation_id_reused_and_preserves_the_original_content()
    {
        var (store, client, handler) = await CreateAsync();
        var original = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        handler.AdvertiseBatch = false;
        handler.SingleError = "mutation_id_reused";
        var result = await client.SyncAsync();
        Assert.Equal("mutation_id_reused", result.BlockedCode);
        Assert.Equal(0, result.PushedMutations);
        Assert.Equal(original, await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal(1, handler.SinglePosts);
    }

    [Fact]
    public async Task Partial_transient_failure_keeps_the_failed_suffix_and_replays_it_exactly()
    {
        var (store, client, handler) = await CreateAsync();
        var original = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        handler.PartialFailure = "sync_failed";
        await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => client.SyncAsync());
        Assert.Equal(original.Skip(1), await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        handler.PartialFailure = null;
        Assert.Equal(2, (await client.SyncAsync()).PushedMutations);
    }

    [Fact]
    public async Task Lost_response_after_server_commit_replays_identical_ids_sequences_and_receives_duplicates()
    {
        var (store, client, handler) = await CreateAsync();
        var original = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        handler.LoseResponse = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => client.SyncAsync());
        Assert.Equal(original, await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        handler.LoseResponse = false;
        var restarted = await CreateClientAsync(new SqliteTaskStore(store.DatabasePath), handler);
        Assert.Equal(3, (await restarted.SyncAsync()).PushedMutations);
        Assert.Equal(2, handler.DuplicateReceipts);
        Assert.Equal(original.Take(2).Select(item => item.CanonicalJson), handler.Envelopes.Take(2));
        Assert.Equal(original.Select(item => item.CanonicalJson), handler.Envelopes.Skip(2));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
    }

    [Theory]
    [InlineData("order")] [InlineData("version")] [InlineData("count")] [InlineData("instance")]
    [InlineData("protocol")] [InlineData("stopped")] [InlineData("unknown")] [InlineData("json")]
    public async Task Invalid_batch_response_acknowledges_nothing_even_when_the_first_receipt_is_valid(string defect)
    {
        var (store, client, handler) = await CreateAsync();
        var original = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        handler.ResponseDefect = defect;
        var error = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => client.SyncAsync());
        Assert.Equal("invalid_response", error.Code);
        Assert.Equal(original, await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal(0, handler.SinglePosts);
        handler.ResponseDefect = null;
        Assert.Equal(3, (await client.SyncAsync()).PushedMutations);
    }

    [Fact]
    public async Task Entire_utf8_wrapper_bound_splits_batches_and_single_fallback_never_rewrites_large_intent()
    {
        var (store, client, handler) = await CreateAsync(3, description: new string('界', 1000));
        var original = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        handler.MaxBytes = Encoding.UTF8.GetByteCount(original[0].CanonicalJson) + 40;
        Assert.Equal(3, (await client.SyncAsync()).PushedMutations);
        Assert.Equal(3, handler.BatchPosts);
        Assert.All(handler.BatchSizes, size => Assert.Equal(1, size));

        var (other, singleClient, singleHandler) = await CreateAsync(1, description: new string('界', 1000));
        var envelope = Assert.Single(await other.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        singleHandler.MaxBytes = Encoding.UTF8.GetByteCount(envelope.CanonicalJson);
        Assert.Equal(1, (await singleClient.SyncAsync()).PushedMutations);
        Assert.Equal(0, singleHandler.BatchPosts);
        Assert.Equal(envelope.CanonicalJson, Assert.Single(singleHandler.Envelopes));
    }

    [Theory]
    [InlineData("\"1\"", "2", "16384")]
    [InlineData("1", "\"2\"", "16384")]
    [InlineData("1", "2", "\"16384\"")]
    [InlineData("1", "3", "16384")]
    [InlineData("1", "2", "16385")]
    public async Task Malformed_capability_is_rejected_without_runtime_type_exception(string protocol, string items, string bytes)
    {
        var handler = new Handler { CapabilityOverride = $$$"""{"mutationBatch":{"protocolVersion":{{{protocol}}},"path":"/v1/tasks/mutations/batch","maxMutations":{{{items}}},"maxRequestUtf8Bytes":{{{bytes}}}}}""" };
        var error = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => new PersonalCloudHealthClient(new HttpClient(handler)).InspectAsync(new("https://synthetic.example.test/")));
        Assert.Equal("health_mismatch", error.Code);
    }

    private async Task<(SqliteTaskStore Store, PersonalCloudSyncClient Client, Handler Handler)> CreateAsync(int count = 3, string? description = null)
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, $"{Guid.NewGuid():N}.db"));
        await store.InitializeAsync();
        for (var index = 0; index < count; index++)
            await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = $"local_batch_{index:D8}", Title = "Synthetic", Description = description, SpaceId = SpaceIds.Default }, Instance, Device);
        var handler = new Handler();
        return (store, await CreateClientAsync(store, handler), handler);
    }

    private static async Task<PersonalCloudSyncClient> CreateClientAsync(SqliteTaskStore store, Handler handler, PersonalCloudDispatchPolicy? dispatch = null)
    {
        var http = dispatch is null ? new HttpClient(handler) : PersonalCloudDispatchHttp.Create(dispatch, handler);
        var identity = new PersonalCloudDeviceIdentityClient(http, new InMemoryCredentialStore());
        var origin = new Uri("https://synthetic.example.test/");
        await identity.PairAsync(origin, "synthetic-one-time-grant-123456789", "Synthetic desktop", false);
        return new PersonalCloudSyncClient(http, identity, store, new() { ServiceOrigin = origin, InstanceId = Instance, DeviceId = Device, ArtifactVersion = "test", ConnectedAt = DateTimeOffset.UtcNow });
    }

    private sealed class Handler : HttpMessageHandler
    {
        public int SchemaVersion { get; set; } = 22;
        public bool AdvertiseBatch { get; set; } = true;
        public int MaxBytes { get; set; } = 16384;
        public string? CapabilityOverride { get; set; }
        public HttpStatusCode? RouteStatus { get; set; }
        public string? PartialFailure { get; set; }
        public string ConflictCode { get; set; } = "version_conflict";
        public string? ConflictOperation { get; set; }
        public bool ConflictRetryable { get; set; }
        public string? SingleError { get; set; }
        public string? ConflictEntity { get; set; }
        public string? ConflictUnless { get; set; }
        public string? ChangePageJson { get; set; }
        public string? WorkspaceBootstrapJson { get; set; }
        public bool StrictSequencing { get; set; }
        /// <summary>Paired without access to connected apps: refuses what the Worker keeps for such computers.</summary>
        public bool WithoutProviderBridge { get; set; }
        /// <summary>The sign-in still says the computer has access to connected apps, though the cloud refuses such changes.</summary>
        public bool TokenClaimsProviderBridge { get; set; }
        public int RefusedForPermission { get; private set; }
        public long LastAcceptedSequence { get; private set; }
        public string? ResponseDefect { get; set; }
        public bool LoseResponse { get; set; }
        public DateTimeOffset? ResponseDate { get; set; }
        public int BatchPosts { get; private set; }
        public int SinglePosts { get; private set; }
        public int HealthRequests { get; private set; }
        public int ChangeRequests { get; private set; }
        public int CheckpointRequests { get; private set; }
        public int FanoutRejections { get; set; }
        public Func<Task>? OnChanges { get; set; }
        public long CurrentCheckpoint { get; set; }
        public List<string> AttemptBodies { get; } = [];
        public List<string?> FanoutBounds { get; } = [];
        public List<JsonElement> CatchupReports { get; } = [];
        public long CatchupServerSequence { get; set; }
        public bool CatchupFailure { get; set; }
        public HttpStatusCode HealthStatus { get; set; } = HttpStatusCode.OK;
        public string? HealthBody { get; set; }
        public bool HealthOffline { get; set; }
        public int DuplicateReceipts { get; private set; }
        public List<int> BatchSizes { get; } = [];
        public List<int> BatchBytes { get; } = [];
        public List<string> Envelopes { get; } = [];
        public List<string> ChangeQueries { get; } = [];
        public List<string> BootstrapQueries { get; } = [];
        private readonly Dictionary<string, object> _receipts = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/health")
            {
                HealthRequests++;
                if (HealthOffline) throw new HttpRequestException("Synthetic health transport failure");
                var capabilities = CapabilityOverride ?? (AdvertiseBatch ? $$$"""{"mutationBatch":{"protocolVersion":1,"path":"/v1/tasks/mutations/batch","maxMutations":2,"maxRequestUtf8Bytes":{{{MaxBytes}}}}}""" : "{}");
                return Json(HealthStatus, HealthBody ?? $$"""{"status":"ok","protocolVersion":1,"product":"tasks","artifactVersion":"test","schemaVersion":{{SchemaVersion}},"capabilities":{{capabilities}}}""");
            }
            if (path == "/auth/pair") return Json(HttpStatusCode.Created, $$"""{"protocolVersion":1,"instanceId":"{{Instance}}","deviceId":"{{Device}}","refreshCredential":"synthetic-refresh-123456789012345","capabilities":["desktop_sync"],"refreshExpiresAt":"2099-01-01T00:00:00Z"}""");
            if (path == "/auth/device/token") return Json(HttpStatusCode.OK, """{"protocolVersion":1,"accessToken":"synthetic-access-123456789012345","expiresAt":"2099-01-01T00:00:00Z","capabilities":""" +
                (WithoutProviderBridge && !TokenClaimsProviderBridge ? """["desktop_sync"]}""" : """["desktop_sync","provider_bridge"]}"""));
            if (path == "/sync/catchup-status")
            {
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                using var report = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                CatchupReports.Add(report.RootElement.Clone());
                if (CatchupFailure) return Json(HttpStatusCode.ServiceUnavailable, "{}");
                var sequence = report.RootElement.GetProperty("reportSequence").GetInt64();
                var accepted = sequence > CatchupServerSequence;
                CatchupServerSequence = Math.Max(CatchupServerSequence, sequence);
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { protocolVersion = 1, accepted,
                    reportSequence = CatchupServerSequence, updatedAt = "2026-10-20T01:00:00.000Z" }));
            }
            if (path == "/sync/changes")
            {
                ChangeQueries.Add(request.RequestUri.Query);
                ChangeRequests++; if (OnChanges is not null) await OnChanges();
                if (ChangePageJson is { } page) { ChangePageJson = null; return Json(HttpStatusCode.OK, page); }
                return Json(HttpStatusCode.OK, $$"""{"protocolVersion":1,"product":"tasks","changes":[],"nextCheckpoint":{{CurrentCheckpoint}}}""");
            }
            if (path == "/sync/checkpoints") { CheckpointRequests++; return Json(HttpStatusCode.OK, $$"""{"protocolVersion":1,"product":"tasks","deviceId":"{{Device}}","acknowledgedCheckpoint":{{CurrentCheckpoint}}}"""); }
            if (path == "/sync/bootstrap") BootstrapQueries.Add(request.RequestUri.Query);
            if (path == "/sync/bootstrap" && WorkspaceBootstrapJson is { } bootstrap) return Json(HttpStatusCode.OK, bootstrap);
            if (path is not ("/v1/tasks/mutations/batch" or "/v1/tasks/mutations")) throw new InvalidOperationException(path);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            if (WithoutProviderBridge && (path == "/v1/tasks/mutations" ? [document.RootElement]
                    : document.RootElement.GetProperty("mutations").EnumerateArray().ToArray()).Any(NeedsProviderBridge))
            {
                RefusedForPermission++;
                return Json(HttpStatusCode.Unauthorized, """{"error":{"code":"unauthorized","message":"Synthetic"}}""");
            }
            if (path == "/v1/tasks/mutations")
            {
                SinglePosts++;
                AttemptBodies.Add(body);
                FanoutBounds.Add(request.Headers.TryGetValues(PersonalCloudMutationCost.FanoutHeader, out var bounds) ? Assert.Single(bounds) : null);
                if (FanoutRejections-- > 0) return Json(HttpStatusCode.Conflict,
                    """{"protocolVersion":1,"product":"tasks","error":{"code":"fanout_bound_exceeded","message":"Synthetic","retryable":true,"requestId":"request_synthetic"}}""");
                if (SingleError is { } code) return Json(HttpStatusCode.Conflict, JsonSerializer.Serialize(new { error = new { code } }));
                if (Rejects(document.RootElement))
                    return Json(HttpStatusCode.Conflict, JsonSerializer.Serialize(new { error = new { code = ConflictCode, retryable = ConflictRetryable } }));
                return Json(HttpStatusCode.Created, JsonSerializer.Serialize(Accept(document.RootElement)));
            }
            BatchPosts++;
            if (RouteStatus is { } status) return Json(status, JsonSerializer.Serialize(new
            {
                error = new { code = status == HttpStatusCode.InternalServerError ? "sync_failed" : status == HttpStatusCode.Unauthorized ? "unauthorized" : "invalid_request" },
            }));
            var mutations = document.RootElement.GetProperty("mutations").EnumerateArray().ToArray();
            BatchSizes.Add(mutations.Length);
            BatchBytes.Add(Encoding.UTF8.GetByteCount(body));
            Assert.InRange(mutations.Length, 1, 2);
            Assert.True(BatchBytes[^1] <= MaxBytes);
            for (var index = 1; index < mutations.Length; index++)
                Assert.Equal(mutations[index - 1].GetProperty("deviceSequence").GetInt64() + 1, mutations[index].GetProperty("deviceSequence").GetInt64());
            var failure = PartialFailure;
            var acceptCount = failure is null ? mutations.Length : 1;
            var conflictIndex = Array.FindIndex(mutations, Rejects);
            if (conflictIndex >= 0) { failure = ConflictCode; acceptCount = conflictIndex; }
            var receipts = mutations.Take(acceptCount).Select(Accept).ToList();
            if (LoseResponse) throw new HttpRequestException("Synthetic lost response after durable commit");
            if (ResponseDefect == "order") receipts.Reverse();
            if (ResponseDefect == "version")
            {
                var receipt = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(receipts[^1]))!;
                receipt["entityVersion"] = JsonSerializer.SerializeToElement(999);
                receipts[^1] = receipt;
            }
            if (ResponseDefect == "json") return Json(HttpStatusCode.OK, "{");
            var result = new Dictionary<string, object?>
            {
                ["protocolVersion"] = ResponseDefect == "protocol" ? 2 : 1, ["product"] = "tasks",
                ["instanceId"] = ResponseDefect == "instance" ? "wrong" : Instance, ["receipts"] = receipts,
                ["processedCount"] = ResponseDefect == "count" ? 0 : receipts.Count,
                ["stoppedAt"] = failure is not null ? receipts.Count : ResponseDefect == "stopped" ? 0 : null,
                ["error"] = failure is null ? null : new Dictionary<string, object?>
                {
                    ["code"] = failure, ["message"] = "Synthetic", ["retryable"] = conflictIndex >= 0 ? ConflictRetryable : failure is "sync_failed" or "daily_quota_exceeded", ["requestId"] = "request_synthetic",
                },
            };
            if (PartialFailure == "daily_quota_exceeded")
                ((Dictionary<string, object?>)result["error"]!)["quota"] = new { protocolVersion = 1, resource = "d1_rows_written",
                    resetAt = PersonalCloudDispatchPolicy.NextMidnight(ResponseDate ?? DateTimeOffset.UtcNow).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'") };
            if (ResponseDefect == "unknown") result["extra"] = 1;
            return Json(HttpStatusCode.OK, JsonSerializer.Serialize(result));
        }

        // Mirrors mutationCapability in the Personal Cloud Worker (src/mutation-apply.ts).
        private static bool NeedsProviderBridge(JsonElement mutation)
        {
            var operation = mutation.GetProperty("operation").GetString()!;
            var hasSource = mutation.GetProperty("payload").TryGetProperty("source", out var source) && source.ValueKind != JsonValueKind.Null;
            return operation.StartsWith("provider.", StringComparison.Ordinal) && operation != "provider.intent.request" ||
                operation is "task.createRich" or "task.create" or "task.createHistoricalCompletion" && hasSource ||
                operation == "source.refreshSnapshot" || operation.StartsWith("externalCommand.", StringComparison.Ordinal);
        }

        private bool Rejects(JsonElement mutation) => (ConflictUnless is null || !mutation.GetRawText().Contains(ConflictUnless)) && mutation.GetProperty("entityId").GetString() == ConflictEntity &&
            (ConflictOperation is null || mutation.GetProperty("operation").GetString() == ConflictOperation);

        private object Accept(JsonElement mutation)
        {
            Envelopes.Add(mutation.GetRawText());
            var id = mutation.GetProperty("mutationId").GetString()!;
            var duplicate = _receipts.ContainsKey(id);
            if (StrictSequencing && !duplicate)
            {
                Assert.Equal(LastAcceptedSequence + 1, mutation.GetProperty("deviceSequence").GetInt64());
                LastAcceptedSequence++;
            }
            if (duplicate) DuplicateReceipts++;
            var receipt = new { protocolVersion = 1, product = "tasks", mutationId = id, outcome = duplicate ? "duplicate" : "accepted",
                entityId = mutation.GetProperty("entityId").GetString(), entityVersion = mutation.GetProperty("baseEntityVersion").ValueKind == JsonValueKind.Null ? 1 : mutation.GetProperty("baseEntityVersion").GetInt64() + 1,
                changeSeq = mutation.GetProperty("deviceSequence").GetInt64(), serverAcceptedAt = "2026-10-13T00:00:00.000Z" };
            _receipts[id] = receipt;
            return receipt;
        }
        private HttpResponseMessage Json(HttpStatusCode status, string body)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            response.Headers.Date = ResponseDate;
            return response;
        }
    }
    public void Dispose() => TestDirectory.Delete(_directory);
}
