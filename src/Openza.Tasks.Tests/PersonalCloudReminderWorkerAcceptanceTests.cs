using System.Security.Cryptography;
using System.Text;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

/// <summary>
/// Two computers and a local Worker (wrangler dev). The Worker needs both synthetic devices seeded; see
/// OPENZA_REMINDER_ACCEPTANCE_ORIGIN below.
/// </summary>
public sealed class PersonalCloudReminderWorkerAcceptanceTests
{
    private const string Instance = "instance_bridge_acceptance_0001";

    private sealed class ReminderAcceptanceAttribute : FactAttribute
    {
        public ReminderAcceptanceAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENZA_REMINDER_ACCEPTANCE_ORIGIN")))
                Skip = "Opt-in acceptance against a local Worker with two seeded synthetic devices.";
        }
    }

    [ReminderAcceptance]
    [Trait("Category", "LocalWorkerAcceptance")]
    public async Task Two_computers_keep_reminders_in_step_through_the_actual_Worker()
    {
        var origin = new Uri(Environment.GetEnvironmentVariable("OPENZA_REMINDER_ACCEPTANCE_ORIGIN")!);
        Assert.True(origin.IsLoopback && origin.Scheme == "http");
        var directory = Path.Combine(Path.GetTempPath(), "openza-reminder-acceptance", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var http = new HttpClient { BaseAddress = origin };
        var a = await ReplicaAsync(http, origin, Path.Combine(directory, "a.db"), "device_reminder_a", "publicfake-reminder-refresh-device-a");
        var b = await ReplicaAsync(http, origin, Path.Combine(directory, "b.db"), "device_reminder_b", "publicfake-reminder-refresh-device-b");
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60 * 60);
        DateTimeOffset first = now.AddHours(2), second = now.AddHours(5);

        // A reminder set before the task was ever uploaded, and one set on the other computer later.
        var task = new TaskItem { Id = $"task_{Guid.NewGuid():N}", SpaceId = "space_default", Title = "Call Sam", ReminderAt = first };
        await a.Store.CreateRichTaskWithPersonalCloudIntentAsync(task, Instance, a.Device);
        Assert.True(await a.Store.TrySetTaskReminderAsync(task.Id, first));
        await SyncAsync(a);
        await SyncAsync(b);
        Assert.Equal(first, (await b.Store.GetTaskAsync(task.Id))!.ReminderAt);
        Assert.Single(await b.Store.ListPendingRemindersAsync());

        // Snooze on B reaches A.
        Assert.True(await b.Store.TrySetTaskReminderAsync(task.Id, second));
        await SyncAsync(b);
        await SyncAsync(a);
        Assert.Equal(second, (await a.Store.GetTaskAsync(task.Id))!.ReminderAt);

        // Dismissing on A clears it on B, without a conflict on either side.
        await a.Store.MarkReminderHandledAsync(task.Id, second);
        await SyncAsync(a);
        await SyncAsync(b);
        Assert.Empty(await b.Store.ListPendingRemindersAsync());
        Assert.Equal(second, (await b.Store.GetTaskAsync(task.Id))!.ReminderAt);

        // B edits the notes while A changes the reminder: both survive.
        var onB = (await b.Store.GetTaskAsync(task.Id))!;
        await b.Store.PatchTaskWithPersonalCloudIntentAsync(task.Id, new Dictionary<string, object?> { ["notes"] = "From B" }, onB.Revision, Instance, b.Device);
        Assert.True(await a.Store.TrySetTaskReminderAsync(task.Id, first.AddDays(1)));
        await SyncAsync(a);
        await SyncAsync(b);
        await SyncAsync(a);
        foreach (var replica in new[] { a, b })
        {
            var current = (await replica.Store.GetTaskAsync(task.Id))!;
            Assert.Equal("From B", current.Notes);
            Assert.Equal(first.AddDays(1), current.ReminderAt);
            Assert.Empty(await replica.Store.GetPersonalCloudTaskConflictsAsync(Instance));
        }

        // Removing it removes it everywhere, and nothing keeps being sent.
        Assert.True(await b.Store.TrySetTaskReminderAsync(task.Id, null));
        await SyncAsync(b);
        await SyncAsync(a);
        Assert.Null((await a.Store.GetTaskAsync(task.Id))!.ReminderAt);
        Assert.Equal(0, (await a.Sync.SyncAsync()).PushedMutations);
        Assert.Equal(0, (await b.Sync.SyncAsync()).PushedMutations);
    }

    private sealed record Replica(SqliteTaskStore Store, PersonalCloudSyncClient Sync, string Device);

    private static async Task SyncAsync(Replica replica)
    {
        for (var pass = 0; pass < 5; pass++)
        {
            Assert.Null((await replica.Sync.SyncAsync()).BlockedCode);
            if ((await replica.Store.GetPendingPersonalCloudOutboxAsync(Instance, replica.Device)).Count == 0) return;
        }
        Assert.Fail("The outbox did not finish.");
    }

    private static async Task<Replica> ReplicaAsync(HttpClient http, Uri origin, string path, string device, string refresh)
    {
        var credentials = new InMemoryCredentialStore();
        var key = $"personal-cloud-device-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(origin.AbsoluteUri))).ToLowerInvariant()}";
        await credentials.SaveAsync(key, PersonalCloudK0Codec.Serialize(new { serviceOrigin = origin.AbsoluteUri, instanceId = Instance, deviceId = device, refreshCredential = refresh }));
        var store = new SqliteTaskStore(path);
        await store.InitializeAsync();
        var profile = new PersonalCloudConnectionProfile { ServiceOrigin = origin, InstanceId = Instance, DeviceId = device, ArtifactVersion = "0.1.0-preview.13", ConnectedAt = DateTimeOffset.UtcNow };
        var sync = new PersonalCloudSyncClient(http, new PersonalCloudDeviceIdentityClient(http, credentials), store, profile);
        await sync.SyncAsync();
        return new(store, sync, device);
    }
}
