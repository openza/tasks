using Avalonia.Controls;
using Avalonia.VisualTree;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Tests;

/// <summary>Tasks whose link to a connected app can't be removed yet, and the review cards on the Sync page.</summary>
public sealed partial class DesktopCloudBacklogTests
{
    private const string LinkText = "2 changes waiting until a deleted task's link to its connected app can be removed. The reason is under Personal Cloud provider requests on the Sync page.";

    [Theory]
    [InlineData(0, 0, LinkText)]
    [InlineData(3, 0, "3 changes waiting for a Personal Cloud update. Choose Manage Personal Cloud to update it. " + LinkText)]
    [InlineData(3, 1, "1 change waiting to upload. Choose Sync now, or turn on automatic sync. " +
        "3 changes waiting for a Personal Cloud update. Choose Manage Personal Cloud to update it. " + LinkText)]
    public Task Deletion_behind_a_waiting_link_is_not_described_as_waiting_for_an_update(int forUpdate, int ready, string expected) => Run(async context =>
    {
        await context.QueueAsync(forUpdate);
        await context.ExecuteAsync("UPDATE personal_cloud_outbox SET device_sequence=NULL");
        await context.AddWaitingLinkAsync("linked", "Return the library books", "waiting:request", delete: true);
        await context.QueueAsync(ready, first: forUpdate);
        await context.StartAsync();

        Assert.Equal(new(ready, forUpdate + 2) { HeldForTaskLink = 2 }, await context.Store.GetPersonalCloudWaitingChangesAsync(Instance, Device));
        Assert.Equal(expected, context.Vm.CloudChangesWaitingText);
        Assert.Equal("Changes waiting", context.Vm.PersonalCloudStatusText);
        Assert.Equal(ready > 0, context.Vm.CanSyncWaitingChanges);
        // The upload line already covers this task.
        Assert.False(context.Vm.HasProviderRequestsWaiting);
    });

    [Fact]
    public Task Kept_task_with_a_waiting_link_is_stopped_and_not_promised_to_another_computer() => Run(async context =>
    {
        await context.AddWaitingLinkAsync("linked", "Return the library books", "waiting:permission", delete: false);
        await context.StartAsync();
        Assert.Equal("1 change for Todoist is stopped. The Sync page shows why.", context.Vm.ProviderRequestsWaitingText);
        Assert.Contains("does not let this computer remove links", Assert.Single(context.Vm.ProviderRequests).Status);
    });

    [Fact]
    public Task Open_sync_page_follows_outside_changes_and_leaves_unchanged_cards_in_place() => Run(async context =>
    {
        var todoist = new FakeTodoist();
        todoist.Add("gone", "Book a dentist appointment");
        todoist.Add("later", "Renew the parking permit");
        await new TaskSyncEngine(context.Store).SyncAsync(todoist.Provider);
        foreach (var source in await context.Store.GetProviderSourceItemsAsync(IntegrationIds.Todoist))
            await context.Store.AdoptProviderSourceItemAsync(source.Id);
        todoist.Items["gone"].Deleted = true;
        await new TaskSyncEngine(context.Store).SyncAsync(todoist.Provider);
        await context.AddNoticeAsync("label-name", "Another label is already called “Errands”, so your new label is now “Errands 2”.");
        await OpenPageAsync(context, "Sync", "SyncWorkspace", async window =>
        {
            var task = Assert.Single(context.Vm.MissingProviderTasks);
            var notice = Assert.Single(context.Vm.SyncChangeNotices);
            var keep = Card(window, task);
            var dismiss = Card(window, notice);

            // Another program syncs: a second task is gone, a label changed, and a deletion waits for its link.
            await context.AddWaitingLinkAsync("linked", "Return the library books", "waiting:request", delete: true);
            await context.AddNoticeAsync("label-space", "The label “Garden” could not be limited to Home, so it is available in all Spaces.");
            todoist.Items["later"].Deleted = true;
            await new TaskSyncEngine(context.Store).SyncAsync(todoist.Provider);
            await Until(() => context.Vm.MissingProviderTasks.Count == 2 && context.Vm.SyncChangeNotices.Count == 2 &&
                context.Vm.ProviderRequests.Count == 1 && context.Vm.CloudChangesWaitingText == LinkText);

            window.UpdateLayout();
            Assert.Same(keep, Card(window, task));
            Assert.Same(dismiss, Card(window, notice));
            Assert.Equal(LinkText, window.FindControl<TextBlock>("SyncChangesWaitingLine")!.Text);
            var request = Assert.Single(context.Vm.ProviderRequests);
            Assert.Contains("on another computer", request.Status);
            Assert.Contains("Your deletion is sent after that.", request.Status);
            Capture(window, "sync-review-link-waits-for-another-computer");

            await context.ExecuteAsync("UPDATE personal_cloud_provider_observed_reopens SET blocked_artifact_version='waiting:permission'");
            await Until(() => context.Vm.ProviderRequests.Count == 1 && context.Vm.ProviderRequests[0].Status.Contains("does not let this computer"));
            window.UpdateLayout();
            Assert.Same(keep, Card(window, task));
            Capture(window, "sync-review-link-needs-a-cloud-update");
        });
        Assert.Empty(todoist.Writes);
    });

    private static Button Card(Window window, object item) => window.GetVisualDescendants().OfType<Button>().First(button => ReferenceEquals(button.DataContext, item));

    private sealed partial class Context
    {
        public Task AddNoticeAsync(string kind, string message) => ExecuteAsync(
            "INSERT INTO sync_notices(kind,entity_id,message) VALUES($kind,$kind,$message)", ("$kind", kind), ("$message", message));

        /// <summary>The user kept or deleted a task that Todoist lost, and the cloud refused for now to remove the link.</summary>
        public async Task AddWaitingLinkAsync(string taskId, string title, string marker, bool delete)
        {
            await Store.UpsertTaskAsync(new() { Id = taskId, Title = title, SpaceId = SpaceIds.Default });
            await AddProviderRequestAsync(taskId, IntegrationIds.Todoist, "pending_desktop");
            await ExecuteAsync("""
                INSERT INTO personal_cloud_entity_versions VALUES($instance,'tasks',$task,3,0);
                INSERT INTO personal_cloud_provider_observed_reopens(instance_id,task_id,observation_id,observed_at,observation)
                  VALUES($instance,$task,'mutation_unlink_'||$task,strftime('%s','now')*1000,'unlink');
                """, ("$instance", Instance), ("$task", taskId));
            if (delete) await new TaskApplicationService(Store, () => Service.CurrentConnection).DeleteTaskFromSnapshotAsync((await Store.GetTaskAsync(taskId))!);
            await ExecuteAsync("""
                UPDATE personal_cloud_provider_observed_reopens SET blocked_artifact_version=$marker WHERE task_id=$task;
                UPDATE personal_cloud_outbox SET device_sequence=NULL WHERE entity_id=$task;
                """, ("$marker", marker), ("$task", taskId));
        }
    }
}
