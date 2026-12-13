using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.Shell;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

[Collection(nameof(EditorTestCollection))]
public sealed class DesktopWhatsNewTests(EditorTestSession fixture)
{
    [Theory]
    [InlineData(null, "1.8.0", null, false)]
    [InlineData("1.8.0", "1.8.1", null, false)]
    [InlineData("1.7.9", "1.8.0", null, true)]
    [InlineData("1.7.9", "1.8.1", null, true)]
    [InlineData("1.9.9", "2.0.0", null, true)]
    [InlineData("1.8.0", "1.8.0", "1.8.0", false)]
    [InlineData("1.7.9", "1.8.0", "1.8.0", false)]
    [InlineData("1.8.0", "1.7.9", null, false)]
    [InlineData("unknown", "1.8.0", null, false)]
    public void Only_unseen_major_and_minor_updates_show(string? previous, string current, string? shown, bool expected)
    {
        var update = WhatsNew.GetUpdate(current, new() { LastAppVersion = previous, LastWhatsNewVersion = shown });
        Assert.Equal(expected ? Version.Parse(current) : null, update);
    }

    [Fact]
    public Task Startup_notice_takes_priority_and_banner_is_keyboard_dismissible_and_recorded() =>
        fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "openza-whats-new", Guid.NewGuid().ToString("N"));
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            var preferences = new DesktopPreferencesStore(Path.Combine(directory, "settings.json"));
            await preferences.SaveAsync(new()
            {
                LastAppVersion = "0.0.0",
                WindowsContinuityNotices = ["Reconnect Todoist in Settings."],
                AutomaticSyncEnabled = false,
                AutomaticRestorePointsEnabled = false,
                ShowGetStarted = false,
            });
            var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
            var window = new MainWindow(vm);
            try
            {
                window.Show();
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (preferences.Load().LastAppVersion != vm.AppVersion && DateTime.UtcNow < deadline)
                    await Task.Delay(10);

                Assert.Equal(vm.AppVersion, preferences.Load().LastAppVersion);
                Assert.True(vm.IsStatusMessagePersistent);
                var banner = window.FindControl<Border>("WhatsNewBanner")!;
                Assert.False(banner.IsVisible);
                Assert.Null(preferences.Load().LastWhatsNewVersion);

                var notification = window.FindControl<Border>("StatusOverlay")!;
                notification.GetLogicalDescendants().OfType<Button>().Single()
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(banner.IsVisible);
                Assert.Equal(vm.AppVersion, preferences.Load().LastWhatsNewVersion);
                Assert.Equal(vm.ReleaseNotesUrl, window.FindControl<HyperlinkButton>("BannerWhatsNewLink")!.Tag);

                var dismiss = window.FindControl<Button>("DismissWhatsNewButton")!;
                Assert.Equal("Dismiss update notification", AutomationProperties.GetName(dismiss));
                Assert.True(dismiss.IsTabStop);
                Assert.True(dismiss.Focus());
                window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
                Assert.False(banner.IsVisible);
                Assert.Equal(vm.AppVersion, preferences.Load().LastWhatsNewVersion);
            }
            finally
            {
                window.Close();
                await Task.Delay(100);
                TestDirectory.Delete(directory);
            }

            return true;
        }, CancellationToken.None);
}
