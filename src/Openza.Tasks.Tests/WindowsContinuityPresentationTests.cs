using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Headless;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.Services.Continuity;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

[Collection(nameof(EditorTestCollection))]
public sealed class WindowsContinuityPresentationTests(EditorTestSession fixture)
{
    private static StackPanel Failure(Window window) => Assert.IsType<StackPanel>(Assert.IsType<ScrollViewer>(window.Content).Content);
    private static string Message(Window window) => Assert.IsType<TextBlock>(Failure(window).Children[0]).Text!;
    private static string? Details(Window window) => Assert.IsType<Openza.Tasks.Desktop.Views.TechnicalDetails>(Failure(window).Children[1]).Details;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Access_failure_surfaces_retry_without_private_exception_or_repair_instruction(bool com, bool wrapped)
    {
        await fixture.Session.Dispatch(() =>
        {
            Exception error = com ? new System.Runtime.InteropServices.COMException("synthetic-private-vault-detail")
                : new UnauthorizedAccessException("synthetic-private-file-detail");
            if (wrapped) error = new TypeInitializationException("synthetic", error);
            var window = WindowsContinuityHost.CreateFailureWindow(error);
            window.Show();
            var text = Message(window);
            Assert.Contains("Restart your computer and try again", text);
            Assert.Contains("Nothing was deleted", text);
            Assert.DoesNotContain("synthetic-private", text);
            Assert.Null(Details(window));
            window.Close();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Initial_failure_window_shows_safe_reason_without_raw_exception_or_alternate_profile()
    {
        await fixture.Session.Dispatch(() =>
        {
            var unexpected = WindowsContinuityHost.CreateFailureWindow(new IOException("synthetic-private-exception-detail"));
            unexpected.Show();
            var text = Message(unexpected);
            Assert.Contains("Nothing was deleted", text);
            Assert.DoesNotContain("synthetic-private-exception-detail", text);
            unexpected.Close();
            var known = WindowsContinuityHost.CreateFailureWindow(new TypeInitializationException("synthetic", new WindowsContinuityException("Synthetic source still owns Dev registration.")));
            known.Show();
            Assert.Contains("Nothing was deleted", Message(known));
            Assert.Equal("Synthetic source still owns Dev registration.", Details(known));
            known.Close();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Completed_cloud_recovery_displays_notice_keeps_settings_access_and_blocks_sync()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"openza-continuity-ui-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var preferences = new DesktopPreferencesStore(Path.Combine(root, "settings.json"));
            const string notice = "Synthetic recovery: local tasks and pending work are retained. Open Settings.";
            await preferences.SaveAsync(new()
            {
                WindowsCloudRecoveryRequired = true, WindowsContinuityNotices = [notice],
                AutomaticSyncEnabled = false, AutomaticRestorePointsEnabled = false,
            });
            var vm = new MainWindowViewModel(new SqliteTaskStore(Path.Combine(root, "tasks.db")), new InMemoryCredentialStore(), preferencesStore: preferences);
            var window = new Openza.Tasks.Desktop.Shell.MainWindow(vm);
            try
            {
                window.Show();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (vm.SelectedNavigation is null || vm.IsBusy || !vm.StatusMessage.Contains("Synthetic recovery", StringComparison.Ordinal))
                    await Task.Delay(10, deadline.Token);
                var settings = window.FindControl<Button>("SettingsNavigationButton")!;
                Assert.True(settings.IsEnabled);
                settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                while (!window.FindControl<ScrollViewer>("SettingsWorkspace")!.IsVisible) await Task.Delay(10, deadline.Token);
                await vm.RunTodoistSyncAsync();
                Assert.Contains("sync is paused", vm.StatusMessage);
                Assert.True(preferences.Load().WindowsCloudRecoveryRequired);
            }
            finally { window.Close(); await Task.Delay(100); TestDirectory.Delete(root); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task The_move_note_shrinks_as_things_are_turned_on_and_closing_it_keeps_it_closed()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"openza-continuity-ui-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var preferences = new DesktopPreferencesStore(Path.Combine(root, "settings.json"));
            await preferences.SaveAsync(new()
            {
                AutomaticRestorePointsEnabled = false, OneDriveAccount = new("account-test", "test@example.invalid"),
                WindowsContinuityNotices = ["Windows transition: automatic sync and OneDrive upload start disabled."],
            });
            var store = new SqliteTaskStore(Path.Combine(root, "tasks.db"));
            await store.InitializeAsync();
            await store.SetIntegrationConfiguredAsync(IntegrationIds.Todoist, true);
            var credentials = new InMemoryCredentialStore();
            await credentials.SaveAsync("todoist-token", "synthetic-token");
            await credentials.SaveAsync("microsoft-backup-msal-cache", "synthetic-cache");
            var vm = new MainWindowViewModel(store, credentials, preferencesStore: preferences);
            try
            {
                await vm.ShowWindowsMoveNoticeAsync();
                Assert.Contains("automatic sync and OneDrive backup were paused", vm.StatusMessage);
                vm.SetAutomaticSyncEnabled(true);
                await vm.ShowWindowsMoveNoticeAsync(onlyUpdate: true);
                Assert.Contains("OneDrive backup was paused", vm.StatusMessage);
                Assert.Equal([WindowsMoveNotice.Backup], preferences.Load().WindowsContinuityNotices);
                await vm.ForgetWindowsMoveNoticeAsync();
                vm.DismissStatusMessage();
                Assert.Empty(preferences.Load().WindowsContinuityNotices);
                await vm.ShowWindowsMoveNoticeAsync();
                Assert.Equal(string.Empty, vm.StatusMessage);
            }
            finally { TestDirectory.Delete(root); }
            return true;
        }, CancellationToken.None);
    }
}
