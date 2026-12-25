using Avalonia.Controls;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Shell;

namespace Openza.Tasks.Tests;

public sealed partial class DesktopCloudBacklogTests
{
    // A Todoist task added on a computer without access to connected apps stays on that computer. The Sync page says so
    // in one line and doesn't show it as a conflict to resolve.
    [Fact]
    public Task Sync_page_says_which_tasks_stay_on_this_computer_until_it_has_access_to_connected_apps() => Run(async context =>
    {
        await context.Store.UpsertTaskAsync(new TaskItem
        {
            Id = "held_todoist", Title = "Synthetic from Todoist", SpaceId = SpaceIds.Default,
            SourceIntegrationId = IntegrationIds.Todoist, SourceExternalId = "synthetic_todoist_held", SourceProviderTaskId = "synthetic_todoist_held",
        });
        await context.ExecuteAsync("""
            INSERT INTO personal_cloud_task_conflicts(mutation_id,instance_id,device_id,entity_id,device_sequence,canonical_json,rejection_code)
              VALUES('mutation_held',$instance,$device,'held_todoist',1,
                '{"operation":"task.createRich","mutationId":"mutation_held","entityId":"held_todoist","baseEntityVersion":null,"payload":{"task":{"title":"Synthetic from Todoist"},"source":{}}}',
                'waiting:connected_apps')
            """, ("$instance", Instance), ("$device", Device));
        var window = new MainWindow(context.Vm) { Width = 1200, Height = 1000 };
        try
        {
            window.Show();
            await Until(() => context.Vm.SelectedNavigation is not null && !context.Vm.IsBusy);
            Click(window, "Sync");
            await Until(() => window.FindControl<ScrollViewer>("SyncWorkspace")!.IsVisible);
            var line = window.FindControl<TextBlock>("SyncHeldForConnectedAppsLine")!;
            await Until(() => line.IsVisible);
            Assert.Equal("1 Todoist task stays on this computer. Only a computer with access to connected apps can add it to Personal Cloud.", line.Text);
            Assert.False(context.Vm.HasPersonalCloudTaskConflicts);
            Capture(window, "sync-held-for-connected-apps");
        }
        finally { window.Close(); await Task.Delay(100); }
    });
}
