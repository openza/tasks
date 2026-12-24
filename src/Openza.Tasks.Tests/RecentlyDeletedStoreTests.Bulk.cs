using System.Text.Json;
using Openza.Tasks.Application.Tasks;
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
}
