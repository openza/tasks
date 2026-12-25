using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Desktop.Dialogs;

namespace Openza.Tasks.Tests;

// "Replace this computer's tasks" from Manage Personal Cloud (#251, design step 10).
public sealed partial class DesktopPersonalCloudSettingsTests
{
    [Fact]
    public Task Replace_this_computers_tasks_shows_the_counts_and_replaces_only_after_the_danger_button() => fixture.Session.Dispatch(async () =>
    {
        var preview = new PersonalCloudReplacePreview(TasksHere: 42, TasksInCloud: 118, Kept: 35, Removed: 7, Added: 83);
        var service = new ReplaceTasksStubService(preview);
        var vm = CreateViewModel(service);
        await vm.PairExistingPersonalCloudAsync("https://example.test/", "pair-this-is-a-long-one-time-code", false);
        var owner = new Window();
        owner.Show();
        var manage = new PersonalCloudManageWindow(vm);
        manage.Show(owner);
        var dialog = new PersonalCloudReplaceTasksWindow(vm);
        dialog.Show(manage);
        try
        {
            Assert.Equal("Replace…", manage.FindControl<Button>("ReplaceTasksButton")!.Content);
            for (var i = 0; i < 50 && !dialog.FindControl<StackPanel>("PreviewPanel")!.IsVisible; i++) await Task.Delay(20);
            CaptureReplace(manage, "manage");
            CaptureReplace(dialog, "counts");

            Assert.Equal("42 tasks", dialog.FindControl<TextBlock>("LocalCount")!.Text);
            Assert.Equal("118 tasks", dialog.FindControl<TextBlock>("CloudCount")!.Text);
            Assert.Equal("35 tasks are in both places and take the Personal Cloud version.", dialog.FindControl<TextBlock>("KeptLine")!.Text);
            Assert.Equal("7 tasks on this computer will be removed. 83 tasks will be added from Personal Cloud.",
                dialog.FindControl<TextBlock>("ChangeLine")!.Text);
            var replace = dialog.FindControl<Button>("ReplaceButton")!;
            Assert.Equal("Replace tasks", replace.Content);
            Assert.Contains("danger", replace.Classes);
            // Enter never replaces: Cancel has the focus.
            Assert.True(dialog.FindControl<Button>("CancelButton")!.IsFocused);
            Assert.Null(service.Replaced);

            replace.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 50 && dialog.IsVisible; i++) await Task.Delay(20);

            Assert.False(dialog.IsVisible);
            Assert.Same(preview, service.Replaced);
            Assert.True(service.CopySaved);
            Assert.Contains("now match your Personal Cloud", vm.PersonalCloudSummaryText);
            Assert.Contains("disconnect Personal Cloud, restore \"Before replacing tasks\"", vm.PersonalCloudSummaryText);
        }
        finally { dialog.Close(); manage.Close(); owner.Close(); }
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task Replace_this_computers_tasks_names_the_app_that_still_waits_and_offers_no_replace() => fixture.Session.Dispatch(async () =>
    {
        var service = new ReplaceTasksStubService(new(1, 1, 1, 0, 0))
        {
            Blocker = new PersonalCloudReplaceBlocker(PersonalCloudReplaceBlocker.ProviderChangesWaiting, "Todoist"),
        };
        var vm = CreateViewModel(service);
        await vm.PairExistingPersonalCloudAsync("https://example.test/", "pair-this-is-a-long-one-time-code", false);
        var owner = new Window();
        owner.Show();
        var dialog = new PersonalCloudReplaceTasksWindow(vm);
        dialog.Show(owner);
        try
        {
            for (var i = 0; i < 50 && !dialog.FindControl<TextBlock>("MessageText")!.IsVisible; i++) await Task.Delay(20);
            CaptureReplace(dialog, "refused");

            Assert.Equal("Some changes still wait to be sent to Todoist. Sync first, then try again.", dialog.FindControl<TextBlock>("MessageText")!.Text);
            Assert.False(dialog.FindControl<Button>("ReplaceButton")!.IsVisible);
            Assert.False(dialog.FindControl<StackPanel>("PreviewPanel")!.IsVisible);
            Assert.Equal("Close", dialog.FindControl<Button>("CancelButton")!.Content);
            Assert.Null(service.Replaced);
        }
        finally { dialog.Close(); owner.Close(); }
        return true;
    }, CancellationToken.None);

    private static void CaptureReplace(Window window, string name)
    {
        window.UpdateLayout();
        using var frame = window.CaptureRenderedFrame();
        var output = Environment.GetEnvironmentVariable("OPENZA_CONTROL_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(output)) return;
        Directory.CreateDirectory(output);
        frame!.Save(Path.Combine(output, $"replace-tasks-{name}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    private sealed class ReplaceTasksStubService(PersonalCloudReplacePreview preview)
        : StubSetupService(new PersonalCloudProvisioningResult(new Uri("https://example.test/"), "worker", "database", "1.2.3",
            new Uri("https://example.test/#setup=unused"))), IPersonalCloudReplaceTasksService
    {
        public PersonalCloudReplaceBlocker? Blocker { get; init; }
        public PersonalCloudReplacePreview? Replaced { get; private set; }

        public Task<PersonalCloudReplaceBlocker?> GetReplaceTasksBlockerAsync(CancellationToken cancellationToken = default) => Task.FromResult(Blocker);

        public Task<PersonalCloudReplacePreview> PreviewReplaceTasksAsync(CancellationToken cancellationToken = default) =>
            Blocker is { } blocker ? Task.FromException<PersonalCloudReplacePreview>(blocker.ToException()) : Task.FromResult(preview);

        public bool CopySaved { get; private set; }
        public async Task<PersonalCloudReplaceResult> ReplaceTasksAsync(PersonalCloudReplacePreview shown, Func<CancellationToken, Task> saveCopy,
            CancellationToken cancellationToken = default)
        {
            await saveCopy(cancellationToken);
            CopySaved = true;
            Replaced = shown;
            return new PersonalCloudReplaceResult(false, shown);
        }
    }
}
