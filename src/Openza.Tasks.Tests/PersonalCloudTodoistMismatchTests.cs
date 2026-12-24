using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

// Runs only against the disposable local Worker fixture (scripts/shared-parity-fixture.mjs in the Personal Cloud repository).
public sealed class PersonalCloudTodoistMismatchTests(PersonalCloudTodoistMismatchTests.Fixture fixture)
    : IClassFixture<PersonalCloudTodoistMismatchTests.Fixture>
{
    private readonly HttpClient _web = fixture.Web;
    private readonly FakeTodoist _todoist = fixture.Todoist;
    private readonly Desktop _linked = fixture.Linked;
    private readonly Desktop _other = fixture.Other;

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Todoist_completion_reaches_every_computer_and_Web_after_one_sync_without_an_echo()
    {
        var task = await AdoptAsync("done");
        await _other.SyncAsync();
        _todoist.Add("done", "Synthetic done").CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-5);

        await _linked.SyncAllAsync(_todoist);
        await _other.SyncAsync();

        Assert.Equal("completed", (await WebTaskAsync(task.Id)).GetProperty("completionState").GetString());
        Assert.Equal(TaskCompletionState.Completed, (await _other.Store.GetTaskAsync(task.Id))!.CompletionState);
        for (var pass = 0; pass < 2; pass++) await _linked.SyncAllAsync(_todoist);
        Assert.Empty(_todoist.Writes);
        Assert.Empty(await _linked.Store.GetPersonalCloudProviderCommandsAsync(_linked.Profile.InstanceId));

        // Reopened in Todoist later: open everywhere again.
        await Task.Delay(20);
        _todoist.Add("done", "Synthetic done");
        await _linked.SyncAllAsync(_todoist);
        Assert.Equal("open", (await WebTaskAsync(task.Id)).GetProperty("completionState").GetString());
        Assert.Empty(_todoist.Writes);
        await _linked.SyncAllAsync(_todoist);
        Assert.DoesNotContain(await _linked.Store.GetPersonalCloudProviderRequestStatusAsync(_linked.Profile.InstanceId), request => request.TaskId == task.Id);

        // And completed there once more.
        await Task.Delay(20);
        _todoist.Add("done", "Synthetic done").CompletedAt = DateTimeOffset.UtcNow;
        await _linked.SyncAllAsync(_todoist);
        Assert.Equal("completed", (await WebTaskAsync(task.Id)).GetProperty("completionState").GetString());
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Task_left_open_in_the_cloud_by_an_earlier_version_is_completed_on_the_next_sync()
    {
        var task = await AdoptAsync("earlier");
        _todoist.Add("earlier", "Synthetic earlier").CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        await new TaskSyncEngine(_linked.Store).SyncAsync(_todoist.Provider);
        await _linked.ExecuteAsync("DELETE FROM personal_cloud_provider_observed_reopens");
        Assert.Equal("open", (await WebTaskAsync(task.Id)).GetProperty("completionState").GetString());

        await _linked.SyncAsync();

        Assert.Equal("completed", (await WebTaskAsync(task.Id)).GetProperty("completionState").GetString());
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Task_completed_on_Web_and_in_Todoist_settles_without_a_call()
    {
        var task = await AdoptAsync("both");
        await CompleteOnWebAsync(task.Id);
        _todoist.Add("both", "Synthetic both").CompletedAt = DateTimeOffset.UtcNow;

        await _linked.SyncAllAsync(_todoist);

        var cloud = await WebTaskAsync(task.Id);
        Assert.Equal("completed", cloud.GetProperty("completionState").GetString());
        Assert.Equal("confirmed", cloud.GetProperty("externalCommand").GetProperty("state").GetString());
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Repeating_occurrence_only_moves_the_date_in_the_cloud()
    {
        var item = _todoist.Add("daily", "Synthetic daily"); item.Repeats = "every day"; item.DueDate = "2026-12-01";
        var task = await AdoptAsync("daily", add: false);
        item.DueDate = "2026-12-02";

        await _linked.SyncAllAsync(_todoist);

        var cloud = await WebTaskAsync(task.Id);
        Assert.Equal("open", cloud.GetProperty("completionState").GetString());
        Assert.Equal("2026-12-02", cloud.GetProperty("source").GetProperty("plannedOn").GetString());
        Assert.Equal(new DateOnly(2026, 12, 2), (await _linked.Store.GetTaskAsync(task.Id))!.PlannedOn);
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Request_from_Web_is_settled_when_Todoist_already_completed_or_deleted_the_task()
    {
        var completed = await AdoptAsync("already");
        var gone = await AdoptAsync("gone");
        await CompleteOnWebAsync(completed.Id);
        await CompleteOnWebAsync(gone.Id);
        _todoist.Add("already", "Synthetic already").CompletedAt = DateTimeOffset.UtcNow.AddDays(-120);
        await _linked.SetLastSeenAsync(DateTimeOffset.UtcNow.AddDays(-150));
        _todoist.Add("gone", "Synthetic gone").Deleted = true;

        await _linked.SyncAsync();
        var result = await _linked.Bridge.RunAsync([new(_todoist.Provider, "synthetic-account")]);
        await _linked.SyncAsync();

        Assert.Equal((1, 1), (result.Confirmed, result.Cancelled));
        Assert.Empty(_todoist.Writes);
        Assert.Equal("confirmed", (await WebTaskAsync(completed.Id)).GetProperty("externalCommand").GetProperty("state").GetString());
        Assert.Equal("cancelled", (await WebTaskAsync(gone.Id)).GetProperty("externalCommand").GetProperty("state").GetString());
        Assert.DoesNotContain(await _linked.Store.GetPersonalCloudProviderRequestStatusAsync(_linked.Profile.InstanceId),
            request => request.TaskId == completed.Id || request.TaskId == gone.Id);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Dismissed_request_is_cancelled_in_the_cloud()
    {
        var task = await AdoptAsync("dismiss");
        await CompleteOnWebAsync(task.Id);
        await _linked.SyncAsync();

        await _linked.Bridge.DismissAsync(task.Id);
        await _linked.SyncAsync();

        var cloud = await WebTaskAsync(task.Id);
        Assert.Equal("cancelled", cloud.GetProperty("externalCommand").GetProperty("state").GetString());
        Assert.Equal("completed", cloud.GetProperty("completionState").GetString());
        await _linked.SyncAllAsync(_todoist);
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Deleted_Todoist_tasks_are_unlinked_or_deleted_in_the_cloud_after_review()
    {
        var kept = await AdoptAsync("kept");
        var deleted = await AdoptAsync("deleted");
        await _other.SyncAsync();
        _todoist.Add("kept", "Synthetic kept").Deleted = true;
        _todoist.Add("deleted", "Synthetic deleted").Deleted = true;
        await _linked.SyncAllAsync(_todoist);
        var missing = (await _linked.Store.GetMissingProviderTasksAsync()).Select(task => task.TaskId).ToArray();
        Assert.Contains(kept.Id, missing);
        Assert.Contains(deleted.Id, missing);
        Assert.Equal(JsonValueKind.Object, (await WebTaskAsync(kept.Id)).GetProperty("source").ValueKind);

        Assert.NotNull(await _linked.Service.KeepMissingProviderTaskAsync(kept.Id));
        // Both choices are made before the next sync: the link must be dropped before the deletion arrives.
        await _linked.Service.DeleteTaskFromSnapshotAsync((await _linked.Service.KeepMissingProviderTaskAsync(deleted.Id))!);
        await _linked.SyncAllAsync(_todoist);
        await _other.SyncAsync();

        Assert.Equal(JsonValueKind.Null, (await WebTaskAsync(kept.Id)).GetProperty("source").ValueKind);
        Assert.Null((await _other.Store.GetTaskAsync(kept.Id))!.SourceIntegrationId);
        Assert.Contains(await _other.Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Deleted }), task => task.Id == deleted.Id);
        foreach (var desktop in new[] { _linked, _other })
            Assert.Empty(await desktop.Store.GetPersonalCloudTaskConflictsAsync(desktop.Profile.InstanceId));
        Assert.Empty(_todoist.Writes);
    }

    [LocalWorkerFact]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Two_computers_creating_the_same_label_end_with_one()
    {
        var name = $"Errand {Guid.NewGuid():N}";
        foreach (var desktop in new[] { _linked, _other })
        {
            var label = new LabelItem { Id = $"label_{Guid.NewGuid():N}", Name = name, SpaceId = SpaceIds.Default, IntegrationId = IntegrationIds.Local };
            await desktop.Store.UpsertLabelAsync(label);
            await desktop.Store.QueueScopedLabelAsync(label, desktop.Profile, CancellationToken.None);
            await desktop.Store.CreateRichTaskWithPersonalCloudIntentAsync(new TaskItem { Id = $"task_{Guid.NewGuid():N}", Title = name, SpaceId = SpaceIds.Default, Labels = [label] },
                desktop.Profile.InstanceId, desktop.Profile.DeviceId);
        }
        await _linked.SyncAsync();
        await _other.Client.SyncAsync();
        await _other.SyncAsync();
        await _linked.SyncAsync();

        foreach (var desktop in new[] { _linked, _other })
        {
            var label = Assert.Single(await desktop.Store.GetLabelsAsync(), label => label.Name == name);
            var tasks = (await desktop.Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Inbox })).Where(task => task.Title == name).ToArray();
            Assert.Equal(2, tasks.Length);
            Assert.All(tasks, task => Assert.Equal(label.Id, Assert.Single(task.Labels).Id));
        }
    }

    private async Task<TaskItem> AdoptAsync(string id, bool add = true)
    {
        if (add) _todoist.Add(id, "Synthetic " + id);
        await _linked.SyncAllAsync(_todoist);
        var source = Assert.Single(await _linked.Store.GetProviderSourceItemsAsync(IntegrationIds.Todoist), item => item.ExternalId == id);
        var task = (await _linked.Store.AdoptProviderSourceItemAsync(source.Id))!;
        await _linked.Store.StageUnpublishedTasksForPersonalCloudAsync(_linked.Profile.InstanceId, _linked.Profile.DeviceId);
        await _linked.SyncAllAsync(_todoist);
        Assert.Equal(JsonValueKind.Object, (await WebTaskAsync(task.Id)).GetProperty("source").ValueKind);
        return task;
    }

    private async Task<JsonElement> WebTaskAsync(string id)
    {
        var payload = await _web.GetFromJsonAsync<JsonElement>("/v1/tasks");
        return payload.GetProperty("tasks").EnumerateArray().Single(item => item.GetProperty("id").GetString() == id).Clone();
    }

    private async Task CompleteOnWebAsync(string id)
    {
        var now = PersonalCloudK0Mapper.FormatTimestamp(DateTimeOffset.UtcNow);
        using var response = await _web.PostAsJsonAsync("/v1/tasks/mutations", new
        {
            protocolVersion = 1, product = "tasks", instanceId = _linked.Profile.InstanceId, deviceId = fixture.WebActor, deviceSequence = ++fixture.WebSequence,
            mutationId = $"mutation_{Guid.NewGuid():N}", operation = "task.complete", entityId = id,
            baseEntityVersion = (await WebTaskAsync(id)).GetProperty("entityVersion").GetInt64(), payload = new { completedAt = now }, clientCreatedAt = now,
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    public sealed class Fixture : IAsyncLifetime
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-todoist-mismatch", Guid.NewGuid().ToString("N"));
        public HttpClient Web { get; } = new();
        internal FakeTodoist Todoist { get; } = new();
        public string WebActor { get; } = $"web_{Guid.NewGuid():N}";
        public long WebSequence;
        internal Desktop Linked { get; private set; } = null!;
        internal Desktop Other { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            if (Environment.GetEnvironmentVariable("OPENZA_SHARED_ACCEPTANCE_ORIGIN") is not { Length: > 0 } value) return;
            var origin = new Uri(value);
            Assert.True(origin.IsLoopback && origin.Scheme == "http");
            Directory.CreateDirectory(_directory);
            Web.BaseAddress = origin;
            Assert.Equal("openza-shared-parity", (await Web.GetFromJsonAsync<JsonElement>("/__synthetic-fixture")).GetProperty("fixture").GetString());
            Web.DefaultRequestHeaders.Add("Origin", "https://personal-cloud.local");
            Web.DefaultRequestHeaders.Add("x-openza-csrf", "synthetic-csrf");
            Linked = await ConnectAsync(origin, "linked.db", bridge: true);
            Other = await ConnectAsync(origin, "other.db", bridge: false);
        }

        public Task DisposeAsync()
        {
            Web.Dispose();
            SqliteConnection.ClearAllPools();
            TestDirectory.Delete(_directory);
            return Task.CompletedTask;
        }

        private async Task<Desktop> ConnectAsync(Uri origin, string file, bool bridge)
        {
            var transport = new DeviceTransport();
            var http = new HttpClient(transport) { BaseAddress = origin };
            var identity = new PersonalCloudDeviceIdentityClient(http, new InMemoryCredentialStore());
            using var pairing = await Web.PostAsJsonAsync("/auth/pairing-grants", new { });
            pairing.EnsureSuccessStatusCode();
            var grant = await pairing.Content.ReadFromJsonAsync<JsonElement>();
            var paired = await identity.PairAsync(origin, grant.GetProperty("grant").GetString()!, "Synthetic mismatch acceptance", bridge);
            transport.DeviceId = paired.DeviceId;
            var profile = new PersonalCloudConnectionProfile
            {
                ServiceOrigin = origin, InstanceId = paired.InstanceId, DeviceId = paired.DeviceId, ArtifactVersion = "synthetic-test", ConnectedAt = DateTimeOffset.UtcNow,
            };
            var store = new SqliteTaskStore(Path.Combine(_directory, file)) { PersonalCloudConnection = () => profile };
            await store.InitializeAsync();
            var desktop = new Desktop(store, new TaskApplicationService(store, () => profile), profile, new(http, identity, store, profile),
                new(store, new(http, identity, profile), profile));
            await desktop.SyncAsync();
            return desktop;
        }
    }

    internal sealed record Desktop(SqliteTaskStore Store, TaskApplicationService Service, PersonalCloudConnectionProfile Profile,
        PersonalCloudSyncClient Client, PersonalCloudProviderBridge Bridge)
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

        /// <summary>One "Sync now": the connected app, the cloud, requests to the app, then the cloud again.</summary>
        public async Task SyncAllAsync(FakeTodoist todoist)
        {
            var summary = await new TaskSyncEngine(Store).SyncAsync(todoist.Provider);
            Assert.True(summary.Success, summary.Error);
            await SyncAsync();
            await Bridge.RunAsync([new(todoist.Provider, "synthetic-account")]);
            await SyncAsync();
        }

        public Task SetLastSeenAsync(DateTimeOffset at) =>
            ExecuteAsync($"UPDATE provider_source_items SET last_seen_at={at.ToUnixTimeMilliseconds()}");

        public async Task ExecuteAsync(string sql)
        {
            await using var connection = new SqliteConnection($"Data Source={Store.DatabasePath};Pooling=False");
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
    }

    // The fixture's test mode names the calling computer in a header for requests to a connected app.
    private sealed class DeviceTransport() : DelegatingHandler(new HttpClientHandler())
    {
        public string? DeviceId { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (DeviceId is not null) request.Headers.Add("x-openza-test-device", DeviceId);
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class LocalWorkerFactAttribute : FactAttribute
    {
        public LocalWorkerFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENZA_SHARED_ACCEPTANCE_ORIGIN")))
                Skip = "Opt-in acceptance against the disposable local Worker fixture.";
        }
    }
}
