using System.Text.Json;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

/// <summary>
/// Another computer removed the project or Space of a task added here before it was sent. The task survives, and
/// the uploads behind it are no longer held back.
/// </summary>
public sealed partial class PersonalCloudBatchSyncTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_task_in_a_project_removed_elsewhere_is_sent_without_it(bool batch)
    {
        var (store, handler) = await ConflictStoreAsync(batch);
        await store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem
        {
            Id = "task_removed_project", Title = "Added here", Notes = "Keep these notes", SpaceId = "space_test", ProjectId = "project_test",
        }, Instance, Device);
        await PatchAsync(store, "task_second", "notes", "Waiting behind it");
        handler.ConflictEntity = "task_removed_project"; handler.ConflictOperation = "task.createRich"; handler.ConflictCode = "parent_not_found";
        handler.ConflictUnless = "\"projectId\":null";
        handler.CurrentCheckpoint = 2;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, projects: [PersonalCloudWorkspaceTests.Project(2, "2026-10-14T00:00:00.000Z")]);

        // One sync: the refusal waits for the download that shows the removal, then the task is sent again.
        var result = await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Null(result.BlockedCode);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        var task = (await store.GetTaskAsync("task_removed_project"))!;
        Assert.Equal(("space_test", (string?)null, "Keep these notes"), (task.SpaceId, task.ProjectId, task.Notes));
        Assert.Contains(handler.Envelopes, json => json.Contains("task_removed_project") && json.Contains("\"projectId\":null"));
        Assert.Contains(handler.Envelopes, json => json.Contains("Waiting behind it"));
        Assert.Contains(await store.GetSyncNoticesAsync(), notice => notice.Message.Contains("“Added here”") && notice.Message.Contains("no project"));
    }

    [Fact]
    public async Task A_new_task_whose_project_moved_to_another_Space_elsewhere_follows_it()
    {
        var (store, handler) = await ConflictStoreAsync();
        await store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem
        {
            Id = "task_moved_project", Title = "Added here", SpaceId = "space_test", ProjectId = "project_test",
        }, Instance, Device);
        handler.ConflictEntity = "task_moved_project"; handler.ConflictOperation = "task.createRich"; handler.ConflictCode = "parent_not_found";
        handler.ConflictUnless = "space_destination";
        handler.CurrentCheckpoint = 2;
        var project = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.Project(2))!;
        project["spaceId"] = "space_destination";
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, projects: [project]);

        var result = await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Null(result.BlockedCode);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Contains(handler.Envelopes, json => json.Contains("task_moved_project") && json.Contains("\"projectId\":\"project_test\"") && json.Contains("space_destination"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_task_in_a_Space_removed_elsewhere_moves_to_an_open_Space_and_is_sent(bool batch)
    {
        var (store, handler) = await ConflictStoreAsync(batch);
        await store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem
        {
            Id = "task_removed_space", Title = "Added here", Notes = "Keep these notes", SpaceId = "space_test", ProjectId = "project_test",
        }, Instance, Device);
        await PatchAsync(store, "task_second", "notes", "Waiting behind it");
        handler.ConflictEntity = "task_removed_space"; handler.ConflictOperation = "task.createRich"; handler.ConflictCode = "parent_not_found";
        handler.ConflictUnless = "space_destination";
        handler.CurrentCheckpoint = 2;
        var space = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.Space(version: 2))!;
        space["deletedAt"] = "2026-10-14T00:00:00.000Z";
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, spaces: [space]);

        // One sync: the refusal waits for the download that shows the removal, then the task is sent again.
        var result = await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Null(result.BlockedCode);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        var task = (await store.GetTaskAsync("task_removed_space"))!;
        Assert.Equal(("space_destination", (string?)null, "Keep these notes"), (task.SpaceId, task.ProjectId, task.Notes));
        Assert.Contains(handler.Envelopes, json => json.Contains("Waiting behind it"));
    }

    [Fact]
    public async Task A_new_task_refused_while_its_project_is_still_in_the_cloud_is_left_alone()
    {
        var (store, handler) = await ConflictStoreAsync();
        await store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem
        {
            Id = "task_kept_project", Title = "Added here", SpaceId = "space_test", ProjectId = "project_test",
        }, Instance, Device);
        handler.ConflictEntity = "task_kept_project"; handler.ConflictOperation = "task.createRich"; handler.ConflictCode = "parent_not_found";

        var result = await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Equal("parent_not_found", result.BlockedCode);
        Assert.Equal("project_test", (await store.GetTaskAsync("task_kept_project"))!.ProjectId);
    }
}
