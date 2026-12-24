using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Services;
using Openza.Tasks.Desktop.Shell;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

/// <summary>States in which the status could promise more than is true.</summary>
public sealed partial class DesktopCloudBacklogTests
{
    [Fact]
    public Task Parked_conflict_needs_a_decision_and_is_never_connected_or_complete() => Run(async context =>
    {
        await context.QueueAsync(1);
        // The upload was refused: the change leaves the queue and exists only on this computer.
        await context.ExecuteAsync("""
            INSERT INTO personal_cloud_task_conflicts(mutation_id,instance_id,device_id,entity_id,device_sequence,canonical_json,rejection_code)
              SELECT mutation_id,instance_id,device_id,entity_id,device_sequence,canonical_json,'version_conflict' FROM personal_cloud_outbox;
            DELETE FROM personal_cloud_outbox;
            """);
        await context.StartAsync();
        Assert.Equal(0, context.Vm.CloudChangesWaiting);
        Assert.True(context.Vm.HasPersonalCloudTaskConflicts);
        Assert.Equal("Needs a decision", context.Vm.PersonalCloudStatusText);
        await context.Vm.RunTodoistSyncAsync();
        Assert.Equal("Needs a decision", context.Vm.PersonalCloudStatusText);
        Assert.Equal("Sync finished · 1 task needs a decision", context.Vm.SyncNotice);

        await context.ExecuteAsync("DELETE FROM personal_cloud_task_conflicts");
        await context.Vm.RunTodoistSyncAsync();
        Assert.Equal("Connected", context.Vm.PersonalCloudStatusText);
        Assert.Equal("Sync complete", context.Vm.SyncNotice);
    });

    [Theory]
    [InlineData(false, "1 change waiting to upload. Choose Sync now, or turn on automatic sync.")]
    [InlineData(true, "1 change waiting to upload. The next automatic sync sends them, or choose Sync now.")]
    public Task Held_and_ready_changes_are_described_apart(bool automaticSync, string upload) => Run(async context =>
    {
        await context.QueueAsync(6);
        await context.ExecuteAsync("""
            UPDATE personal_cloud_outbox SET device_sequence=NULL
            WHERE rowid IN (SELECT rowid FROM personal_cloud_outbox ORDER BY device_sequence DESC LIMIT 5)
            """);
        await context.StartAsync(automaticSync);
        Assert.Equal(upload + " 5 changes waiting for a Personal Cloud update. Choose Manage Personal Cloud to update it.",
            context.Vm.CloudChangesWaitingText);
        Assert.True(context.Vm.CanSyncWaitingChanges);
    });

    [Theory]
    [InlineData("Settings", "SettingsWorkspace")]
    [InlineData("Sync", "SyncWorkspace")]
    public Task Open_page_shows_a_conflict_left_by_an_outside_change(string page, string workspace) => Run(async context =>
    {
        await context.QueueAsync(1);
        await OpenPageAsync(context, page, workspace, async _ =>
        {
            Assert.False(context.Vm.HasPersonalCloudTaskConflicts);
            await context.ParkQueuedChangesAsync();
            await Until(() => context.Vm.CloudChangesWaiting == 0 && context.Vm.HasPersonalCloudTaskConflicts);
            Assert.Equal("Needs a decision", context.Vm.PersonalCloudStatusText);
        });
    });

    [Fact]
    public Task Outside_changes_leave_an_unchanged_conflict_card_in_place() => Run(async context =>
    {
        await context.QueueAsync(1);
        await context.ParkQueuedChangesAsync();
        await OpenPageAsync(context, "Settings", "SettingsWorkspace", async _ =>
        {
            await Until(() => context.Vm.HasPersonalCloudTaskConflicts);
            var shown = Assert.Single(context.Vm.PersonalCloudTaskConflicts);
            var changes = 0;
            context.Vm.PersonalCloudTaskConflicts.CollectionChanged += (_, _) => changes++;

            await context.QueueAsync(1, first: 1);
            await Until(() => context.Vm.CloudChangesWaiting == 1);
            Assert.Equal(0, changes);

            // A second conflict is added without rebuilding the card the user may be reading.
            await context.ParkQueuedChangesAsync();
            await Until(() => context.Vm.PersonalCloudTaskConflicts.Count == 2);
            Assert.Contains(context.Vm.PersonalCloudTaskConflicts, conflict => ReferenceEquals(conflict, shown));
            Assert.Equal(1, changes);
        });
    });

