using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

// Explicitly opt in against the disposable local acceptance fixture only.
public sealed class PersonalCloudSharedWorkerAcceptanceTests
{
    [SharedWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Shared_task_round_trip_preserves_edits_moves_completion_and_deletion_across_restart()
    {
        var origin = new Uri(Environment.GetEnvironmentVariable("OPENZA_SHARED_ACCEPTANCE_ORIGIN")!);
        Assert.True(origin.IsLoopback && origin.Scheme == "http");
        using var web = new HttpClient { BaseAddress = origin };
        var fixture = await web.GetFromJsonAsync<JsonElement>("/__synthetic-fixture");
        Assert.Equal("openza-shared-parity", fixture.GetProperty("fixture").GetString());
        web.DefaultRequestHeaders.Add("Origin", "https://personal-cloud.local");
        web.DefaultRequestHeaders.Add("x-openza-csrf", "synthetic-csrf");
        using var http = new HttpClient { BaseAddress = origin };
        var credentials = new InMemoryCredentialStore();
        var identity = new PersonalCloudDeviceIdentityClient(http, credentials);
        using var pairing = await web.PostAsJsonAsync("/auth/pairing-grants", new { });
        pairing.EnsureSuccessStatusCode();
        var grant = await pairing.Content.ReadFromJsonAsync<JsonElement>();
        var paired = await identity.PairAsync(origin, grant.GetProperty("grant").GetString()!, "Synthetic shared acceptance", false);
        var profile = new PersonalCloudConnectionProfile
        {
            ServiceOrigin = origin, InstanceId = paired.InstanceId, DeviceId = paired.DeviceId,
            ArtifactVersion = "synthetic-test", ConnectedAt = DateTimeOffset.UtcNow,
        };
        var directory = Path.Combine(Path.GetTempPath(), "openza-shared-acceptance", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "replica.db");
            var store = new SqliteTaskStore(path); await store.InitializeAsync();
            var sync = new PersonalCloudSyncClient(http, identity, store, profile);
            async Task DrainAsync()
            {
                for (var pass = 0; pass < 20; pass++)
                {
                    Assert.Null((await sync.SyncAsync()).BlockedCode);
                    if ((await store.GetPendingPersonalCloudOutboxAsync(profile.InstanceId, profile.DeviceId)).Count == 0) return;
                }
                Assert.Fail("Disposable shared outbox did not drain.");
            }
            await DrainAsync();
            var target = new SpaceItem { Id = $"space_{Guid.NewGuid():N}", Name = "Shared destination" };
            await store.UpsertSpaceWithPersonalCloudIntentAsync(target, profile.InstanceId, profile.DeviceId);
            await DrainAsync();
            var task = new TaskItem
            {
                Id = $"task_{Guid.NewGuid():N}", SpaceId = SpaceIds.Default,
                Title = "Desktop shared round trip ✓", Notes = "Desktop notes", Priority = 1,
                PlannedOn = new DateOnly(2026, 10, 19), DeadlineOn = new DateOnly(2026, 10, 20),
            };
            await store.CreateRichTaskWithPersonalCloudIntentAsync(task, profile.InstanceId, profile.DeviceId);
            await DrainAsync();
            var actor = $"web_{Guid.NewGuid():N}"; long sequence = 0;
            async Task<JsonElement> ReadTaskAsync()
            {
                var payload = await web.GetFromJsonAsync<JsonElement>("/v1/tasks");
                return payload.GetProperty("tasks").EnumerateArray().Single(item => item.GetProperty("id").GetString() == task.Id).Clone();
            }
            async Task PostAsync(string operation, long version, object payload)
            {
                using var response = await web.PostAsJsonAsync("/v1/tasks/mutations", new
                {
                    protocolVersion = 1, product = "tasks", instanceId = profile.InstanceId,
                    deviceId = actor, deviceSequence = ++sequence, mutationId = $"mutation_{Guid.NewGuid():N}",
                    operation, entityId = task.Id, baseEntityVersion = version, payload,
                    clientCreatedAt = PersonalCloudK0Mapper.FormatTimestamp(DateTimeOffset.UtcNow),
                });
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            }
            var current = await ReadTaskAsync();
            Assert.Equal(task.Title, current.GetProperty("title").GetString());
            Assert.Equal("2026-10-20", current.GetProperty("deadlineOn").GetString());
            Assert.Equal(JsonValueKind.String, current.GetProperty("updatedAt").ValueKind);
            await PostAsync("task.patch", current.GetProperty("entityVersion").GetInt64(), new { fields = new { notes = "Web notes नमस्ते", priority = 2 } });
            await DrainAsync();
            // Reopen the actual SQLite store and the sync client using the same paired identity.
            store = new SqliteTaskStore(path); await store.InitializeAsync();
            sync = new PersonalCloudSyncClient(http, identity, store, profile);
            var pulled = (await store.GetTaskAsync(task.Id))!;
            Assert.Equal("Web notes नमस्ते", pulled.Notes); Assert.Equal(2, pulled.Priority);
            Assert.NotNull(pulled.UpdatedAt);
            await store.PatchTaskWithPersonalCloudIntentAsync(task.Id, new Dictionary<string, object?> { ["title"] = "Desktop after restart" }, pulled.Revision, profile.InstanceId, profile.DeviceId);
            await DrainAsync(); current = await ReadTaskAsync();
            Assert.Equal("Desktop after restart", current.GetProperty("title").GetString());
            await PostAsync("task.moveTree", current.GetProperty("entityVersion").GetInt64(), new { spaceId = target.Id, fields = new { } });
            await DrainAsync(); Assert.Equal(target.Id, (await store.GetTaskAsync(task.Id))!.SpaceId);
            current = await ReadTaskAsync();
            await PostAsync("task.complete", current.GetProperty("entityVersion").GetInt64(), new { completedAt = PersonalCloudK0Mapper.FormatTimestamp(DateTimeOffset.UtcNow) });
            await DrainAsync(); Assert.True((await store.GetTaskAsync(task.Id))!.IsCompleted);
            var version = (await store.GetPersonalCloudEntityVersionAsync(profile.InstanceId, task.Id))!.Value;
            await store.ReopenTaskWithPersonalCloudIntentAsync(task.Id, DateTimeOffset.UtcNow, version, profile.InstanceId, profile.DeviceId);
            await DrainAsync(); current = await ReadTaskAsync();
            Assert.Equal("open", current.GetProperty("completionState").GetString());
            await PostAsync("task.delete", current.GetProperty("entityVersion").GetInt64(), new { deletedAt = PersonalCloudK0Mapper.FormatTimestamp(DateTimeOffset.UtcNow) });
            await DrainAsync(); Assert.Null(await store.GetTaskAsync(task.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [SharedWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Restore_and_permanent_delete_agree_between_two_desktops_and_the_worker()
    {
        var origin = new Uri(Environment.GetEnvironmentVariable("OPENZA_SHARED_ACCEPTANCE_ORIGIN")!);
        Assert.True(origin.IsLoopback && origin.Scheme == "http");
        using var web = new HttpClient { BaseAddress = origin };
        var fixture = await web.GetFromJsonAsync<JsonElement>("/__synthetic-fixture");
        Assert.Equal("openza-shared-parity", fixture.GetProperty("fixture").GetString());
        web.DefaultRequestHeaders.Add("Origin", "https://personal-cloud.local");
        web.DefaultRequestHeaders.Add("x-openza-csrf", "synthetic-csrf");
        var directory = Path.Combine(Path.GetTempPath(), "openza-shared-acceptance", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var firstHttp = new HttpClient { BaseAddress = origin };
            using var secondHttp = new HttpClient { BaseAddress = origin };
            using var thirdHttp = new HttpClient { BaseAddress = origin };
            var first = await ConnectAsync(web, firstHttp, origin, Path.Combine(directory, "first.db"));
            var second = await ConnectAsync(web, secondHttp, origin, Path.Combine(directory, "second.db"));
            var parent = new TaskItem { Id = $"task_{Guid.NewGuid():N}", Title = "Synthetic parent", Notes = "Synthetic notes" };
            var child = new TaskItem { Id = $"task_{Guid.NewGuid():N}", Title = "Synthetic child", ParentId = parent.Id };
            await first.Store.CreateRichTaskWithPersonalCloudIntentAsync(parent, first.Profile.InstanceId, first.Profile.DeviceId);
            await first.SyncAsync();
            await first.Store.CreateRichTaskWithPersonalCloudIntentAsync(child, first.Profile.InstanceId, first.Profile.DeviceId);
            await first.SyncAsync();
            await second.SyncAsync();
            Assert.Equal(parent.Id, (await second.Store.GetTaskAsync(child.Id))!.ParentId);

            // Deleted on one desktop, restored as a group on the other.
            await first.Service.DeleteTaskAsync(parent.Id);
            await first.SyncAsync();
            await second.SyncAsync();
            Assert.Equal(new[] { child.Id, parent.Id }.Order(), await DeletedIdsAsync(second.Store));
            Assert.Equal(2, (await second.Service.RestoreRecentlyDeletedTaskAsync(parent.Id)).Count);
            await second.SyncAsync();
            await first.SyncAsync();
            foreach (var device in new[] { first, second })
            {
                Assert.Equal("Synthetic notes", (await device.Store.GetTaskAsync(parent.Id))!.Notes);
                Assert.Equal(parent.Id, (await device.Store.GetTaskAsync(child.Id))!.ParentId);
                Assert.Empty(await DeletedIdsAsync(device.Store));
            }

            // One desktop deletes permanently while the other has an unsent restore of the same task.
            await first.Service.DeleteTaskAsync(child.Id);
            await first.SyncAsync();
            await second.SyncAsync();
            await second.Service.RestoreRecentlyDeletedTaskAsync(child.Id);
            await first.Service.ChangeRecentlyDeletedAsync(child.Id, permanently: true);
            await first.SyncAsync();
            Assert.Null(await first.Store.GetTaskAsync(child.Id));
            await second.SyncAsync();
            Assert.NotNull(await second.Store.GetTaskAsync(child.Id));
            var conflict = Assert.Single(await second.Store.GetPersonalCloudTaskConflictsAsync(second.Profile.InstanceId));
            Assert.Equal(child.Id, conflict.TaskId);
            Assert.False(conflict.CanKeepDesktop);
            await second.Store.ResolvePersonalCloudTaskConflictAsync(second.Profile.InstanceId, child.Id, keepDesktop: false);
            await second.SyncAsync();
            Assert.Null(await second.Store.GetTaskAsync(child.Id));
            Assert.Empty(await DeletedIdsAsync(second.Store));

            // A synced bulk delete is undone as one batch, with its parents, project and labels.
            var project = await first.Service.CreateProjectAsync("space_default", "Synthetic project");
            await first.Service.CreateLabelAsync("Synthetic label");
            var batchParent = await first.Service.CreateTaskAsync(new() { Title = "Batch parent", Project = project.Id, Labels = ["Synthetic label"] });
            var batchChild = await first.Service.CreateTaskAsync(new() { Title = "Batch child", ParentId = batchParent.Id });
            var batchOther = await first.Service.CreateTaskAsync(new() { Title = "Batch other", Project = project.Id, Labels = ["Synthetic label"] });
            var batch = new[] { batchParent.Id, batchChild.Id, batchOther.Id };
            await first.SyncAsync();
            var deletion = await first.Service.DeleteTasksAsync(batch);
            Assert.All(deletion.Items, item => Assert.Null(item.Error));
            await first.SyncAsync();
            await second.SyncAsync();
            Assert.Equal(batch.Order(), await DeletedIdsAsync(second.Store));
            Assert.All(await first.Service.UndoTasksAsync(deletion.Undo), item => Assert.Null(item.Error));
            await first.SyncAsync();
            await second.SyncAsync();
            foreach (var device in new[] { first, second })
            {
                Assert.Empty(await DeletedIdsAsync(device.Store));
                Assert.Equal(batchParent.Id, (await device.Store.GetTaskAsync(batchChild.Id))!.ParentId);
                foreach (var id in new[] { batchParent.Id, batchOther.Id })
                {
                    var restored = (await device.Store.GetTaskAsync(id))!;
                    Assert.Equal(project.Id, restored.ProjectId);
                    Assert.Equal("Synthetic label", Assert.Single(restored.Labels).Name);
                }
            }

            // A task deleted on the other desktop is reported, and the rest of the batch still syncs.
            await second.Service.DeleteTaskAsync(batchOther.Id);
            await second.SyncAsync();
            await first.SyncAsync();
            var edit = await first.Service.EditTasksAsync([batchParent.Id, batchOther.Id],
                new() { TaskId = batchParent.Id, Labels = OptionalValue<IReadOnlyList<string>>.Set([]), Priority = OptionalValue<int>.Set(1) });
            Assert.Null(edit.Items[0].Error);
            Assert.Equal("Batch other", edit.Items[1].Title);
            Assert.NotNull(edit.Items[1].Error);
            await first.SyncAsync();
            await second.Service.RestoreRecentlyDeletedTaskAsync(batchOther.Id);
            await second.SyncAsync();
            await first.SyncAsync();
            foreach (var device in new[] { first, second })
            {
                Assert.Empty((await device.Store.GetTaskAsync(batchParent.Id))!.Labels);
                Assert.Single((await device.Store.GetTaskAsync(batchOther.Id))!.Labels);
            }

            // Delete and purge queued together, as task delete --permanent does.
            await second.Service.DeleteTaskSubtreeWithSummaryAsync(parent.Id, permanently: true);
            await second.SyncAsync();
            await first.SyncAsync();
            var third = await ConnectAsync(web, thirdHttp, origin, Path.Combine(directory, "third.db"));
            foreach (var device in new[] { first, second, third })
            {
                Assert.Null(await device.Store.GetTaskAsync(parent.Id));
                Assert.Null(await device.Store.GetTaskAsync(child.Id));
                Assert.Empty(await DeletedIdsAsync(device.Store));
                Assert.Empty(await device.Store.GetPersonalCloudTaskConflictsAsync(device.Profile.InstanceId));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<IEnumerable<string>> DeletedIdsAsync(SqliteTaskStore store) =>
        (await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted, IncludeSubtasks = true })).Select(task => task.Id).Order();

    private sealed record Desktop(SqliteTaskStore Store, TaskApplicationService Service, PersonalCloudConnectionProfile Profile, PersonalCloudSyncClient Client)
    {
        public async Task SyncAsync()
        {
            for (var pass = 0; pass < 20; pass++)
            {
                Assert.Null((await Client.SyncAsync()).BlockedCode);
                if ((await Store.GetPendingPersonalCloudOutboxAsync(Profile.InstanceId, Profile.DeviceId)).Count == 0) return;
            }
            Assert.Fail("Disposable shared outbox did not drain.");
        }
    }

    private static async Task<Desktop> ConnectAsync(HttpClient web, HttpClient http, Uri origin, string path)
    {
        var identity = new PersonalCloudDeviceIdentityClient(http, new InMemoryCredentialStore());
        using var pairing = await web.PostAsJsonAsync("/auth/pairing-grants", new { });
        pairing.EnsureSuccessStatusCode();
        var grant = await pairing.Content.ReadFromJsonAsync<JsonElement>();
        var paired = await identity.PairAsync(origin, grant.GetProperty("grant").GetString()!, "Synthetic trash acceptance", false);
        var profile = new PersonalCloudConnectionProfile
        {
            ServiceOrigin = origin, InstanceId = paired.InstanceId, DeviceId = paired.DeviceId,
            ArtifactVersion = "synthetic-test", ConnectedAt = DateTimeOffset.UtcNow,
        };
        var store = new SqliteTaskStore(path); await store.InitializeAsync();
        var desktop = new Desktop(store, new TaskApplicationService(store, () => profile), profile, new PersonalCloudSyncClient(http, identity, store, profile));
        await desktop.SyncAsync();
        return desktop;
    }

    private sealed class SharedWorkerFactAttribute : FactAttribute
    {
        public SharedWorkerFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENZA_SHARED_ACCEPTANCE_ORIGIN")))
                Skip = "Opt-in shared round trip against the disposable local Worker fixture.";
        }
    }
}
