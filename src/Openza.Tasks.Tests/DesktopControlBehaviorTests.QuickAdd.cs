using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Dialogs;
using Openza.Tasks.Desktop.Services.QuickAdd;
using Openza.Tasks.Desktop.Shell;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

// Quick add from anywhere (#218): the box, the Inbox, closing to the clock and the Settings switch.
public sealed partial class DesktopControlBehaviorTests
{
    [Fact]
    public Task Quick_add_puts_the_task_in_the_inbox_without_a_project_and_keeps_the_open_task() => Run(async context =>
    {
        var entry = await OpenFirstTaskAsync(context);
        var openId = entry.Task!.Task.Id;

        Assert.True(await context.Vm.QuickAddToInboxAsync("  Buy stamps  "));

        var added = (await context.Store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.Open })).Single(task => task.Title == "Buy stamps");
        Assert.Equal(TaskItemStatus.Inbox, added.Status);
        Assert.Null(added.ProjectId);
        Assert.Null(added.PlannedOn);
        Assert.Equal(openId, context.Vm.SelectedTask?.Task.Id);
        Assert.False(await context.Vm.QuickAddToInboxAsync("   "));
    });

    [Fact]
    public Task Quick_add_box_adds_on_enter_and_keeps_the_text_when_saving_fails() => Run(async context =>
    {
        var saved = new List<string>();
        var succeed = false;
        var box = new QuickAddWindow(title => { saved.Add(title); return Task.FromResult(succeed); });
        try
        {
            box.ShowBox();
            var text = box.GetVisualDescendants().OfType<TextBox>().Single();
            await Until(() => box.IsVisible);
            await Until(() => text.IsFocused);
            text.Text = "Call the plumber";

            // Saving fails: the box comes back with what was typed.
            box.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await Until(() => saved.Count == 1 && box.IsVisible);
            Assert.Equal("Call the plumber", text.Text);

            succeed = true;
            box.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await Until(() => saved.Count == 2 && !box.IsVisible);

            // Escape closes without adding, and the next time it opens empty.
            box.ShowBox();
            text.Text = "Not this";
            box.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            await Until(() => !box.IsVisible);
            Assert.Equal(2, saved.Count);
            box.ShowBox();
            Assert.Equal(string.Empty, text.Text);

            // Closing it only hides it, so it opens at once next time.
            box.Close();
            Assert.False(box.IsVisible);
        }
        finally { box.CloseForGood(); }
    });

    [Fact]
    public Task With_quick_add_on_closing_the_window_keeps_Openza_by_the_clock_until_quit() => Run(async context =>
    {
        await context.Preferences.UpdateAsync(value => value with { QuickAddEnabled = true });
        var vm = new MainWindowViewModel(context.Store, new InMemoryCredentialStore(), preferencesStore: context.Preferences);
        var window = new MainWindow(vm) { Width = 1150, Height = 800 };
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Show();
        try
        {
            await Until(() => vm.StatusMessage.StartsWith("Local data") && !vm.IsBusy);
            window.Close();
            await Until(() => !window.IsVisible);
            Assert.False(closed);

            window.QuitFromClock();
            await Until(() => closed);
        }
        finally { if (!closed) window.Close(); }
    });

    [Fact]
    public Task Without_quick_add_closing_the_window_closes_it() => Run(async context =>
    {
        var vm = new MainWindowViewModel(context.Store, new InMemoryCredentialStore(), preferencesStore: context.Preferences);
        var window = new MainWindow(vm) { Width = 1150, Height = 800 };
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.Show();
        await Until(() => vm.StatusMessage.StartsWith("Local data") && !vm.IsBusy);
        window.Close();
        await Until(() => closed);
    });

    [Fact]
    public Task Quick_add_setting_says_plainly_when_this_system_cannot_offer_it() => Run(async context =>
    {
        if (OperatingSystem.IsWindows()) return; // Windows offers it; this covers Linux for now.
        var window = context.Window;
        window.FindControl<Button>("SettingsNavigationButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => window.FindControl<ScrollViewer>("SettingsWorkspace")!.IsVisible);
        var toggle = window.FindControl<ToggleSwitch>("QuickAddToggle")!;
        Assert.False(toggle.IsEnabled);
        Assert.NotEqual(true, toggle.IsChecked);
        var message = window.FindControl<TextBlock>("QuickAddKeyMessage")!;
        Assert.True(message.IsVisible);
        Assert.Equal("Not available on this system yet.", message.Text);
        Assert.False(window.FindControl<StackPanel>("QuickAddOptions")!.IsVisible);
    });

    [Theory]
    [InlineData("Ctrl+Alt+Space", true)]
    [InlineData("Ctrl+Space", true)]
    [InlineData("Win+Shift+A", true)]
    [InlineData("Shift+A", false)]
    [InlineData("A", false)]
    [InlineData("Ctrl+Left", false)]
    public void Quick_add_keys_need_ctrl_alt_or_win_and_round_trip(string text, bool allowed)
    {
        var gesture = GlobalHotkeys.Parse(text);
        Assert.NotNull(gesture);
        Assert.Equal(allowed, GlobalHotkeys.IsAllowed(gesture!));
        Assert.Equal(text, GlobalHotkeys.Format(gesture!));
        Assert.Null(GlobalHotkeys.Parse("Ctrl+NotAKey"));
    }
}
