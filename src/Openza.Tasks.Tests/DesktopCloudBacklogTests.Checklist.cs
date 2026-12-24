using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Models;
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