    [Fact]
    public Task Open_sync_page_follows_provider_requests_changed_outside() => Run(async context =>
    {
        await OpenPageAsync(context, "Sync", "SyncWorkspace", async _ =>
        {
            Assert.Empty(context.Vm.ProviderRequests);
            await context.AddProviderRequestAsync("todoist-1", IntegrationIds.Todoist, "rejected");
            await Until(() => context.Vm.ProviderRequests.Count == 1);
            var shown = context.Vm.ProviderRequests[0];
            var changes = 0;
            context.Vm.ProviderRequests.CollectionChanged += (_, _) => changes++;

            await context.QueueAsync(1);
            await Until(() => context.Vm.CloudChangesWaiting == 1);
            Assert.Equal(0, changes);

            // A second request is added without rebuilding the row the user may be about to retry.
            await context.AddProviderRequestAsync("todoist-2", IntegrationIds.Todoist, "rejected");
            await Until(() => context.Vm.ProviderRequests.Count == 2);
            Assert.Same(shown, context.Vm.ProviderRequests[0]);
            Assert.Equal(1, changes);
        });
    });

    [Fact]
    public Task Opening_the_sync_page_reads_provider_requests_again() => Run(async context =>
    {
        var window = new MainWindow(context.Vm) { Width = 1200, Height = 1000 };
        try
        {
            window.Show();
            await Until(() => context.Vm.SelectedNavigation is not null && !context.Vm.IsBusy && !context.Vm.IsFinishingStartup);
            await context.AddProviderRequestAsync("todoist-1", IntegrationIds.Todoist, "rejected");
            // The outside change is noticed while the page is hidden, so only opening the page can read it.
            await Task.Delay(2500);
            Assert.Empty(context.Vm.ProviderRequests);
            Click(window, "Sync");
            await Until(() => context.Vm.ProviderRequests.Count == 1);
        }
        finally { window.Close(); await Task.Delay(100); }
    });

    private static async Task OpenPageAsync(Context context, string page, string workspace, Func<MainWindow, Task> test)
    {
        var window = new MainWindow(context.Vm) { Width = 1200, Height = 1000 };
        try
        {
            window.Show();
            await Until(() => context.Vm.SelectedNavigation is not null && !context.Vm.IsBusy && !context.Vm.IsFinishingStartup);
            Click(window, page);
            await Until(() => window.FindControl<ScrollViewer>(workspace)!.IsVisible);
            // Let the page finish its own first read, so only the outside change can update it.
            await Task.Delay(1500);
            await test(window);
        }
        finally { window.Close(); await Task.Delay(100); }
    }

    [Fact]
    public Task Provider_requests_that_cannot_be_sent_are_counted_apart_and_lead_to_sync() => Run(async context =>
    {
        await context.AddProviderRequestAsync("todoist-1", IntegrationIds.Todoist, "pending_desktop");
        await context.AddProviderRequestAsync("todoist-2", IntegrationIds.Todoist, "pending_desktop");
        await context.AddProviderRequestAsync("todoist-3", IntegrationIds.Todoist, "rejected");
        await context.AddProviderRequestAsync("todoist-4", IntegrationIds.Todoist, "pending_desktop");
        await context.AddProviderRequestAsync("todoist-5", IntegrationIds.Todoist, "pending_desktop");
        await context.AddProviderRequestAsync("todoist-6", IntegrationIds.Todoist, "pending_desktop");
        // An unknown outcome blocks another attempt; a saved result only waits for the cloud.
        await context.AddAttemptAsync("todoist-2", "uncertain");
        await context.AddAttemptAsync("todoist-6", "outcome");
        // Two tasks linked to one Todoist item: neither is sent.
        await context.ExecuteAsync("""
            UPDATE personal_cloud_provider_sources SET source_json=(SELECT source_json FROM personal_cloud_provider_sources WHERE task_id='todoist-4')
            WHERE task_id='todoist-5'
            """);
        await context.StartAsync();
        Assert.Equal(string.Join(Environment.NewLine,
            "1 change waiting for Todoist. It is sent when a computer connected to Todoist syncs.",
            "4 changes for Todoist are stopped. The Sync page shows why."), context.Vm.ProviderRequestsWaitingText);
    });

