using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Services;
using Openza.Tasks.Desktop.Dialogs;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.Shell;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

/// <summary>Setting up a new computer: what pairing brings over, and what is left to set up.</summary>
public sealed partial class DesktopCloudBacklogTests
{
    private const string CloudAddress = "https://backlog.example.test/";
    private const string PairCode = "synthetic-pair-code-1234567890";

    [Fact]
    public Task Checklist_after_pairing_lists_only_what_this_computer_lacks() => Run(async context =>
    {
        await context.AddProviderRequestAsync("todoist-1", IntegrationIds.Todoist, "confirmed");
        await context.StartAsync();
        await context.Vm.RefreshSetupChecklistAsync();
        Assert.False(context.Vm.HasSetupChecklist);

        Assert.NotNull(await context.Vm.PairExistingPersonalCloudAsync(CloudAddress, PairCode, false));

        Assert.True(context.Vm.HasSetupChecklist);
        Assert.Equal([SetupChecklistTarget.AutomaticSync, SetupChecklistTarget.Todoist, SetupChecklistTarget.TodoistRules,
            SetupChecklistTarget.GitHub, SetupChecklistTarget.OneDriveBackup], context.Vm.SetupChecklist.Select(item => item.Target));
        Assert.Equal("Connect Todoist to refresh Todoist-linked tasks. Afterwards, Connected may list tasks you already have. Don't add those again.", context.Vm.SetupChecklist[1].Text);

        // Without tasks linked to Microsoft To Do, the list does not ask for that account.
        await context.AddProviderRequestAsync("microsoft-1", IntegrationIds.MicrosoftToDo, "confirmed");
        await context.Preferences.UpdateAsync(value => value with { OneDriveEnabled = true });
        context.Vm.SetAutomaticSyncEnabled(true);
        await context.Vm.RefreshSetupChecklistAsync();
        Assert.Equal([SetupChecklistTarget.Todoist, SetupChecklistTarget.TodoistRules, SetupChecklistTarget.MicrosoftToDo,
            SetupChecklistTarget.GitHub], context.Vm.SetupChecklist.Select(item => item.Target));
    }, paired: false);

    [Fact]
    public Task Checklist_survives_a_restart_until_done_and_failed_pairing_never_shows_it() => Run(async context =>
    {
        await context.StartAsync();
        context.Service.OnPair = () => throw new InvalidOperationException("Synthetic pairing failure");
        Assert.Null(await context.Vm.PairExistingPersonalCloudAsync(CloudAddress, PairCode, false));
        Assert.False(context.Preferences.Load().ShowSetupChecklist);
        Assert.False(context.Vm.HasSetupChecklist);

        context.Service.OnPair = null;
        // An interrupted first sync still leaves a paired computer that needs the same settings.
        context.Service.OnSync = () => throw new HttpRequestException("Synthetic offline");
        Assert.NotNull(await context.Vm.PairExistingPersonalCloudAsync(CloudAddress, PairCode, false));
        Assert.True(context.Vm.HasSetupChecklist);

        var restarted = context.Restart();
        await restarted.InitializeAsync();
        await restarted.RefreshSetupChecklistAsync();
        Assert.True(restarted.HasSetupChecklist);
        await restarted.DismissSetupChecklistAsync();
        Assert.False(restarted.HasSetupChecklist);
        Assert.False(context.Preferences.Load().ShowSetupChecklist);
    }, paired: false);

