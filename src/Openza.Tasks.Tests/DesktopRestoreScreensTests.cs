using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Services;
using Openza.Tasks.Core.Sync;
using Openza.Tasks.Desktop.Dialogs;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.Shell;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

/// <summary>Shows the restore screens with made-up data. Set OPENZA_RESTORE_UI_SCREENSHOT_DIR to save pictures of them.</summary>
[Collection(nameof(EditorTestCollection))]
public sealed class DesktopRestoreScreensTests(EditorTestSession fixture)
{
    [Fact]
    public Task Restore_window_shows_what_to_do_next() => fixture.Session.Dispatch(() =>
    {
        using var cancellation = new CancellationTokenSource();
        var window = new RestoreProgressWindow(fromOneDrive: false, cancellation);
        window.Show();
        try
        {
            var result = new RestoreResult(true, 2, 1, "Todoist", SafetyPointCreated: true, WaitingAppChangeCount: 2, UnsendableAppChangeCount: 1);
            window.Finish(true, result);
            window.UpdateLayout();

            Assert.Equal(4, result.NoticeParagraphs.Count);
            Assert.Contains("Backup restored. " + string.Join("\n\n", result.NoticeParagraphs), Texts(window));
            Assert.DoesNotContain(Texts(window), text => text?.Contains("openza sync", StringComparison.Ordinal) == true);
            Save(window, "restore-window.png");
        }
        finally { window.Close(); }
        return true;
    }, CancellationToken.None);

    [Theory]
    [InlineData(0, 0, 0, 0, 2)]
    [InlineData(1, 0, 0, 0, 3)]
    [InlineData(0, 1, 0, 0, 3)]
    [InlineData(0, 0, 1, 0, 3)]
    [InlineData(0, 0, 0, 1, 3)]
    [InlineData(1, 1, 1, 1, 4)]
    public void Restore_message_leaves_out_paragraphs_that_do_not_apply(int items, int deletions, int restores, int waiting, int paragraphs)
    {
        var result = new RestoreResult(true, items, deletions, "Todoist", WaitingAppChangeCount: waiting, UnsentCloudRestoreCount: restores);

        Assert.Equal(paragraphs, result.NoticeParagraphs.Count);
        Assert.All(result.NoticeParagraphs, text => Assert.Equal(text.Trim(), text));
        Assert.Equal(string.Join(" ", result.NoticeParagraphs), result.Notice);
        Assert.Empty(new RestoreResult().NoticeParagraphs);
    }

    [Fact]
    public Task Kept_changes_say_whether_they_can_be_sent() => fixture.Session.Dispatch(async () =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "openza-restore-screens", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        MainWindow? window = null;
        try
        {
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            await store.InitializeAsync();
            await store.SetIntegrationConfiguredAsync(IntegrationIds.Todoist, true);
            await store.UpsertProviderSourceItemAsync(new()
            {
                Id = "source_example", IntegrationId = IntegrationIds.Todoist, ProviderConnectionId = "todoist_default",
                ExternalId = "remote_example", ProviderTaskId = "remote_example", Title = "Water the plants",
            });
            var linked = (await store.AdoptProviderSourceItemAsync("source_example"))!;
            await store.UpsertTaskAsync(new TaskItem { Id = "task_unlinked", Title = "Book the meeting room" });
            var title = new PendingTaskTitleUpdate
            {
                Id = "title_example", TaskId = linked.Id, Provider = IntegrationIds.Todoist, ProviderTaskId = "remote_example",
                Title = linked.Title, RetryCount = TaskSyncEngine.MaxProviderWriteAttempts,
            };
            await store.QueueTaskTitleUpdateAsync(title);
            Assert.True(await store.MovePendingTaskTitleUpdateToFailedAsync(title, RestoredProviderWrites.Marker, DateTimeOffset.UtcNow));
            var completion = new PendingCompletion
            {
                Id = "completion_example", TaskId = "task_unlinked", Provider = IntegrationIds.Todoist, ProviderTaskId = "remote_missing",
                Completed = true, RetryCount = TaskSyncEngine.MaxProviderWriteAttempts,
            };
            await store.QueueCompletionAsync(completion);
            Assert.True(await store.MovePendingCompletionToFailedAsync(completion, RestoredProviderWrites.Marker, DateTimeOffset.UtcNow));

            var preferences = new DesktopPreferencesStore(Path.Combine(directory, "settings.json"));
            await preferences.SaveAsync(new() { ShowGetStarted = false, AutomaticSyncEnabled = false, AutomaticRestorePointsEnabled = false });
            var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
            window = new MainWindow(viewModel) { Width = 1100, Height = 800 };
            window.Show();
            window.FindControl<Button>("SyncNavigationButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var workspace = window.FindControl<ScrollViewer>("SyncWorkspace")!;
            for (var attempt = 0; attempt < 400 && !(workspace.IsVisible && viewModel.FailedProviderWrites.Count == 2 && !viewModel.IsBusy); attempt++)
                await Task.Delay(25);
            window.UpdateLayout();

            var texts = Texts(workspace);
            Assert.Contains("Not sent (from a restored backup): Change the title to \"Water the plants\". Send it to Todoist, or discard it.", texts);
            Assert.Contains("Not sent (from a restored backup): Mark as completed. The task is not linked to Todoist, so this change can't be sent. Update Todoist yourself if needed, then discard it.", texts);
            workspace.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text == "Changes not sent to connected apps").BringIntoView();
            window.UpdateLayout();
            Save(window, "send-or-discard.png");
            // The change that can't be sent offers only Discard.
            Assert.Equal(["Discard completion for Book the meeting room", "Discard title change for Water the plants", "Send title change for Water the plants"], ButtonNames(workspace));

            // Editing the title makes the waiting change out of date; setting it back makes it sendable again.
            foreach (var (edited, canSend) in new[] { ("Water the garden", false), ("Water the plants", true) })
            {
                await store.UpsertTaskAsync((await store.GetTaskAsync(linked.Id))! with { Title = edited });
                for (var attempt = 0; attempt < 400 && viewModel.FailedProviderWrites.Any(write => write.CanSend) != canSend; attempt++)
                    await Task.Delay(25);
                window.UpdateLayout();
                Assert.Equal(canSend ? 3 : 2, ButtonNames(workspace).Count);
            }
        }
        finally { window?.Close(); await Task.Delay(100); TestDirectory.Delete(directory); }
        return true;
    }, CancellationToken.None);

    private static List<string?> ButtonNames(Avalonia.Visual root) =>
        root.GetVisualDescendants().OfType<Button>().Where(button => button.Content is "Send" or "Discard" && button.IsEffectivelyVisible)
            .Select(Avalonia.Automation.AutomationProperties.GetName).Order(StringComparer.Ordinal).ToList();

    private static List<string?> Texts(Avalonia.Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).ToList();

    private static void Save(Window window, string name)
    {
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("OPENZA_RESTORE_UI_SCREENSHOT_DIR") is not { Length: > 0 } output) return;
        Directory.CreateDirectory(output);
        frame.Save(Path.Combine(output, name), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }
}