    [Fact]
    public Task Checklist_does_not_return_after_everything_was_set_up_once() => Run(async context =>
    {
        await context.Preferences.UpdateAsync(value => value with { ShowSetupChecklist = true, OneDriveEnabled = true });
        await context.Credentials.SaveAsync(GitHubIssueService.TokenKey, "synthetic-token");
        // Connection states are not loaded yet, so an empty or partial list proves nothing.
        await context.Vm.RefreshSetupChecklistAsync();
        Assert.True(context.Preferences.Load().ShowSetupChecklist);

        await context.Vm.InitializeAsync();
        context.Vm.SetAutomaticSyncEnabled(true);
        await context.Vm.RefreshTodoistConnectionAsync();
        await context.Vm.RefreshTodoistRoutingRulesAsync();
        await context.Vm.RefreshGitHubConnectionAsync();
        await context.Vm.RefreshSetupChecklistAsync();
        Assert.Empty(context.Vm.SetupChecklist);
        Assert.False(context.Preferences.Load().ShowSetupChecklist);

        context.Vm.SetAutomaticSyncEnabled(false);
        await context.Vm.RefreshSetupChecklistAsync();
        Assert.False(context.Vm.HasSetupChecklist);
    });

    [Fact]
    public Task Disconnecting_ends_the_checklist_of_that_connection() => Run(async context =>
    {
        await context.StartAsync();
        Assert.NotNull(await context.Vm.PairExistingPersonalCloudAsync(CloudAddress, PairCode, false));
        Assert.True(context.Vm.HasSetupChecklist);
        Assert.True(await context.Vm.DisconnectPersonalCloudAsync());
        Assert.False(context.Preferences.Load().ShowSetupChecklist);
        Assert.Empty(context.Vm.SetupChecklist);
    }, paired: false);

    [Fact]
    public Task Reconnecting_an_app_warns_about_tasks_that_came_from_the_cloud() => Run(async context =>
    {
        await context.AddProviderRequestAsync("todoist-1", IntegrationIds.Todoist, "confirmed");
        await context.AddProviderRequestAsync("microsoft-1", IntegrationIds.MicrosoftToDo, "confirmed");
        await context.Preferences.UpdateAsync(value => value with { ShowSetupChecklist = true });
        await context.StartAsync();
        await context.Vm.RefreshSetupChecklistAsync();
        foreach (var target in new[] { SetupChecklistTarget.Todoist, SetupChecklistTarget.MicrosoftToDo })
        {
            var text = context.Vm.SetupChecklist.Single(item => item.Target == target).Text;
            Assert.Contains("Connected may list tasks you already have. Don't add those again.", text);
            Assert.DoesNotContain("#", text);
        }
    });

    [Fact]
    public Task Open_settings_follow_new_edits_and_the_end_of_a_pause() => Run(async context =>
    {
        await context.ExecuteAsync("""
            INSERT INTO personal_cloud_workspace_capabilities(instance_id,workspace,provider_catalog) VALUES($i,1,0)
            """, ("$i", Instance));
        var window = new MainWindow(context.Vm) { Width = 1200, Height = 1000 };
        try
        {
            window.Show();
            await Until(() => context.Vm.SelectedNavigation is not null && !context.Vm.IsBusy && !context.Vm.IsFinishingStartup);
            Click(window, "Settings");
            var line = window.FindControl<TextBlock>("CloudChangesWaitingLine")!;
            Assert.Equal(0, context.Vm.CloudChangesWaiting);
            await context.Vm.CreateSpaceAsync("Synthetic space");
            Assert.Equal(1, context.Vm.CloudChangesWaiting);
            Assert.StartsWith("1 change waiting to upload.", line.Text);

            context.Service.Pause = new("local_budget_exceeded", "uploads", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(2), true, 3000, 0, 3000, 10000);
            await context.Vm.RunTodoistSyncAsync();
            Assert.Equal("Uploads paused", context.Vm.PersonalCloudStatusText);
            await Until(() => !context.Vm.IsPersonalCloudPaused);
            await Until(() => context.Vm.PersonalCloudStatusText == "Changes waiting" && line.IsVisible);
            Assert.DoesNotContain("paused", context.Vm.PersonalCloudSummaryText);
        }
        finally { window.Close(); await Task.Delay(100); }
    });
}
