using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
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
        var cloud = await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: null, notesInCloud: null, editNotesHere: "Ask about the fee");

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
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: "Old notes", notesInCloud: "Old notes", editNotesHere: "");

        await (await CreateClientAsync(store, handler)).SyncAsync();

        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Equal("notes", Assert.Single(card.Fields).Name);
        Assert.NotNull(await store.GetTaskAsync("task_refused_copy"));
    }

    [Fact]
    public async Task A_label_only_the_copy_here_has_is_added_to_the_cloud_copy()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: null, notesInCloud: null, addLabelHere: true);

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Null(await store.GetTaskAsync("task_refused_copy"));
        Assert.Contains((await store.GetTaskAsync("task_cloud_copy"))!.Labels, label => label.Name == "Added later");
        var pending = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        var add = Assert.Single(pending, entry => entry.Operation == "task.addLabel");
        Assert.Equal("task_cloud_copy", add.EntityId);
        using var sent = JsonDocument.Parse(add.CanonicalJson);
        Assert.Equal(4, sent.RootElement.GetProperty("baseEntityVersion").GetInt64());
    }

    [Fact]
    public async Task A_label_the_copy_here_had_from_the_start_is_not_put_back_on_the_cloud_copy()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: null, notesInCloud: null, labelHere: true);

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.NotNull(await store.GetTaskAsync("task_refused_copy"));
    }

    [Fact]
    public async Task A_copy_finished_only_by_a_refresh_here_is_not_joined_to_an_open_cloud_copy()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: "Same", notesInCloud: "Same");
        var here = (await store.GetTaskAsync("task_refused_copy"))!;
        await store.UpsertTaskAsync(here with { CompletionState = TaskCompletionState.Completed, CompletedAt = DateTimeOffset.UtcNow });

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.True((await store.GetTaskAsync("task_refused_copy"))!.IsCompleted);
    }

    [Fact]
    public async Task A_cloud_copy_changed_after_it_was_finished_here_is_not_finished_again()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: "Same", notesInCloud: "Same", completeHere: true,
            changeCloud: cloud => cloud["updatedAt"] = "2026-10-15T11:00:00.000Z");

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.False((await store.GetTaskAsync("task_cloud_copy"))!.IsCompleted);
    }

    [Fact]
    public async Task A_label_the_cloud_copy_has_under_its_own_id_is_matched_by_name()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: null, notesInCloud: null, labelHere: true,
            changeCloud: cloud => cloud["labels"] = new JsonArray(new JsonObject { ["id"] = "label_cloud_same", ["name"] = "only here" }));

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.DoesNotContain(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.Operation == "task.addLabel");
    }

    [Fact]
    public async Task A_label_taken_off_here_but_still_on_the_cloud_copy_keeps_the_conflict()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: null, notesInCloud: null, labelHere: true, removeLabelHere: true,
            changeCloud: cloud => cloud["labels"] = new JsonArray(new JsonObject { ["id"] = "label_cloud_same", ["name"] = "Only here" }));

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.NotNull(await store.GetTaskAsync("task_refused_copy"));
    }

    [Fact]
    public async Task A_label_taken_off_here_is_not_a_reason_to_wait_when_the_cloud_copy_has_only_another_label()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: null, notesInCloud: null, labelHere: true, removeLabelHere: true,
            changeCloud: cloud => cloud["labels"] = new JsonArray(new JsonObject { ["id"] = "label_cloud_other", ["name"] = "Something else" }));

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Null(await store.GetTaskAsync("task_refused_copy"));
    }

    [Fact]
    public async Task A_copy_a_refresh_finished_again_after_it_was_finished_here_is_left_for_the_person()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: "Same", notesInCloud: "Same", completeHere: true);
        // The connected app reopened it and finished it again later; the finish parked here is not the one that stands.
        var here = (await store.GetTaskAsync("task_refused_copy"))!;
        await store.UpsertTaskAsync(here with { CompletedAt = DateTimeOffset.Parse("2026-10-16T08:00:00Z") });

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.False((await store.GetTaskAsync("task_cloud_copy"))!.IsCompleted);
    }

    [Fact]
    public async Task A_copy_finished_here_after_adding_finishes_the_cloud_copy_when_they_join()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: "Same", notesInCloud: "Same", completeHere: true);

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Null(await store.GetTaskAsync("task_refused_copy"));
        Assert.True((await store.GetTaskAsync("task_cloud_copy"))!.IsCompleted);
        var complete = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device), entry => entry.Operation == "task.complete");
        Assert.Equal("task_cloud_copy", complete.EntityId);
        PersonalCloudCompletionCodec.ParseMutation(complete.CanonicalJson, Instance);
    }

    [Fact]
    public async Task A_copy_still_open_here_gives_way_to_a_cloud_copy_finished_elsewhere()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: "Same", notesInCloud: "Same",
            changeCloud: cloud => { cloud["completionState"] = "completed"; cloud["completedAt"] = "2026-10-14T00:00:00.000Z"; });

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.True((await store.GetTaskAsync("task_cloud_copy"))!.IsCompleted);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
    }

    [Theory]
    // The app showed the task open after the cloud copy was finished, as a repeating task does on its next date.
    [InlineData(1, true)]
    // The app was last read before the finish.
    [InlineData(-1, false)]
    // The app has not been read for this task.
    [InlineData(null, false)]
    public async Task A_cloud_copy_the_app_shows_open_since_it_was_finished_is_reopened_when_they_join(int? readDaysAfter, bool reopens)
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: "Same", notesInCloud: "Same", changeCloud: FinishedInCloud);
        if (readDaysAfter is { } days)
            await ConnectedAppSaysAsync(store, "task_refused_copy", "2027-01-01", seenAt: FinishedAt.AddDays(days));

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Null(await store.GetTaskAsync("task_refused_copy"));
        await AssertJoinedCompletionAsync(store, reopens);
    }

    [Theory]
    // The finish still waits to reach the app.
    [InlineData("pending_desktop", 0, false)]
    // The finish reached the app, which has shown the task open since.
    [InlineData("confirmed", 1, true)]
    // The finish reached the app only after the app was last read.
    [InlineData("confirmed", 48, false)]
    // The finish was dismissed, so it stays finished in Openza.
    [InlineData("cancelled", 1, false)]
    public async Task A_finish_sent_to_the_app_is_undone_by_a_join_only_when_the_app_was_read_after_it_arrived(string commandState,
        int changedHoursAfter, bool reopens)
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: "Written here", notesInCloud: "Written there", changeCloud: FinishedInCloud);
        await ConnectedAppSaysAsync(store, "task_refused_copy", "2027-01-01", seenAt: FinishedAt.AddDays(1));
        await (await CreateClientAsync(store, handler)).SyncAsync();
        await ProviderCommandAsync(store, "task_cloud_copy", "complete", commandState, FinishedAt.AddHours(changedHoursAfter));
        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));

        await store.ResolvePersonalCloudTaskConflictAsync(Instance, card.TaskId, keepDesktop: false, expectedRevision: card.RevisionToken);

        await AssertJoinedCompletionAsync(store, reopens);
    }

    private static readonly DateTimeOffset FinishedAt = DateTimeOffset.Parse("2026-10-14T00:00:00Z");

    private static void FinishedInCloud(JsonObject cloud)
    {
        cloud["completionState"] = "completed";
        cloud["completedAt"] = "2026-10-14T00:00:00.000Z";
    }

    private static async Task AssertJoinedCompletionAsync(SqliteTaskStore store, bool reopened)
    {
        Assert.Equal(!reopened, (await store.GetTaskAsync("task_cloud_copy"))!.IsCompleted);
        var pending = await store.GetPendingPersonalCloudOutboxAsync(Instance, Device);
        if (!reopened)
        {
            Assert.Empty(pending);
            return;
        }
        var reopen = Assert.Single(pending);
        Assert.Equal(("task.reopen", "task_cloud_copy"), (reopen.Operation, reopen.EntityId));
        Assert.Equal(4, PersonalCloudReopenCodec.ParseMutation(reopen.CanonicalJson, Instance).BaseEntityVersion);
    }

    private static async Task ProviderCommandAsync(SqliteTaskStore store, string taskId, string command, string state, DateTimeOffset changedAt)
    {
        await using var connection = new SqliteConnection($"Data Source={store.DatabasePath};Foreign Keys=False");
        await connection.OpenAsync();
        var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO personal_cloud_provider_commands(instance_id,task_id,requested_seq,command,state) VALUES(@i,@t,1,@c,@s);"
            + "INSERT INTO personal_cloud_workspace_records(instance_id,kind,entity_id,entity_version,canonical_json) VALUES(@i,'commandTime',@t,0,@j)";
        insert.Parameters.AddWithValue("@j", PersonalCloudK0Codec.Serialize(new { requestedSeq = 1, state, at = PersonalCloudK0Mapper.FormatTimestamp(changedAt) }));
        insert.Parameters.AddWithValue("@i", Instance);
        insert.Parameters.AddWithValue("@t", taskId);
        insert.Parameters.AddWithValue("@c", command);
        insert.Parameters.AddWithValue("@s", state);
        Assert.Equal(2, await insert.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task A_date_the_other_computer_cleared_is_asked_about_not_put_back()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: null, notesInCloud: null, plannedOnHere: "2027-05-01",
            changeCloud: cloud => cloud["plannedOn"] = null);

        await (await CreateClientAsync(store, handler)).SyncAsync();

        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Contains(card.Fields, field => field.Name == "plannedOn");
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
    }

    [Fact]
    public async Task A_link_on_both_copies_is_kept_once_when_they_join()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: "Same", notesInCloud: "Same");
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, handler.ChangePageJson!);
        foreach (var (id, taskId) in new[] { ("link_here", "task_refused_copy"), ("link_cloud", "task_cloud_copy") })
            await store.UpsertTaskExternalLinkAsync(new TaskExternalLinkInfo
            {
                Id = id, TaskId = taskId, IntegrationId = IntegrationIds.GitHub, ExternalId = "openza/example#1",
                DisplayName = "Example issue", Url = "https://github.invalid/openza/example/issues/1",
            });

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Null(await store.GetTaskAsync("task_refused_copy"));
        Assert.Single(await store.GetTaskExternalLinksAsync("task_cloud_copy"));
    }

    [Fact]
    public async Task Different_reminders_on_the_two_copies_are_not_joined()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: "Same", notesInCloud: "Same");
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, handler.ChangePageJson!);
        var cloudCopy = (await store.GetTaskAsync("task_cloud_copy"))!;
        await store.UpsertTaskAsync(cloudCopy with { ReminderAt = DateTimeOffset.Parse("2027-07-02T08:00:00Z") });

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.NotNull(await store.GetTaskAsync("task_refused_copy"));
    }

    [Fact]
    public async Task A_choice_made_on_a_card_the_cloud_copy_has_since_changed_is_refused()
    {
        var (store, handler) = await ConflictStoreAsync();
        var cloud = await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: null, notesInCloud: "Written on the other computer", editNotesHere: "Written here");
        await (await CreateClientAsync(store, handler)).SyncAsync();
        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        var changed = cloud.DeepClone().AsObject();
        changed["deadlineOn"] = "2027-09-01"; changed["deadlineAt"] = null; changed["entityVersion"] = 5;
        await store.ApplyPersonalCloudChangePageAsync(Instance, Device, PersonalCloudWorkspaceTests.Page(3, tasks: [changed]));

        var refused = await Assert.ThrowsAsync<PersonalCloudK0ContractException>(() =>
            store.ResolvePersonalCloudTaskConflictAsync(Instance, card.TaskId, keepDesktop: true, expectedRevision: card.RevisionToken));
        Assert.Equal("conflict_changed", refused.Code);
    }

    [Fact]
    public async Task A_Todoist_write_still_waiting_for_the_copy_here_keeps_it_until_sent()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: "Same", notesInCloud: "Same");
        await store.QueueTaskDateUpdateAsync(new PendingTaskDateUpdate
        {
            Id = "pending_join_date", TaskId = "task_refused_copy", Provider = IntegrationIds.Todoist,
            ProviderTaskId = "synthetic-join", PlannedOn = new DateOnly(2027, 3, 5),
        });

        await (await CreateClientAsync(store, handler)).SyncAsync();

        Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Single(await store.GetPendingTaskDateUpdatesAsync(IntegrationIds.Todoist));
    }

    [Fact]
    public async Task A_note_the_other_computer_changed_after_its_copy_arrived_is_asked_about_not_overwritten()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: null, notesInCloud: null, editNotesHere: "Written here");
        AppendCloudCopyEdit(handler, 5, new JsonObject { ["notes"] = "Written on the other computer" });

        await (await CreateClientAsync(store, handler)).SyncAsync();

        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        var field = Assert.Single(card.Fields);
        Assert.Equal(("notes", "Written here", "Written on the other computer"), (field.Name, field.DesktopValue, field.CloudValue));
        Assert.Equal("Written on the other computer", (await store.GetTaskAsync("task_cloud_copy"))!.Notes);
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));

        await store.ResolvePersonalCloudTaskConflictAsync(Instance, card.TaskId, keepDesktop: true, expectedRevision: card.RevisionToken);

        var patch = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        using var sent = JsonDocument.Parse(patch.CanonicalJson);
        Assert.Equal(5, sent.RootElement.GetProperty("baseEntityVersion").GetInt64());
        Assert.Equal("Written here", (await store.GetTaskAsync("task_cloud_copy"))!.Notes);
    }

    [Fact]
    public async Task A_join_after_another_edit_of_the_cloud_copy_keeps_that_edit_and_builds_on_its_version()
    {
        var (store, handler) = await ConflictStoreAsync();
        await RefusedCopyAndCloudCopyAsync(store, handler, notesHere: null, notesInCloud: null, editNotesHere: "Ask about the fee");
        AppendCloudCopyEdit(handler, 5, new JsonObject { ["deadlineOn"] = "2027-02-01" });

        await (await CreateClientAsync(store, handler)).SyncAsync();

        // The deadline only the other computer has is asked about, as for any copy that has a detail this one lacks.
        var card = Assert.Single(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Equal(("deadlineOn", "2027-02-01"), (Assert.Single(card.Fields).Name, Assert.Single(card.Fields).CloudValue));

        await store.ResolvePersonalCloudTaskConflictAsync(Instance, card.TaskId, keepDesktop: false, expectedRevision: card.RevisionToken);

        var joined = (await store.GetTaskAsync("task_cloud_copy"))!;
        Assert.Equal(("Ask about the fee", new DateOnly(2027, 2, 1)), (joined.Notes, joined.DeadlineOn));
        var patch = Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        using var sent = JsonDocument.Parse(patch.CanonicalJson);
        Assert.Equal(5, sent.RootElement.GetProperty("baseEntityVersion").GetInt64());
        Assert.Equal("Ask about the fee", sent.RootElement.GetProperty("payload").GetProperty("fields").GetProperty("notes").GetString());
        Assert.Single(sent.RootElement.GetProperty("payload").GetProperty("fields").EnumerateObject());
    }

    /// <summary>An edit of the cloud copy made after it arrived, in the older one-field form, as the next change.</summary>
    private static void AppendCloudCopyEdit(Handler handler, long version, JsonObject fields)
    {
        var page = JsonNode.Parse(handler.ChangePageJson!)!.AsObject();
        fields["id"] = "task_cloud_copy";
        page["changes"]!.AsArray().Add(new JsonObject
        {
            ["protocolVersion"] = 1, ["product"] = "tasks", ["changeSeq"] = 3, ["mutationId"] = "mutation_cloud_copy_edit",
            ["operation"] = "task.updatedOpenzaFields", ["entityKind"] = "task", ["entityId"] = "task_cloud_copy",
            ["entityVersion"] = version, ["payload"] = new JsonObject { ["task"] = fields },
            ["serverAcceptedAt"] = "2026-10-15T00:00:03.000Z",
        });
        page["nextCheckpoint"] = 3;
        handler.CurrentCheckpoint = 3;
        handler.ChangePageJson = page.ToJsonString();
    }

    /// <summary>Adds a Todoist task here that Personal Cloud refuses, and the other computer's copy of it in the next download.</summary>
    private static async Task<JsonObject> RefusedCopyAndCloudCopyAsync(SqliteTaskStore store, Handler handler,
        string? notesHere, string? notesInCloud, string? editNotesHere = null, bool labelHere = false,
        Action<JsonObject>? changeCloud = null, string? plannedOnHere = null, bool removeLabelHere = false, bool completeHere = false, bool addLabelHere = false)
    {
        var task = new TaskItem
        {
            Id = "task_refused_copy", Title = JoinSource.Title, SpaceId = "space_test", Notes = notesHere,
            PlannedOn = plannedOnHere is null ? null : DateOnly.Parse(plannedOnHere),
            SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "synthetic-join", SourceProviderTaskId = "synthetic-join",
            ReminderAt = DateTimeOffset.Parse("2027-07-01T09:30:00Z"),
            Labels = labelHere ? [new LabelItem { Id = "label_only_here", Name = "Only here" }] : [],
        };
        await store.CreateRichTaskWithPersonalCloudIntentAsync(task, Instance, Device, JoinSource with { PlannedOn = plannedOnHere });
        var created = JsonNode.Parse(Assert.Single(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device)).CanonicalJson)!["payload"]!["task"]!.AsObject();
        if (addLabelHere)
            await store.MutateTaskRelationshipWithPersonalCloudIntentAsync(task.Id, "task.addLabel", "label_added_later", "Added later", 2, Instance, Device);
        if (removeLabelHere)
            await store.MutateTaskRelationshipWithPersonalCloudIntentAsync(task.Id, "task.removeLabel", "label_only_here", null, 2, Instance, Device);
        if (completeHere)
            await store.CompleteTaskWithPersonalCloudIntentAsync(task.Id, DateTimeOffset.Parse("2026-10-15T10:00:00Z"), 2, Instance, Device);
        if (editNotesHere is not null) await PatchAsync(store, task.Id, "notes", editNotesHere.Length == 0 ? null : editNotesHere);

        var cloud = JsonSerializer.SerializeToNode(PersonalCloudWorkspaceTests.TaskRecord("task_cloud_copy", 4))!.AsObject();
        foreach (var name in new[] { "title", "spaceId", "projectId", "workflowStatus", "priority", "plannedOn", "plannedAt", "deadlineOn",
            "deadlineAt", "scheduledStart", "scheduledEnd", "durationMinutes", "recurrenceRule" })
            cloud[name] = created[name]?.DeepClone();
        cloud["notes"] = notesInCloud; cloud["labels"] = new JsonArray(); cloud["sourceOwnerDeviceId"] = "device_other_computer";
        cloud["source"] = JsonNode.Parse(PersonalCloudK0Codec.Serialize(JoinSource with { PlannedOn = plannedOnHere }));
        changeCloud?.Invoke(cloud);
        handler.ConflictEntity = task.Id;
        handler.ConflictCode = "source_identity_conflict";
        handler.CurrentCheckpoint = 2;
        handler.ChangePageJson = PersonalCloudWorkspaceTests.Page(2, tasks: [cloud]);
        return cloud;
    }
}