    [Fact]
    public Task Each_checklist_button_leads_to_its_setting_and_done_hides_the_card() => Run(async context =>
    {
        await context.AddProviderRequestAsync("todoist-1", IntegrationIds.Todoist, "confirmed");
        await context.AddProviderRequestAsync("microsoft-1", IntegrationIds.MicrosoftToDo, "confirmed");
        await context.Preferences.UpdateAsync(value => value with { ShowSetupChecklist = true });
        var window = new MainWindow(context.Vm) { Width = 1200, Height = 1000 };
        try
        {
            window.Show();
            await Until(() => context.Vm.SelectedNavigation is not null && !context.Vm.IsBusy);
            Click(window, "Settings");
            var card = window.FindControl<Border>("SetupChecklistCard")!;
            await Until(() => card.IsVisible && context.Vm.SetupChecklist.Count == 6 && !context.Vm.IsBusy);
            window.UpdateLayout();
            Capture(window, "setup-checklist");
            foreach (var (action, target) in new[]
            {
                ("Go to automatic sync", "AutomaticSyncToggle"), ("Go to Todoist", "TodoistTokenBox"),
                ("Go to Todoist rules", "AddTodoistRuleButton"), ("Go to Microsoft To Do", "ConnectMicrosoftToDoButton"),
                ("Go to GitHub", "GitHubSignInButton"), ("Go to OneDrive backup", "ConnectOneDriveBackupButton"),
            })
            {
                card.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, action))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var control = window.FindControl<Control>(target)!;
                await Until(() => control.IsFocused);
                window.UpdateLayout();
                var top = control.TranslatePoint(default, window)!.Value.Y;
                Assert.InRange(top, 0, window.Height);
            }
            card.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Done"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => !card.IsVisible);
            Assert.False(context.Preferences.Load().ShowSetupChecklist);
        }
        finally { window.Close(); await Task.Delay(100); }
    });

    [Fact]
    public Task Pairing_still_syncs_when_the_setup_list_choice_cannot_be_saved() => Run(async context =>
    {
        await context.StartAsync();
        context.BlockSettingsSaves();
        Assert.NotNull(await context.Vm.PairExistingPersonalCloudAsync(CloudAddress, PairCode, false));
        Assert.Equal(1, context.Service.SyncCalls);
        Assert.Equal("Connected", context.Vm.PersonalCloudStatusText);
    }, paired: false);

    [Fact]
    public Task Finished_setup_list_that_cannot_be_saved_does_not_fail() => Run(async context =>
    {
        await context.Preferences.UpdateAsync(value => value with { ShowSetupChecklist = true, OneDriveEnabled = true });
        await context.Credentials.SaveAsync(GitHubIssueService.TokenKey, "synthetic-token");
        await context.Vm.InitializeAsync();
        context.Vm.SetAutomaticSyncEnabled(true);
        await context.Vm.RefreshTodoistConnectionAsync();
        await context.Vm.RefreshTodoistRoutingRulesAsync();
        await context.Vm.RefreshGitHubConnectionAsync();
        context.BlockSettingsSaves();
        await context.Vm.RefreshSetupChecklistAsync();
        Assert.Empty(context.Vm.SetupChecklist);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Disconnecting_succeeds_when_the_setup_list_choice_cannot_be_saved(bool remove) => Run(async context =>
    {
        await context.StartAsync();
        context.BlockSettingsSaves();
        Assert.True(remove ? await context.Vm.RemovePersonalCloudAsync() : await context.Vm.DisconnectPersonalCloudAsync());
        Assert.False(context.Vm.IsPersonalCloudConnected);
        Assert.Equal("Not connected", context.Vm.PersonalCloudStatusText);
    });

    [Fact]
    public Task Done_says_when_the_choice_cannot_be_saved() => Run(async context =>
    {
        await context.Preferences.UpdateAsync(value => value with { ShowSetupChecklist = true });
        await context.StartAsync();
        await context.Vm.RefreshSetupChecklistAsync();
        context.BlockSettingsSaves();
        await context.Vm.DismissSetupChecklistAsync();
        Assert.Equal("Could not hide the setup list because settings could not be saved.", context.Vm.StatusMessage);
        Assert.True(context.Vm.HasSetupChecklist);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Older_setup_list_read_does_not_bring_the_list_back(bool disconnect) => Run(async context =>
    {
        await context.Preferences.UpdateAsync(value => value with { ShowSetupChecklist = true });
        await context.StartAsync();
        await using var connection = new SqliteConnection($"Data Source={context.Store.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        // Hold the older read at the database until the newer state is in place.
        command.CommandText = "BEGIN EXCLUSIVE";
        await command.ExecuteNonQueryAsync();
        var older = context.Vm.RefreshSetupChecklistAsync();
        if (disconnect) await context.Service.DisconnectAsync();
        else await context.Vm.DismissSetupChecklistAsync();
        command.CommandText = "COMMIT";
        await command.ExecuteNonQueryAsync();
        await older;
        Assert.Empty(context.Vm.SetupChecklist);
    });

    [Fact]
    public async Task First_sync_finishing_between_the_two_reads_does_not_count_missing_apps_as_known()
    {
        var finished = false;
        var apps = new HashSet<string>();
        var reads = 0;
        // The first sync finishes, bringing a Todoist task, right after whichever read comes first.
        void AfterRead()
        {
            if (++reads != 1) return;
            finished = true;
            apps.Add(IntegrationIds.Todoist);
        }
        var (linked, allKnown) = await MainWindowViewModel.ReadLinkedAppsAsync(
            () =>
            {
                IReadOnlySet<string> snapshot = new HashSet<string>(apps);
                AfterRead();
                return Task.FromResult(snapshot);
            },
            () =>
            {
                var progress = new PersonalCloudInitialSyncProgress(Instance, Device,
                    finished ? PersonalCloudInitialSyncPhase.Complete : PersonalCloudInitialSyncPhase.Uploading, 1, 1);
                AfterRead();
                return Task.FromResult<PersonalCloudInitialSyncProgress?>(progress);
            });
        Assert.True(!allKnown || linked.Contains(IntegrationIds.Todoist));
    }

    [Fact]
    public Task Pair_panel_says_what_comes_over_before_pairing() => Run(context =>
    {
        var dialog = new PersonalCloudSetupWindow(context.Vm, pairExisting: true);
        try
        {
            dialog.Show();
            dialog.UpdateLayout();
            var contents = dialog.FindControl<Border>("PairingContents")!;
            Assert.True(contents.IsEffectivelyVisible);
            var text = string.Join('\n', contents.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text));
            foreach (var expected in new[] { "Tasks, Spaces, projects and label names", "Todoist, Microsoft To Do and GitHub", "Todoist rules",
                "OneDrive backup", "automatic sync choice", "Reminders, time entries, GitHub issue links", "already has tasks", "appear twice" })
                Assert.Contains(expected, text);
            Assert.Equal(0, context.Service.SyncCalls);
            Capture(dialog, "pair-panel");
        }
        finally { dialog.Close(); }
        return Task.CompletedTask;
    }, paired: false);
}
