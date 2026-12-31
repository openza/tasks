using Openza.Tasks.Application.Tasks;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

public sealed class TaskApplicationServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-application-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Update_omitting_project_preserves_archived_project()
    {
        var (store, service) = await CreateAsync();
        await store.UpsertSpaceAsync(new SpaceItem
        {
            Id = "space_archived",
            Name = "Archived space",
            IsArchived = true,
        });
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "project_archived",
            SpaceId = "space_archived",
            Name = "Archived",
            IsArchived = true,
        });
        var created = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Keep project" });
        await store.UpsertTaskAsync(created with { SpaceId = "space_archived", ProjectId = "project_archived" });
        var original = (await service.GetTaskAsync(created.Id))!;

        var updated = await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = original.Id,
            ExpectedRevision = original.Revision,
            Priority = OptionalValue<int>.Set(2),
        });

        Assert.Equal("project_archived", updated.ProjectId);
        Assert.Equal("space_archived", updated.SpaceId);
    }

    [Fact]
    public async Task Todoist_linked_title_change_updates_task_and_queues_provider_write_without_personal_cloud()
    {
        var (store, service) = await CreateAsync();
        var task = new TaskItem
        {
            Id = "provider_title_without_cloud",
            Title = "Synthetic Todoist title",
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_title_source",
            SourceProviderTaskId = "synthetic_title_provider_task",
        };
        await store.UpsertTaskAsync(task);

        var updated = await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id,
            Title = OptionalValue<string?>.Set("Synthetic local title"),
        });

        Assert.Equal("Synthetic local title", updated.Title);
        Assert.Equal("Synthetic local title", (await store.GetTaskAsync(task.Id))!.Title);
        var queued = Assert.Single(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
        Assert.Equal(task.Id, queued.TaskId);
        Assert.Equal("synthetic_title_provider_task", queued.ProviderTaskId);
        Assert.Equal("Synthetic local title", queued.Title);
    }

    [Fact]
    public async Task Microsoft_To_Do_linked_title_remains_provider_owned()
    {
        var (store, service) = await CreateAsync();
        var task = new TaskItem
        {
            Id = "provider_title_microsoft",
            Title = "Synthetic Microsoft To Do title",
            SourceIntegrationId = IntegrationIds.MicrosoftToDo,
            SourceExternalId = "synthetic_microsoft_source",
            SourceProviderTaskId = "synthetic_microsoft_provider_task",
        };
        await store.UpsertTaskAsync(task);

        var error = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id,
            Title = OptionalValue<string?>.Set("Synthetic local title"),
        }));

        Assert.Equal("provider_restricted", error.Code);
        Assert.Equal(task.Title, (await store.GetTaskAsync(task.Id))!.Title);
        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.MicrosoftToDo));
    }

    [Fact]
    public async Task Todoist_replica_without_provider_task_identity_cannot_rename_title()
    {
        var (store, service) = await CreateAsync();
        var task = new TaskItem
        {
            Id = "provider_title_replica_without_remote_id",
            Title = "Synthetic Todoist title",
            SourceIntegrationId = IntegrationIds.Todoist,
        };
        await store.UpsertTaskAsync(task);

        Assert.DoesNotContain("title", TaskFieldCapabilities.EditableFields(task));
        var error = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() => service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id,
            Title = OptionalValue<string?>.Set("Synthetic local title"),
        }));

        Assert.Equal("provider_restricted", error.Code);
        Assert.Equal(task.Title, (await store.GetTaskAsync(task.Id))!.Title);
        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Personal_cloud_connected_Todoist_title_rename_queues_provider_write()
    {
        var (store, _) = await CreateAsync();
        var cloud = new PersonalCloudConnectionProfile
        {
            InstanceId = "cloud_instance_title_test",
            DeviceId = "device_title_test",
            ServiceOrigin = new Uri("https://synthetic.invalid"),
            ArtifactVersion = "test",
            ConnectedAt = DateTimeOffset.UtcNow,
        };
        var task = new TaskItem
        {
            Id = "provider_title_cloud_test",
            Title = "Synthetic Todoist title",
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_cloud_title_source",
            SourceProviderTaskId = "synthetic_cloud_title_task",
        };
        await store.CreateTaskWithPersonalCloudIntentAsync(task, cloud.InstanceId, cloud.DeviceId);
        var service = new TaskApplicationService(store, () => cloud);

        var updated = await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id,
            Title = OptionalValue<string?>.Set("Synthetic cloud title"),
        });

        Assert.Equal("Synthetic cloud title", updated.Title);
        var pendingTitle = Assert.Single(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
        Assert.Equal(task.Id, pendingTitle.TaskId);
        Assert.Equal(task.SourceProviderTaskId, pendingTitle.ProviderTaskId);
    }

    [Fact]
    public async Task Local_title_trim_is_saved_as_a_real_change()
    {
        var (store, service) = await CreateAsync();
        var task = new TaskItem { Id = "local_title_trim", Title = "  Synthetic local title  " };
        await store.UpsertTaskAsync(task);

        var updated = await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id,
            Title = OptionalValue<string?>.Set("Synthetic local title"),
        });

        Assert.Equal("Synthetic local title", updated.Title);
        Assert.Equal("Synthetic local title", (await store.GetTaskAsync(task.Id))!.Title);
    }

    [Fact]
    public async Task Provider_linked_padded_title_noop_preserves_the_stored_provider_title_without_personal_cloud()
    {
        var (store, service) = await CreateAsync();
        var task = new TaskItem
        {
            Id = "provider_title_whitespace_without_cloud",
            Title = "  Synthetic Todoist title  ",
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_title_whitespace_source",
            SourceProviderTaskId = "synthetic_title_whitespace_provider_task",
        };
        await store.UpsertTaskAsync(task);

        var updated = await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id,
            Title = OptionalValue<string?>.Set(" Synthetic Todoist title "),
        });

        Assert.Equal(task.Title, updated.Title);
        Assert.Equal(task.Title, (await store.GetTaskAsync(task.Id))!.Title);
        Assert.Empty(await store.GetPendingTaskTitleUpdatesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task Provider_linked_padded_title_noop_with_personal_cloud_preserves_title_without_outbox_mutation()
    {
        var (store, _) = await CreateAsync();
        var cloud = new PersonalCloudConnectionProfile
        {
            InstanceId = "instance_provider_title_noop",
            DeviceId = "device_provider_title_noop",
            ServiceOrigin = new Uri("https://synthetic.invalid"),
            ArtifactVersion = "test",
            ConnectedAt = DateTimeOffset.UtcNow,
        };
        var task = new TaskItem
        {
            Id = "provider_title_cloud_whitespace",
            Title = "  Synthetic Todoist title  ",
            SpaceId = SpaceIds.Default,
            IntegrationId = IntegrationIds.Local,
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_title_cloud_source",
            SourceProviderTaskId = "synthetic_title_cloud_provider_task",
        };
        await store.CreateTaskWithPersonalCloudIntentAsync(task, cloud.InstanceId, cloud.DeviceId);
        var before = await store.GetPendingPersonalCloudOutboxAsync(cloud.InstanceId, cloud.DeviceId);
        var service = new TaskApplicationService(store, () => cloud);

        var updated = await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = task.Id,
            Title = OptionalValue<string?>.Set(" Synthetic Todoist title "),
        });

        Assert.Equal(task.Title, updated.Title);
        Assert.Equal(task.Title, (await store.GetTaskAsync(task.Id))!.Title);
        var after = await store.GetPendingPersonalCloudOutboxAsync(cloud.InstanceId, cloud.DeviceId);
        Assert.Equal(before, after);
        Assert.Equal(PersonalCloudK0Protocol.CreateTaskOperation, Assert.Single(after).Operation);
    }

    [Fact]
    public async Task Provider_linked_subtask_cannot_move_to_another_space_on_its_own()
    {
        var (store, service) = await CreateAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_source", Name = "Source" });
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_target", Name = "Target" });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "provider_parent",
            Title = "Synthetic parent",
            SpaceId = "space_source",
        });
        var providerSubtask = new TaskItem
        {
            Id = "provider_subtask",
            Title = "Synthetic provider subtask",
            SpaceId = "space_source",
            ParentId = "provider_parent",
            IntegrationId = IntegrationIds.Todoist,
            ExternalId = "remote_subtask",
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "remote_subtask",
            SourceProviderTaskId = "remote_subtask",
        };
        var localSubtask = new TaskItem
        {
            Id = "local_subtask",
            Title = "Synthetic Openza subtask",
            SpaceId = "space_source",
            ParentId = "provider_parent",
            IntegrationId = IntegrationIds.Local,
        };
        await store.UpsertTaskAsync(providerSubtask);
        await store.UpsertTaskAsync(localSubtask);

        await Assert.ThrowsAsync<OperationRestrictedException>(() => service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = providerSubtask.Id,
            Space = OptionalValue<string?>.Set("space_target"),
        }));
        await Assert.ThrowsAsync<OperationRestrictedException>(() => service.MoveTaskToSpaceAsync(providerSubtask.Id, "space_target"));
        Assert.Equal("space_source", (await store.GetTaskAsync(providerSubtask.Id))!.SpaceId);

        var movedLocalSubtask = await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = localSubtask.Id,
            Space = OptionalValue<string?>.Set("space_target"),
        });
        Assert.Equal("space_target", movedLocalSubtask.SpaceId);
        Assert.Null(movedLocalSubtask.ParentId);
    }

    [Fact]
    public async Task Cloud_provider_replica_without_external_id_reports_provider_capabilities()
    {
        var (store, service) = await CreateAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_replica_source", Name = "Source" });
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_replica_target", Name = "Target" });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "replica_parent",
            Title = "Synthetic parent",
            SpaceId = "space_replica_source",
        });
        var replica = new TaskItem
        {
            Id = "provider_replica_without_external_id",
            Title = "Synthetic provider replica",
            SpaceId = "space_replica_source",
            ParentId = "replica_parent",
            IntegrationId = IntegrationIds.Local,
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceConnectionId = "todoist_default",
            SourceProviderTaskId = "remote_replica",
        };
        await store.UpsertTaskAsync(replica);
        var storedReplica = (await store.GetTaskAsync(replica.Id))!;

        Assert.Equal(IntegrationIds.Todoist, TaskFieldCapabilities.SourceName(storedReplica));
        Assert.DoesNotContain("spaceId", TaskFieldCapabilities.EditableFields(storedReplica));
    }

    [Fact]
    public async Task Cloud_provider_replica_without_external_id_cannot_move_by_itself()
    {
        var (store, service) = await CreateAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_replica_guard_source", Name = "Source" });
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_replica_guard_target", Name = "Target" });
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "replica_guard_parent",
            Title = "Synthetic parent",
            SpaceId = "space_replica_guard_source",
        });
        var replica = new TaskItem
        {
            Id = "provider_replica_guard",
            Title = "Synthetic provider replica",
            SpaceId = "space_replica_guard_source",
            ParentId = "replica_guard_parent",
            IntegrationId = IntegrationIds.Local,
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceConnectionId = "todoist_default",
            SourceProviderTaskId = "remote_replica_guard",
        };
        await store.UpsertTaskAsync(replica);

        await Assert.ThrowsAsync<OperationRestrictedException>(() => service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = replica.Id,
            Space = OptionalValue<string?>.Set("space_replica_guard_target"),
        }));
        Assert.Equal("space_replica_guard_source", (await store.GetTaskAsync(replica.Id))!.SpaceId);
    }

    [Fact]
    public async Task Labels_resolve_exact_id_before_name_and_reject_ambiguous_names()
    {
        var (store, service) = await CreateAsync();
        await InsertLabelsWithDuplicateNamesAsync(store.DatabasePath);

        var exact = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Exact", Labels = ["label_two"] });
        Assert.Equal("label_two", Assert.Single(exact.Labels).Id);

        var error = await Assert.ThrowsAsync<ReferenceResolutionException>(() =>
            service.CreateTaskAsync(new CreateTaskRequest { Title = "Ambiguous", Labels = ["focus"] }));
        Assert.Contains("Use its exact id", error.Message);
    }

    [Fact]
    public async Task Unknown_label_name_intentionally_creates_local_label()
    {
        var (_, service) = await CreateAsync();

        var created = await service.CreateTaskAsync(new CreateTaskRequest { Title = "New label", Labels = ["Brand new"] });

        var label = Assert.Single(created.Labels);
        Assert.StartsWith("label_", label.Id);
        Assert.Equal("Brand new", label.Name);
        Assert.Equal(IntegrationIds.Local, label.IntegrationId);
    }

    [Fact]
    public async Task Update_completion_is_atomic_and_queues_provider_write_back()
    {
        var (store, service) = await CreateAsync();
        var created = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Provider task" });
        await store.UpsertTaskAsync(created with
        {
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "remote-1",
            SourceProviderTaskId = "remote-1",
        });
        var original = (await service.GetTaskAsync(created.Id))!;

        var completed = await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = original.Id,
            ExpectedRevision = original.Revision,
            Completed = OptionalValue<bool>.Set(true),
        });

        Assert.True(completed.IsCompleted);
        Assert.Equal("Provider task", completed.Title);
        Assert.Equal(original.Revision + 1, completed.Revision);
        var pending = Assert.Single(await store.GetPendingCompletionsAsync(IntegrationIds.Todoist));
        Assert.True(pending.Completed);
        Assert.Equal("remote-1", pending.ProviderTaskId);
    }

    [Fact]
    public async Task Delete_rejects_stale_revision_without_deleting()
    {
        var (_, service) = await CreateAsync();
        var created = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Keep on conflict" });
        _ = await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.Id,
            ExpectedRevision = created.Revision,
            Title = OptionalValue<string?>.Set("Changed"),
        });

        await Assert.ThrowsAsync<TaskConflictException>(() => service.DeleteTaskAsync(created.Id, created.Revision));
        Assert.NotNull(await service.GetTaskAsync(created.Id));
    }

    [Fact]
    public async Task DeleteTaskAsync_moves_the_subtree_to_recently_deleted_and_restores_it()
    {
        var (store, service) = await CreateAsync();
        var parent = new TaskItem { Id = "desktop_single_delete_parent", Title = "Synthetic parent" };
        var child = new TaskItem { Id = "desktop_single_delete_child", Title = "Synthetic child", ParentId = parent.Id };
        await store.UpsertTaskAsync(parent);
        await store.UpsertTaskAsync(child);
        var storedParent = (await store.GetTaskAsync(parent.Id))!;

        await service.DeleteTaskAsync(parent.Id, storedParent.Revision);

        Assert.Null(await store.GetTaskAsync(parent.Id));
        Assert.Null(await store.GetTaskAsync(child.Id));
        Assert.Equal(0, (await store.GetTaskCountsAsync()).All);
        var deleted = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted, IncludeSubtasks = true });
        Assert.Equal(2, deleted.Count);
        Assert.Equal(2, await service.ChangeRecentlyDeletedAsync(child.Id, permanently: false));
        Assert.NotNull(await store.GetTaskAsync(parent.Id));
        Assert.Equal(parent.Id, (await store.GetTaskAsync(child.Id))!.ParentId);
    }

    [Fact]
    public async Task Recently_deleted_subtasks_follow_their_project_or_live_parent_to_its_current_space()
    {
        var (store, service) = await CreateAsync();
        const string target = "space_restore_target";
        await store.UpsertSpaceAsync(new SpaceItem { Id = target, Name = "Target" });
        var project = new ProjectItem { Id = "restore_project", Name = "Restore project" };
        await store.UpsertProjectAsync(project);
        var parent = new TaskItem { Id = "restore_parent", Title = "Parent", ProjectId = project.Id };
        var child = new TaskItem { Id = "restore_child", Title = "Child", ParentId = parent.Id };
        await store.UpsertTaskAsync(parent);
        await store.UpsertTaskAsync(child);
        await service.DeleteTaskAsync(child.Id);
        await store.MoveProjectAsync(project.Id, target, null, null);
        Assert.Equal(1, await service.ChangeRecentlyDeletedAsync(child.Id, permanently: false));
        Assert.Equal(target, (await store.GetTaskAsync(child.Id))!.SpaceId);
        Assert.Equal(parent.Id, (await store.GetTaskAsync(child.Id))!.ParentId);

        await service.DeleteTaskAsync(parent.Id);
        await store.MoveProjectAsync(project.Id, parent.SpaceId, null, null);
        Assert.Equal(2, await service.ChangeRecentlyDeletedAsync(child.Id, permanently: false));
        Assert.Equal(project.Id, (await store.GetTaskAsync(parent.Id))!.ProjectId);
        Assert.Equal(parent.SpaceId, (await store.GetTaskAsync(parent.Id))!.SpaceId);
        Assert.Equal(parent.SpaceId, (await store.GetTaskAsync(child.Id))!.SpaceId);
        Assert.Equal(parent.Id, (await store.GetTaskAsync(child.Id))!.ParentId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recently_deleted_purge_changes_only_the_requested_rows(bool emptyView)
    {
        var (store, service) = await CreateAsync();
        var parent = new TaskItem { Id = "purge_parent", Title = "Parent" };
        var child = new TaskItem { Id = "purge_child", Title = "Child", ParentId = parent.Id };
        var sibling = new TaskItem { Id = "purge_sibling", Title = "Sibling", ParentId = parent.Id };
        foreach (var task in new[] { parent, child, sibling })
            await store.UpsertTaskAsync(task);
        await service.DeleteTaskAsync(parent.Id);
        Assert.Equal(1, await service.ChangeRecentlyDeletedAsync(emptyView ? null : child.Id, permanently: true,
            visibleIds: emptyView ? [child.Id] : null));
        Assert.Equal(new[] { parent.Id, sibling.Id }, (await store.GetTasksAsync(new TaskQuery
            { Kind = TaskListKind.Deleted, IncludeSubtasks = true })).Select(t => t.Id).Order());
    }

    [Fact]
    public async Task Restoring_a_subtask_after_purging_its_parent_puts_it_in_the_inbox()
    {
        var (store, service) = await CreateAsync();
        var parent = new TaskItem { Id = "purged_parent", Title = "Parent" };
        var child = new TaskItem { Id = "restored_child", Title = "Child", ParentId = parent.Id };
        await store.UpsertTaskAsync(parent);
        await store.UpsertTaskAsync(child);
        await service.DeleteTaskAsync(parent.Id);
        await service.ChangeRecentlyDeletedAsync(parent.Id, permanently: true);

        Assert.Equal(1, await service.ChangeRecentlyDeletedAsync(child.Id, permanently: false));
        Assert.Null((await store.GetTaskAsync(child.Id))!.ParentId);
        Assert.Contains(await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Inbox }), task => task.Id == child.Id);
    }

    [Fact]
    public async Task Recently_deleted_group_keeps_subtasks_with_the_restored_parent_when_projects_diverge()
    {
        var (store, service) = await CreateAsync();
        var target = new SpaceItem { Id = "space_restore_target", Name = "Target" };
        await store.UpsertSpaceAsync(target);
        var project = new ProjectItem { Id = "restore_project", Name = "Moving project" };
        var other = new ProjectItem { Id = "restore_other", Name = "Unmoved project" };
        await store.UpsertProjectAsync(project);
        await store.UpsertProjectAsync(other);
        var parent = new TaskItem { Id = "restore_parent", Title = "Parent", ProjectId = project.Id };
        var child = new TaskItem { Id = "restore_child", Title = "Child", ParentId = parent.Id, ProjectId = other.Id, WorkflowStatus = TaskWorkflowStatus.Next };
        await store.UpsertTaskAsync(parent);
        await store.UpsertTaskAsync(child);
        await service.DeleteTaskAsync(parent.Id);
        await store.MoveProjectAsync(project.Id, target.Id, null, null);

        Assert.Equal(2, await service.ChangeRecentlyDeletedAsync(parent.Id, permanently: false));
        var linked = (await store.GetTaskAsync(child.Id))!;
        Assert.Equal(target.Id, linked.SpaceId);
        Assert.Equal(parent.Id, linked.ParentId);
        Assert.Null(linked.ProjectId);
        Assert.Equal(TaskWorkflowStatus.Inbox, linked.WorkflowStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recently_deleted_parent_restores_its_live_subtree_without_crossing_spaces(bool archived)
    {
        var (store, service) = await CreateAsync();
        var target = new SpaceItem { Id = "space_restore_target", Name = "Target" };
        await store.UpsertSpaceAsync(target);
        var project = new ProjectItem { Id = "restore_project", Name = "Restore project" };
        await store.UpsertProjectAsync(project);
        var parent = new TaskItem { Id = "restore_parent", Title = "Parent", ProjectId = project.Id, WorkflowStatus = TaskWorkflowStatus.Next };
        await store.UpsertTaskAsync(parent);
        await service.DeleteTaskAsync(parent.Id);
        await store.MoveProjectAsync(project.Id, target.Id, null, null);
        if (archived)
            await store.UpsertSpaceAsync(target with { IsArchived = true });
        var child = new TaskItem { Id = "restore_child", Title = "Child", ParentId = parent.Id };
        await store.UpsertTaskAsync(child);

        Assert.Equal(1, await service.ChangeRecentlyDeletedAsync(parent.Id, permanently: false));
        var restored = (await store.GetTaskAsync(parent.Id))!;
        var linked = (await store.GetTaskAsync(child.Id))!;
        Assert.Equal(archived ? parent.SpaceId : target.Id, restored.SpaceId);
        Assert.Equal(archived ? null : project.Id, restored.ProjectId);
        Assert.Equal(archived ? TaskWorkflowStatus.Inbox : TaskWorkflowStatus.Next, restored.WorkflowStatus);
        Assert.Equal(restored.SpaceId, linked.SpaceId);
        Assert.Equal(parent.Id, linked.ParentId);
    }

    [Fact]
    public async Task Bulk_notes_and_priority_use_legacy_mutations_when_cloud_has_no_workspace()
    {
        var (store, _) = await CreateAsync();
        var cloud = new PersonalCloudConnectionProfile
        {
            InstanceId = "instance_bulk_legacy",
            DeviceId = "device_bulk_legacy",
            ServiceOrigin = new Uri("https://synthetic.invalid"),
            ArtifactVersion = "test",
            ConnectedAt = DateTimeOffset.UtcNow,
        };
        var service = new TaskApplicationService(store, () => cloud);
        var first = await service.CreateTaskAsync(new CreateTaskRequest { Title = "First" });
        var second = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Second" });
        var result = await service.EditTasksAsync([first.Id, second.Id], new UpdateTaskRequest
        {
            TaskId = first.Id,
            Notes = OptionalValue<string?>.Set("Bulk notes"),
            Priority = OptionalValue<int>.Set(1),
        });

        Assert.All(result.Items, item => Assert.Null(item.Error));
        foreach (var id in new[] { first.Id, second.Id })
        {
            var task = (await store.GetTaskAsync(id))!;
            Assert.Equal("Bulk notes", task.Notes);
            Assert.Equal(1, task.Priority);
        }
        Assert.DoesNotContain(await store.GetPendingPersonalCloudOutboxAsync(cloud.InstanceId, cloud.DeviceId),
            entry => entry.Operation == "task.patch");
    }

    [Fact]
    public async Task Bulk_edit_keeps_results_and_undo_when_a_later_task_fails_unexpectedly()
    {
        var (store, service) = await CreateAsync();
        var first = await service.CreateTaskAsync(new CreateTaskRequest { Title = "First" });
        var second = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Second" });
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = $"CREATE TRIGGER fail_second BEFORE UPDATE ON tasks WHEN NEW.id='{second.Id}' BEGIN SELECT RAISE(ABORT,'synthetic failure'); END";
            await command.ExecuteNonQueryAsync();
        }

        var result = await service.EditTasksAsync([first.Id, second.Id], new UpdateTaskRequest
        {
            TaskId = first.Id,
            Priority = OptionalValue<int>.Set(1),
        });

        Assert.Null(result.Items[0].Error);
        Assert.Contains("synthetic failure", result.Items[1].Error);
        Assert.Null(Assert.Single(await service.UndoTasksAsync(result.Undo)).Error);
        Assert.Equal(first.Priority, (await store.GetTaskAsync(first.Id))!.Priority);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bulk_delete_reports_every_selected_task_covered_by_a_selected_ancestor(bool fails)
    {
        var (store, service) = await CreateAsync();
        var parent = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Parent" });
        var child = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Child", ParentId = parent.Id });
        var grandchild = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Grandchild", ParentId = child.Id });
        if (fails)
            await store.UpsertTaskAsync((await store.GetTaskAsync(child.Id))! with
            {
                // A task that lives only in the other app, which Openza cannot delete.
                ProviderConnectionId = "todoist_default",
            });

        var result = await service.DeleteTasksAsync([grandchild.Id, parent.Id]);

        Assert.Equal([grandchild.Id, parent.Id], result.Items.Select(item => item.Id));
        Assert.Equal(fails, result.Items[1].Error is not null);
        Assert.Equal(result.Items[1].Error, result.Items[0].Error);
        if (!fails)
        {
            var undone = await service.UndoTasksAsync(result.Undo);
            Assert.Equal(2, undone.Count);
            Assert.All(undone, item => Assert.Null(item.Error));
        }
    }

    [Fact]
    public async Task Bulk_undo_reports_the_root_too_when_a_covered_subtask_changed()
    {
        var (store, service) = await CreateAsync();
        var parent = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Parent" });
        var child = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Child", ParentId = parent.Id });
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_bulk", Name = "Other" });
        var result = await service.EditTasksAsync([parent.Id, child.Id], new UpdateTaskRequest
        {
            TaskId = parent.Id, Space = OptionalValue<string?>.Set("space_bulk"),
        });
        Assert.All(result.Items, item => Assert.Null(item.Error));
        await service.UpdateTaskAsync(new UpdateTaskRequest { TaskId = child.Id, Priority = OptionalValue<int>.Set(1) });

        var undone = await service.UndoTasksAsync(result.Undo);

        Assert.Equal([parent.Id, child.Id], undone.Select(item => item.Id));
        Assert.All(undone, item => Assert.NotNull(item.Error));
    }

    [Fact]
    public async Task Bulk_edit_cancelled_partway_keeps_the_undo_for_saved_tasks()
    {
        var (store, service) = await CreateAsync();
        var ids = new List<string>();
        foreach (var title in new[] { "First", "Second", "Third" })
            ids.Add((await service.CreateTaskAsync(new CreateTaskRequest { Title = title, Priority = 3 })).Id);
        using var cancellation = new CancellationTokenSource();
        var lookups = 0;
        // Each task looks up the cloud profile twice; cancel as the second task is being saved.
        var cancelling = new TaskApplicationService(store, () =>
        {
            if (++lookups == 3) cancellation.Cancel();
            return null;
        });

        var result = await cancelling.EditTasksAsync(ids, new UpdateTaskRequest
        {
            TaskId = ids[0], Priority = OptionalValue<int>.Set(1),
        }, cancellation.Token);

        Assert.Equal([null, "Cancelled.", "Cancelled."], result.Items.Select(item => item.Error));
        Assert.Equal(3, (await store.GetTaskAsync(ids[1]))!.Priority);
        Assert.Null(Assert.Single(await service.UndoTasksAsync(result.Undo)).Error);
        Assert.Equal(3, (await store.GetTaskAsync(ids[0]))!.Priority);
    }

    [Fact]
    public async Task Bulk_labels_add_and_remove_only_what_changed_and_undo_each_task()
    {
        var (store, service) = await CreateAsync();
        var first = await service.CreateTaskAsync(new CreateTaskRequest { Title = "First", Labels = ["shared", "partial"] });
        var second = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Second", Labels = ["shared"] });
        var done = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Already", Labels = ["added"] });
        async Task<string[]> Labels(string id) => (await store.GetTaskAsync(id))!.Labels
            .Select(label => label.Name).Order().ToArray();
        // Added after the picker was opened, for example by sync.
        await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = second.Id, Labels = OptionalValue<IReadOnlyList<string>>.Set(["shared", "late"]),
        });
        var ids = new[] { first.Id, second.Id, done.Id };
        var revision = (await store.GetTaskAsync(done.Id))!.Revision;

        var result = await service.EditTasksAsync(ids, new UpdateTaskRequest { TaskId = first.Id },
            labels: new TaskLabelChange(["added"], ["shared"]));

        Assert.All(result.Items, item => Assert.Null(item.Error));
        Assert.Equal([false, false, true], result.Items.Select(item => item.Unchanged));
        Assert.Equal(new[] { "added", "partial" }, await Labels(first.Id));
        Assert.Equal(new[] { "added", "late" }, await Labels(second.Id));
        Assert.Equal(revision, (await store.GetTaskAsync(done.Id))!.Revision);
        Assert.Equal(2, result.Undo.Count);

        Assert.All(await service.UndoTasksAsync(result.Undo), item => Assert.Null(item.Error));
        Assert.Equal(new[] { "partial", "shared" }, await Labels(first.Id));
        Assert.Equal(new[] { "late", "shared" }, await Labels(second.Id));
        Assert.Equal(new[] { "added" }, await Labels(done.Id));

        var nothing = await service.EditTasksAsync(ids, new UpdateTaskRequest { TaskId = first.Id },
            labels: new TaskLabelChange([], ["missing"]));
        Assert.All(nothing.Items, item => Assert.True(item.Unchanged));
        Assert.Empty(nothing.Undo);
    }

    [Fact]
    public async Task Bulk_reopen_undo_restores_the_original_completion_time()
    {
        var (store, service) = await CreateAsync();
        var task = new TaskItem
        {
            Id = "bulk_reopen",
            Title = "Synthetic completed task",
            CompletionState = TaskCompletionState.Completed,
            CompletedAt = DateTimeOffset.Parse("2026-08-01T17:00:00Z"),
        };
        await store.UpsertTaskAsync(task);
        var result = await service.EditTasksAsync([task.Id], new UpdateTaskRequest
        {
            TaskId = task.Id,
            Completed = OptionalValue<bool>.Set(false),
        });
        Assert.Null(Assert.Single(result.Items).Error);
        Assert.Null((await store.GetTaskAsync(task.Id))!.CompletedAt);
        Assert.Null(Assert.Single(await service.UndoTasksAsync(result.Undo)).Error);
        Assert.Equal(task.CompletedAt, (await store.GetTaskAsync(task.Id))!.CompletedAt);
    }

    [Fact]
    public async Task Bulk_planned_date_undo_queues_the_original_exact_time_for_Todoist()
    {
        var (store, service) = await CreateAsync();
        var task = new TaskItem
        {
            Id = "bulk_todoist_date",
            Title = "Synthetic Todoist task",
            SourceIntegrationId = IntegrationIds.Todoist,
            SourceExternalId = "synthetic_due_source",
            SourceProviderTaskId = "synthetic_due_task",
            PlannedAt = DateTimeOffset.Parse("2026-08-01T17:00:00Z"),
        };
        await store.UpsertTaskAsync(task);
        var result = await service.EditTasksAsync([task.Id], new UpdateTaskRequest
        {
            TaskId = task.Id,
            PlannedOn = OptionalValue<DateOnly?>.Set(new DateOnly(2026, 8, 3)),
        });
        Assert.Null(Assert.Single(result.Items).Error);
        Assert.Null(Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist)).PlannedAt);
        Assert.Null(Assert.Single(await service.UndoTasksAsync(result.Undo)).Error);
        Assert.Equal(task.PlannedAt, Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist)).PlannedAt);
    }

    [Fact]
    public async Task Bulk_date_undo_restores_original_exact_dates()
    {
        var (store, service) = await CreateAsync();
        var original = new TaskItem
        {
            Id = "bulk_exact_date",
            Title = "Synthetic task",
            PlannedAt = DateTimeOffset.Parse("2026-08-01T17:00:00Z"),
            DeadlineAt = DateTimeOffset.Parse("2026-08-02T18:00:00Z"),
        };
        await store.UpsertTaskAsync(original);
        var result = await service.EditTasksAsync([original.Id], new UpdateTaskRequest
        {
            TaskId = original.Id,
            PlannedOn = OptionalValue<DateOnly?>.Set(new DateOnly(2026, 8, 3)),
            DeadlineOn = OptionalValue<DateOnly?>.Set(null),
        });
        Assert.Null(Assert.Single(result.Items).Error);
        Assert.Null((await store.GetTaskAsync(original.Id))!.PlannedAt);
        Assert.Null(Assert.Single(await service.UndoTasksAsync(result.Undo)).Error);
        var restored = (await store.GetTaskAsync(original.Id))!;
        Assert.Equal(original.PlannedAt, restored.PlannedAt);
        Assert.Equal(original.DeadlineAt, restored.DeadlineAt);
    }

    [Fact]
    public async Task Bulk_delete_undo_does_not_restore_a_later_deletion_of_the_same_subtree()
    {
        var (store, service) = await CreateAsync();
        var parent = new TaskItem { Id = "bulk_deleted_parent", Title = "Synthetic parent" };
        var child = new TaskItem { Id = "bulk_deleted_child", Title = "Synthetic child", ParentId = parent.Id };
        await store.UpsertTaskAsync(parent);
        await store.UpsertTaskAsync(child);

        var deletion = await service.DeleteTasksAsync([parent.Id, child.Id]);
        Assert.Equal(2, deletion.Items.Count);
        Assert.All(deletion.Items, item => Assert.Null(item.Error));
        var undone = await service.UndoTasksAsync(deletion.Undo);
        Assert.Equal(2, undone.Count);
        Assert.All(undone, item => Assert.Null(item.Error));
        Assert.Equal(parent.Id, (await store.GetTaskAsync(child.Id))!.ParentId);

        Assert.Null(Assert.Single((await service.DeleteTasksAsync([parent.Id])).Items).Error);
        Assert.All(await service.UndoTasksAsync(deletion.Undo), item => Assert.NotNull(item.Error));
        Assert.Null(await store.GetTaskAsync(parent.Id));
        Assert.Null(await store.GetTaskAsync(child.Id));
    }

    [Fact]
    public async Task TryDeleteTaskSubtreeAsync_refuses_stale_descendant_revision_without_partial_deletion()
    {
        var (store, _) = await CreateAsync();
        var parent = new TaskItem { Id = "atomic_delete_parent", Title = "Synthetic parent" };
        var child = new TaskItem { Id = "atomic_delete_child", Title = "Synthetic child", ParentId = parent.Id };
        var grandchild = new TaskItem { Id = "atomic_delete_grandchild", Title = "Synthetic grandchild", ParentId = child.Id };
        await store.UpsertTaskAsync(parent);
        await store.UpsertTaskAsync(child);
        await store.UpsertTaskAsync(grandchild);
        var storedParent = (await store.GetTaskAsync(parent.Id))!;
        var storedChild = (await store.GetTaskAsync(child.Id))!;
        var storedGrandchild = (await store.GetTaskAsync(grandchild.Id))!;
        var expected = new[] { storedGrandchild, storedChild with { Revision = storedChild.Revision + 1 }, storedParent };

        Assert.False(await store.TryDeleteTaskSubtreeAsync(parent.Id, expected));
        Assert.NotNull(await store.GetTaskAsync(parent.Id));
        Assert.NotNull(await store.GetTaskAsync(child.Id));
        Assert.NotNull(await store.GetTaskAsync(grandchild.Id));
    }

    [Fact]
    public async Task Personal_cloud_subtree_delete_requires_one_task_delete_per_entity()
    {
        var (store, _) = await CreateAsync();
        var root = new TaskItem { Id = "cloud_delete_root", Title = "Synthetic cloud root" };
        var child = new TaskItem { Id = "cloud_delete_child", Title = "Synthetic cloud child", ParentId = root.Id };
        var grandchild = new TaskItem { Id = "cloud_delete_grandchild", Title = "Synthetic cloud grandchild", ParentId = child.Id };
        await store.UpsertTaskAsync(root);
        await store.UpsertTaskAsync(child);
        await store.UpsertTaskAsync(grandchild);
        var expected = new[]
        {
            (await store.GetTaskAsync(root.Id))!,
            (await store.GetTaskAsync(child.Id))!,
            (await store.GetTaskAsync(grandchild.Id))!,
        };
        var versions = expected.ToDictionary(task => task.Id, _ => 1L, StringComparer.Ordinal);

        var entries = await store.DeleteTaskSubtreeWithPersonalCloudIntentAsync(
            root.Id, expected, versions, DateTimeOffset.UtcNow,
            "instance_subtree_delete_contract", "device_subtree_delete_contract");

        Assert.Equal(3, entries.Count);
        var mutations = entries.Select(entry => PersonalCloudDeleteCodec.ParseMutation(
            entry.CanonicalJson, "instance_subtree_delete_contract")).ToArray();
        Assert.Equal(expected.Select(task => task.Id).ToHashSet(StringComparer.Ordinal),
            mutations.Select(mutation => mutation.EntityId).ToHashSet(StringComparer.Ordinal));
        Assert.All(mutations, mutation => Assert.Equal("task.delete", mutation.Operation));
    }

    [Fact]
    public async Task Schedule_edits_recalculate_duration_and_keep_planned_date_unchanged()
    {
        var (_, service) = await CreateAsync();
        var initialStart = new DateTimeOffset(2030, 1, 17, 8, 0, 0, TimeSpan.Zero);
        var created = await service.CreateTaskAsync(new CreateTaskRequest
        {
            Title = "Write draft",
            Status = TaskWorkflowStatus.Next,
            PlannedOn = new DateOnly(2030, 1, 17),
            ScheduledStart = initialStart,
            DurationMinutes = 30,
        });
        var start = new DateTimeOffset(2030, 1, 17, 9, 0, 0, TimeSpan.FromHours(5.5));

        var scheduled = await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.Id,
            ScheduledStart = OptionalValue<DateTimeOffset?>.Set(start),
            ScheduledEnd = OptionalValue<DateTimeOffset?>.Set(start.AddHours(1)),
        });
        Assert.Equal(start, scheduled.ScheduledStart);
        Assert.Equal(start.AddHours(1), scheduled.ScheduledEnd);
        Assert.Equal(TaskWorkflowStatus.Next, scheduled.WorkflowStatus);
        Assert.Equal(created.PlannedOn, scheduled.PlannedOn);
        Assert.Equal(60, scheduled.DurationMinutes);

        var renamed = await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.Id,
            Title = OptionalValue<string?>.Set("Write first draft"),
        });
        Assert.Equal(start, renamed.ScheduledStart);
        Assert.Equal(start.AddHours(1), renamed.ScheduledEnd);
        Assert.Equal(60, renamed.DurationMinutes);

        var cleared = await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.Id,
            ScheduledStart = OptionalValue<DateTimeOffset?>.Set(null),
            ScheduledEnd = OptionalValue<DateTimeOffset?>.Set(null),
        });
        Assert.Null(cleared.ScheduledStart);
        Assert.Null(cleared.ScheduledEnd);
        Assert.Null(cleared.DurationMinutes);
        Assert.Equal(TaskWorkflowStatus.Next, cleared.WorkflowStatus);
        Assert.Equal(created.PlannedOn, cleared.PlannedOn);
    }

    [Fact]
    public async Task Start_only_schedule_edit_infers_duration_from_existing_interval_without_duration()
    {
        var (store, service) = await CreateAsync();
        var originalStart = new DateTimeOffset(2030, 1, 17, 9, 0, 0, TimeSpan.Zero);
        await store.UpsertTaskAsync(new TaskItem
        {
            Id = "scheduled_without_duration",
            Title = "Existing interval",
            ScheduledStart = originalStart,
            ScheduledEnd = originalStart.AddHours(1),
        });

        var movedStart = originalStart.AddMinutes(90);
        var moved = await service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = "scheduled_without_duration",
            ScheduledStart = OptionalValue<DateTimeOffset?>.Set(movedStart),
        });

        Assert.Equal(movedStart, moved.ScheduledStart);
        Assert.Equal(movedStart.AddHours(1), moved.ScheduledEnd);
        Assert.Equal(60, moved.DurationMinutes);
    }

    [Fact]
    public async Task Schedule_edits_reject_an_end_without_a_later_start()
    {
        var (_, service) = await CreateAsync();
        var created = await service.CreateTaskAsync(new CreateTaskRequest { Title = "Invalid block" });
        var start = new DateTimeOffset(2030, 1, 17, 9, 0, 0, TimeSpan.Zero);

        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.Id,
            ScheduledEnd = OptionalValue<DateTimeOffset?>.Set(start),
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateTaskAsync(new UpdateTaskRequest
        {
            TaskId = created.Id,
            ScheduledStart = OptionalValue<DateTimeOffset?>.Set(start),
            ScheduledEnd = OptionalValue<DateTimeOffset?>.Set(start),
        }));
        var unchanged = (await service.GetTaskAsync(created.Id))!;
        Assert.Null(unchanged.ScheduledStart);
        Assert.Null(unchanged.ScheduledEnd);
    }

    private async Task<(SqliteTaskStore Store, TaskApplicationService Service)> CreateAsync()
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, $"{Guid.NewGuid():N}.db"));
        var service = new TaskApplicationService(store);
        await service.InitializeAsync();
        return (store, service);
    }

    internal static async Task InsertLabelsWithDuplicateNamesAsync(string databasePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO labels (id, integration_id, name) VALUES ('label_one', 'openza_tasks', 'Focus');
            INSERT INTO labels (id, integration_id, name) VALUES ('label_two', 'openza_tasks', 'FOCUS');
            """;
        await command.ExecuteNonQueryAsync();
    }

    public void Dispose() => TestDirectory.Delete(_directory);
}
