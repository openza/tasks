using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Tests;

/// <summary>
/// Personal Cloud keeps notes of up to 4,096 bytes. A task with a longer note waits on this computer, the Sync page names
/// it, and everything else still syncs. Once the note is shortened, the task is sent.
/// </summary>
public sealed partial class PersonalCloudBatchSyncTests
{
    private static readonly string TooLongNote = new('n', SqliteTaskStore.PersonalCloudNoteLimitBytes + 1);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_task_with_a_too_long_note_waits_here_and_the_rest_still_uploads(bool batch)
    {
        var (store, client, handler) = await CreateWithLongNoteTaskAsync(batch);

        for (var pass = 0; pass < 2; pass++)
            Assert.Null((await client.SyncAsync()).BlockedCode);

        Assert.Contains(handler.Envelopes, json => json.Contains("short_after_long"));
        Assert.DoesNotContain(handler.Envelopes, json => json.Contains("long_note_task"));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
        Assert.Empty(await store.GetPersonalCloudPersistedFailuresAsync(Instance, Device));
        Assert.Equal(["Synthetic long note"], await store.GetTasksHeldForLongNotesAsync(Instance));
        Assert.Equal(TooLongNote, (await store.GetTaskAsync("long_note_task"))!.Notes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_shortened_note_lets_a_task_never_sent_upload(bool batch)
    {
        var (store, client, handler) = await CreateWithLongNoteTaskAsync(batch);
        Assert.Null((await client.SyncAsync()).BlockedCode);
        var task = (await store.GetTaskAsync("long_note_task"))!;

        await store.PatchTaskWithPersonalCloudIntentAsync(task.Id, new Dictionary<string, object?> { ["notes"] = "Short now" },
            task.Revision, Instance, Device);
        Assert.Null((await client.SyncAsync()).BlockedCode);

        var create = Assert.Single(handler.Envelopes, json => json.Contains("long_note_task") && json.Contains("task.createRich"));
        Assert.Contains("Short now", create);
        Assert.Empty(await store.GetTasksHeldForLongNotesAsync(Instance));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_too_long_note_typed_on_a_synced_task_waits_and_goes_up_once_shortened(bool batch)
    {
        var (store, client, handler) = await CreateAsync(0);
        await UseWorkspaceAsync(store, handler, batch);
        await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "synced_task", Title = "Synced", SpaceId = SpaceIds.Default }, Instance, Device);
        Assert.Null((await client.SyncAsync()).BlockedCode);
        var task = (await store.GetTaskAsync("synced_task"))!;
        await store.PatchTaskWithPersonalCloudIntentAsync(task.Id, new Dictionary<string, object?> { ["notes"] = TooLongNote }, task.Revision, Instance, Device);
        await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "other_task", Title = "Other", SpaceId = SpaceIds.Default }, Instance, Device);
        handler.Envelopes.Clear();

        Assert.Null((await client.SyncAsync()).BlockedCode);

        Assert.Contains(handler.Envelopes, json => json.Contains("other_task"));
        Assert.DoesNotContain(handler.Envelopes, json => json.Contains(TooLongNote));
        Assert.Equal(["Synced"], await store.GetTasksHeldForLongNotesAsync(Instance));
        Assert.Equal(TooLongNote, (await store.GetTaskAsync("synced_task"))!.Notes);

        task = (await store.GetTaskAsync("synced_task"))!;
        await store.PatchTaskWithPersonalCloudIntentAsync(task.Id, new Dictionary<string, object?> { ["notes"] = "Short now" }, task.Revision, Instance, Device);
        Assert.Null((await client.SyncAsync()).BlockedCode);

        Assert.Contains(handler.Envelopes, json => json.Contains("synced_task") && json.Contains("Short now"));
        Assert.Empty(await store.GetTasksHeldForLongNotesAsync(Instance));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }

    [Theory]
    [InlineData(true, "Short now")]
    [InlineData(false, "Short now")]
    [InlineData(true, null)]
    [InlineData(false, null)]
    public async Task A_long_note_shortened_in_one_field_edits_sends_the_note_once_or_not_at_all(bool batch, string? shortened)
    {
        // The cloud refuses a one-field note edit that says what the task already says, so the held edits must not send
        // the shortened note twice, nor a note the cloud copy already has (here: no note, as before the long one).
        var (store, client, handler) = await CreateAsync(0);
        await UseWorkspaceAsync(store, handler, batch);
        await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "synced_task", Title = "Synced", SpaceId = SpaceIds.Default }, Instance, Device);
        Assert.Null((await client.SyncAsync()).BlockedCode);
        await store.UpdateTaskNotesWithPersonalCloudIntentAsync("synced_task", TooLongNote, 1, Instance, Device);
        Assert.Null((await client.SyncAsync()).BlockedCode);
        Assert.Equal(["Synced"], await store.GetTasksHeldForLongNotesAsync(Instance));
        await store.UpdateTaskNotesWithPersonalCloudIntentAsync("synced_task", shortened, 2, Instance, Device);
        await store.UpdateTaskPriorityWithPersonalCloudIntentAsync("synced_task", 1, 3, Instance, Device);
        handler.Envelopes.Clear();

        Assert.Null((await client.SyncAsync()).BlockedCode);

        var notes = handler.Envelopes.Where(json => json.Contains("synced_task") && json.Contains("\"notes\"")).ToList();
        if (shortened is null) Assert.Empty(notes);
        else Assert.Contains("Short now", Assert.Single(notes));
        var priority = Assert.Single(handler.Envelopes, json => json.Contains("synced_task") && json.Contains("\"priority\""));
        Assert.Contains(shortened is null ? "\"baseEntityVersion\":1" : "\"baseEntityVersion\":2", priority);
        Assert.Empty(await store.GetTasksHeldForLongNotesAsync(Instance));
        Assert.Empty(await store.GetPendingPersonalCloudOutboxAsync(Instance, Device));
        Assert.Empty(await store.GetPersonalCloudTaskConflictsAsync(Instance));
    }

    [Fact]
    public void Long_note_notice_names_the_tasks_in_plain_words()
    {
        Assert.Null(SqliteTaskStore.DescribeHeldForLongNotes([]));
        Assert.Equal("\"Plan the trip\" has a note too long to sync. Shorten it to about 4,000 characters, and it syncs again.",
            SqliteTaskStore.DescribeHeldForLongNotes(["Plan the trip"]));
        Assert.Equal("\"A\" and \"B\" have notes too long to sync. Shorten them to about 4,000 characters, and they sync again.",
            SqliteTaskStore.DescribeHeldForLongNotes(["A", "B"]));
        Assert.Equal("\"A\" and 2 other tasks have notes too long to sync. Shorten them to about 4,000 characters, and they sync again.",
            SqliteTaskStore.DescribeHeldForLongNotes(["A", "B", "C"]));
    }

    private async Task<(SqliteTaskStore Store, Openza.Tasks.Core.PersonalCloud.PersonalCloudSyncClient Client, Handler Handler)> CreateWithLongNoteTaskAsync(bool batch)
    {
        var (store, client, handler) = await CreateAsync(0);
        await UseWorkspaceAsync(store, handler, batch);
        await store.UpsertTaskAsync(new TaskItem { Id = "long_note_task", Title = "Synthetic long note", SpaceId = SpaceIds.Default, Notes = TooLongNote });
        await store.StageUnpublishedTasksForPersonalCloudAsync(Instance, Device);
        await store.CreateTaskWithPersonalCloudIntentAsync(new TaskItem { Id = "short_after_long", Title = "Synthetic", SpaceId = SpaceIds.Default }, Instance, Device);
        return (store, client, handler);
    }
}
