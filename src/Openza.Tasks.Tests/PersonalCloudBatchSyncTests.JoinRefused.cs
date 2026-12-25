using System.Text.Json;
using System.Text.Json.Nodes;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

/// <summary>
/// Another computer brought the same connected-app item into Personal Cloud first, so the copy here was refused as a
/// source conflict. The copy here is joined to the cloud copy when nothing in either would be lost.
/// </summary>
public sealed partial class PersonalCloudBatchSyncTests
{
    private static readonly K0SafeSourceDescriptor JoinSource = new()
    {
        IntegrationKind = IntegrationIds.Todoist, ExternalIdHash = new string('a', 64), Title = "Call the bank",
        RefreshedAt = "2026-10-14T00:00:00.000Z",
    };

    [Fact]
    public async Task A_refused_copy_of_a_task_already_in_the_cloud_joins_it_and_adds_what_was_set_only_here()
    {
        var (store, handler) = await ConflictStoreAsync();
        var cloud = await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: "Ask about the fee", notesInCloud: null);

        var result = await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Null(result.BlockedCode);
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Null(await store.GetTaskAsync("task_refused_copy"));
        var joined = (await store.GetTaskAsync("task_cloud_copy"))!;
        Assert.Equal("Ask about the fee", joined.Notes);
        Assert.Equal(DateTimeOffset.Parse("2027-07-01T09:30:00Z"), joined.ReminderAt);
        var patch = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Equal(("task.patch", "task_cloud_copy"), (patch.Operation, patch.EntityId));
        using var sent = JsonDocument.Parse(patch.CanonicalJson);
        Assert.Equal(cloud["entityVersion"]!.GetValue<long>(), sent.RootElement.GetProperty("baseEntityVersion").GetInt64());
        Assert.Equal("Ask about the fee", sent.RootElement.GetProperty("payload").GetProperty("fields").GetProperty("notes").GetString());
        Assert.Single(sent.RootElement.GetProperty("payload").GetProperty("fields").EnumerateObject());
        var reopened = new SqliteTaskStore(store.DatabasePath);
        await reopened.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        var staged = await reopened.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        Assert.DoesNotContain(staged, entry => entry.EntityId == "task_refused_copy");
        Assert.Single(staged, entry => entry.EntityId == "task_cloud_copy");
    }

    [Fact]
    public async Task A_refused_copy_that_says_the_same_as_the_cloud_copy_just_gives_way()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: "Same notes", notesInCloud: "Same notes");

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Null(await store.GetTaskAsync("task_refused_copy"));
        Assert.Equal("Same notes", (await store.GetTaskAsync("task_cloud_copy"))!.Notes);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_detail_set_differently_in_both_copies_waits_for_the_person_and_either_choice_joins(bool keepDesktop)
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: "Written here", notesInCloud: "Written on the other computer");

        await (await CreateClientAsync(store, handler)).SyncAsync();

        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Equal(("task_refused_copy", "Call the bank"), (card.TaskId, card.Title));
        Assert.True(card.CanKeepDesktop);
        var field = Assert.Single(card.Fields);
        Assert.Equal(("notes", "Written here", "Written on the other computer"), (field.Name, field.DesktopValue, field.CloudValue));
        Assert.StartsWith("Another computer added this task to Personal Cloud first", card.ResolutionNotice);
        Assert.Equal("Written here", (await store.GetTaskAsync("task_refused_copy"))!.Notes);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));

        await store.ResolvePersonalCloudTaskConflictAsync(Instance, card.TaskId, keepDesktop, expectedRevision: card.RevisionToken);

        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Null(await store.GetTaskAsync("task_refused_copy"));
        Assert.Equal(keepDesktop ? "Written here" : "Written on the other computer", (await store.GetTaskAsync("task_cloud_copy"))!.Notes);
        var pending = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        if (keepDesktop) Assert.Equal("task_cloud_copy", Assert.Single(pending).EntityId);
        else Assert.Empty(pending);
    }

    [Fact]
    public async Task A_value_cleared_here_after_adding_is_asked_about_not_dropped()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: "Old notes", notesInCloud: "Old notes", clearNotesHere: true);

        await (await CreateClientAsync(store, handler)).SyncAsync();

        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Equal("notes", Assert.Single(card.Fields).Name);
        Assert.NotNull(await store.GetTaskAsync("task_refused_copy"));
    }

    [Fact]
    public async Task A_refused_copy_with_a_label_the_cloud_copy_lacks_is_not_joined()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: null, notesInCloud: null, labelHere: true);

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.NotNull(await store.GetTaskAsync("task_refused_copy"));
    }

    [Fact]
    public async Task A_new_task_whose_Space_is_gone_from_the_cloud_no_longer_holds_back_other_uploads()
    {
        var (store, handler) = await ConflictStoreAsync();
        await store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "task_space_gone", Title = "In a removed Space", SpaceId = "space_test" }, Instance, Device);
        await PatchAsync(store, "task_second", "notes", "Waiting behind it");
        handler.ConflictEntity = "task_space_gone";
        handler.ConflictOperation = "task.createRich";
        handler.ConflictCode = "parent_not_found";

        var result = await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Null(result.BlockedCode);
        Assert.Equal(1, result.PushedMutations);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Equal(("task_space_gone", "In a removed Space"), (card.TaskId, card.Title));
        Assert.Equal("In a removed Space", (await store.GetTaskAsync("task_space_gone"))!.Title);
    }

    /// <summary>Adds a Todoist task here that Personal Cloud refuses, and the other computer's copy of it in the next download.</summary>
    private static async Task<JsonObject> RefusedCopyAndCloudCopyAsync(SqliteTaskStore store, Handler handler,
        string? notesHere, string? notesInCloud, bool clearNotesHere = false, bool labelHere = false)
    {
        var task = new TaskItem
        {
            Id = "task_refused_copy", Title = JoinSource.Title, SpaceId = "space_test", Notes = notesHere,
            SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "synthetic-join", SourceProviderTaskId = "synthetic-join",
            ReminderAt = DateTimeOffset.Parse("2027-07-01T09:30:00Z"),
            Labels = labelHere ? [new LabelItem { Id = "label_only_here", Name = "Only here" }] : [],
        };
        await store.CreateRichTaskWithPersonalCloudIntentAsync(task, Instance, Device, JoinSource);
        var created = JsonNode.Parse(Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).CanonicalJson)!["payload"]!["task"]!.AsObject();
        if (clearNotesHere) await PatchAsync(store, task.Id, "notes", null);

        var cloud = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.TaskRecord("task_cloud_copy", 4))!.AsObject();
        foreach (var name in new[] { "title", "spaceId", "projectId", "workflowStatus", "priority", "plannedOn", "plannedAt", "deadlineOn",
            "deadlineAt", "scheduledStart", "scheduledEnd", "durationMinutes", "recurrenceRule" })
            cloud[name] = created[name]?.DeepClone();
        cloud["notes"] = notesInCloud; cloud["labels"] = new JsonArray(); cloud["sourceOwnerDeviceId"] = "device_other_computer";
        cloud["source"] = JsonNode.Parse(PersonalCloudK0Codec.Serialize(JoinSource));
        handler.ConflictEntity = task.Id;
        handler.ConflictCode = "source_identity_conflict";
        handler.CurrentCheckpoint = 2;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, tasks: [cloud]);
        return cloud;
    }
}
