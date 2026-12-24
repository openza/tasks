using System.Text.Json;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

public sealed partial class RecentlyDeletedStoreTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bulk_delete_trashes_every_task_and_one_undo_restores_the_batch(bool synced)
    {
        var store = Store(); await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(1,
            [PersonalCloudWorkspaceTests.Space()], [PersonalCloudWorkspaceTests.Project()],
            [PersonalCloudWorkspaceTests.TaskRecord("task_parent"),
             With(PersonalCloudWorkspaceTests.TaskRecord("task_child"), ("parentId", "task_parent")),
             PersonalCloudWorkspaceTests.TaskRecord("task_other")]));
        var service = new TaskApplicationService(store, Profile);
        string[] ids = ["task_child", "task_other", "task_parent"];

        var deletion = await service.DeleteTasksAsync(ids);

        Assert.All(deletion.Items, item => Assert.Null(item.Error));
        Assert.Equal(ids, (await DeletedAsync(store)).Select(task => task.Id).Order());
        if (synced)
        {
            // Acknowledging the deletions and receiving them back must not count as a later change.
            var deletes = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
            Assert.Equal(3, deletes.Count);
            var sequence = 1L;
            foreach (var entry in deletes)
                await AcknowledgeAsync(store, entry, 2, ++sequence);
            sequence = 1;
            foreach (var entry in deletes)
                await store.ApplyPersonalCloudChangePageAsync(Instance, Device, Change(++sequence, entry.MutationId, "task.deleted", "task",
                    entry.EntityId, 2, new { task = new { id = entry.EntityId, deletedAt = Timestamp(_clock.Now) }, restorable = true }));
        }

        Assert.All(await service.UndoTasksAsync(deletion.Undo), item => Assert.Null(item.Error));

        Assert.Empty(await DeletedAsync(store));
        foreach (var id in ids)
        {
            var task = (await store.GetTaskAsync(id))!;
            Assert.Equal("project_test", task.ProjectId);
            Assert.Equal("label_test", Assert.Single(task.Labels).Id);
            Assert.Equal(id == "task_child" ? "task_parent" : null, task.ParentId);
        }
        Assert.Equal(3, (await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).Count(entry => entry.Operation == "task.restore"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bulk_action_names_a_task_deleted_elsewhere_and_leaves_the_rest_correct(bool delete)
    {
        var store = Store(); await store.InitializeAsync();
        foreach (var id in new[] { "first", "gone", "last" })
            await store.UpsertTaskAsync(new TaskItem { Id = id, Title = $"Title {id}", Priority = 3 });
        await new TaskApplicationService(Store()).DeleteTaskAsync("gone");
        var service = new TaskApplicationService(store);
        string[] ids = ["first", "gone", "last"];

        var result = delete ? await service.DeleteTasksAsync(ids)
            : await service.EditTasksAsync(ids, new UpdateTaskRequest { TaskId = "first", Priority = OptionalValue<int>.Set(1) });

        Assert.Equal(ids, result.Items.Select(item => item.Id));
        Assert.Equal("Title gone", result.Items[1].Title);
        Assert.Equal("This task is in Recently deleted.", result.Items[1].Error);
        Assert.Null(result.Items[0].Error);
        Assert.Null(result.Items[2].Error);
        if (!delete) Assert.All(new[] { "first", "last" }, id => Assert.Equal(1, store.GetTaskAsync(id).Result!.Priority));

        Assert.All(await service.UndoTasksAsync(result.Undo), item => Assert.Null(item.Error));
        Assert.Equal("gone", Assert.Single(await DeletedAsync(store)).Id);
        foreach (var id in new[] { "first", "last" })
            Assert.Equal(3, (await store.GetTaskAsync(id))!.Priority);
    }

    [Fact]
    public async Task Bulk_delete_and_undo_of_many_tasks_fit_the_daily_cloud_budget()
    {
        var ids = Enumerable.Range(1, 50).Select(index => $"task_{index:00}").ToArray();
        var store = await CloudStoreAsync(ids);
        var service = new TaskApplicationService(store, Profile);

        var deletion = await service.DeleteTasksAsync(ids);
        Assert.All(deletion.Items, item => Assert.Null(item.Error));
        Assert.All(await service.UndoTasksAsync(deletion.Undo), item => Assert.Null(item.Error));

        var total = 0L;
        foreach (var operation in new[] { "task.delete", "task.restore" })
            Assert.Equal(50L, await ScalarAsync(store, $"SELECT COUNT(*) FROM personal_cloud_outbox WHERE operation='{operation}'"));
        foreach (var entry in await store.GetPendingPersonalCloudOutboxAsync(Instance, Device))
        {
            using var json = JsonDocument.Parse(entry.CanonicalJson);
            total += PersonalCloudMutationCost.ForBudget(json.RootElement, PersonalCloudMutationCost.DailyWriteCredits);
        }
        Assert.InRange(total, 1, PersonalCloudMutationCost.DailyWriteCredits);
    }

    [Fact]
    public async Task Bulk_label_add_queues_only_the_labels_the_cloud_does_not_have()
    {
        var store = Store(); await store.InitializeAsync();
        await store.SavePersonalCloudWorkspaceCapabilitiesAsync(Instance, true, true);
        // Version 0 global labels reach a desktop only through bootstrap.
        await store.ReplacePersonalCloudWorkspaceFromBootstrapAsync(Instance, Device, PersonalCloudK0Codec.Serialize(new
        {
            protocolVersion = 1, product = "tasks", checkpoint = 1,
            snapshot = new
            {
                spaces = new[] { PersonalCloudWorkspaceTests.Space() }, projects = new[] { PersonalCloudWorkspaceTests.Project() },
                tasks = new[] { PersonalCloudWorkspaceTests.TaskRecord("task_one"), PersonalCloudWorkspaceTests.TaskRecord("task_two") },
                labels = new[] { CloudLabel("label_shared", "Shared") }, taskLabels = Array.Empty<object>(),
                tombstones = Array.Empty<object>(), sourceDescriptors = Array.Empty<object>(), externalCommands = Array.Empty<object>(),
                scopes = Array.Empty<object>(), catalog = Array.Empty<object>(), intents = Array.Empty<object>(), routes = Array.Empty<object>(),
            },
        }));
        var service = new TaskApplicationService(store, Profile);

        var result = await service.EditTasksAsync(["task_one", "task_two"], new UpdateTaskRequest { TaskId = "task_one" },
            labels: new TaskLabelChange(["Shared", "Brand new"], []));

        Assert.All(result.Items, item => Assert.Null(item.Error));
        var queued = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        var added = (await store.GetLabelsAsync()).Single(label => label.Name == "Brand new").Id;
        Assert.Equal([$"label.put {added}", "task.patch task_one", "task.patch task_two"],
            queued.Select(entry => $"{entry.Operation} {entry.EntityId}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Held_label_edit_is_parked_with_the_conflicted_edit_it_follows(bool otherTaskToo)
    {
        var store = await CloudStoreAsync(otherTaskToo ? ["task_test", "task_other"] : ["task_test"]);
        var service = new TaskApplicationService(store, Profile);
        await service.UpdateTaskAsync(new() { TaskId = "task_test", Priority = OptionalValue<int>.Set(1) });
        var priority = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        var ids = otherTaskToo ? new[] { "task_test", "task_other" } : ["task_test"];
        var result = await service.EditTasksAsync(ids, new UpdateTaskRequest { TaskId = "task_test" },
            labels: new TaskLabelChange(["Mine"], []));
        Assert.All(result.Items, item => Assert.Null(item.Error));
        // The older Worker: the bulk label edits are held.
        Assert.True((await store.PreparePersonalCloudLabelQueueAsync(Instance, Device, true, true, default, true)).Deferred);
        // Another computer swapped a label, so the priority edit is refused.
        Assert.True(await store.ParkPersonalCloudTaskConflictAsync(priority));
        var theirs = With(PersonalCloudWorkspaceTests.TaskRecord("task_test", version: 2),
            ("labels", new[] { new { id = "label_theirs", name = "Theirs" } }));
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(2, tasks: [theirs]));

        var upgraded = await store.PreparePersonalCloudLabelQueueAsync(Instance, Device, true, true, default, true, true);

        Assert.DoesNotContain(upgraded.Pending, entry => entry.EntityId == "task_test");
        Assert.Equal(otherTaskToo ? 1 : 0, upgraded.Pending.Count(entry => entry.EntityId == "task_other"));
        Assert.Equal(2L, await ScalarAsync(store, "SELECT COUNT(*) FROM personal_cloud_task_conflicts WHERE entity_id='task_test'"));
        var conflict = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.False(conflict.CanKeepDesktop);
        await store.ResolvePersonalCloudTaskConflictAsync(Instance, conflict.TaskId, keepDesktop: false, expectedRevision: conflict.RevisionToken);
        Assert.Equal("label_theirs", Assert.Single((await store.GetTaskAsync("task_test"))!.Labels).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bulk_undo_never_creates_a_label_in_place_of_one_that_is_gone(bool limited)
    {
        var store = Store(); await store.InitializeAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_elsewhere", Name = "Elsewhere" });
        var label = new LabelItem { Id = "label_gone", Name = "Gone" };
        await store.UpsertTaskAsync(new TaskItem { Id = "first", Title = "First", Labels = [label] });
        var service = new TaskApplicationService(store);
        var result = await service.EditTasksAsync(["first"], new UpdateTaskRequest { TaskId = "first" },
            labels: new TaskLabelChange([], ["Gone"]));
        Assert.Null(Assert.Single(result.Items).Error);
        if (limited) await store.ChangeLabelScopeAsync(label with { SpaceId = "space_elsewhere" }, force: true);
        else await store.DeleteLabelAsync(label.Id);
        var before = (await store.GetLabelsAsync()).Select(item => item.Id).ToArray();

        var undone = Assert.Single(await service.UndoTasksAsync(result.Undo));

        Assert.StartsWith("Not undone", undone.Error);
        Assert.Equal(before, (await store.GetLabelsAsync()).Select(item => item.Id));
        Assert.Empty((await store.GetTaskAsync("first"))!.Labels);
    }

    private static object CloudLabel(string id, string name) =>
        new { id, name, spaceId = (string?)null, entityVersion = 0, deletedAt = (string?)null };
}
