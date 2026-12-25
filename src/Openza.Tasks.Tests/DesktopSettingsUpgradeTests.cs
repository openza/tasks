using Openza.Tasks.Desktop.Services;

namespace Openza.Tasks.Tests;

/// <summary>Settings written by the Microsoft Store release (1.4.0.0) open unchanged in this one.</summary>
public sealed class DesktopSettingsUpgradeTests
{
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Settings", "settings-store-1.4.0.json");

    [Fact]
    public void Settings_from_the_store_release_keep_every_value()
    {
        var preferences = LoadCopy(File.ReadAllText(Fixture));

        Assert.Equal("Dark", preferences.Theme);
        Assert.Equal("NextActions", preferences.LastView);
        Assert.Equal("space_default", preferences.SelectedSpaceId);
        Assert.True(preferences.HasSelectedSpace);
        Assert.True(preferences.AutomaticSyncEnabled);
        Assert.False(preferences.AutomaticRestorePointsEnabled);
        Assert.False(preferences.ShowGetStarted);
        Assert.False(preferences.WindowMaximized);
        Assert.Equal(1300, preferences.WindowWidth);
        Assert.Equal(820, preferences.WindowHeight);
        Assert.False(preferences.OneDriveEnabled);
        Assert.False(preferences.WindowsCloudRecoveryRequired);
        Assert.Empty(preferences.WindowsContinuityNotices);
        var view = Assert.Single(preferences.TaskViewSettings);
        Assert.Equal("space_default|next|all", view.Key);
        Assert.Equal(new DesktopTaskViewPreferences { SortIndex = 3, GroupIndex = 2 }, view.Value);
    }

    [Fact]
    public void Updating_from_the_store_release_shows_whats_new()
    {
        var preferences = LoadCopy(File.ReadAllText(Fixture));

        Assert.Equal(WhatsNew.LastReleaseWithoutBanner, preferences.LastAppVersion);
        Assert.Equal(Version.Parse("1.9.0"), WhatsNew.GetUpdate("1.9.0", preferences));
    }

    [Fact]
    public async Task A_fresh_install_does_not_show_whats_new()
    {
        var directory = Path.Combine(Path.GetTempPath(), "openza-settings-upgrade", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "settings.json");
        try
        {
            var store = new DesktopPreferencesStore(path);
            Assert.Null(store.Load().LastAppVersion);
            await store.SaveAsync(new DesktopPreferences { Theme = "Light" });

            var reloaded = new DesktopPreferencesStore(path).Load();
            Assert.Null(reloaded.LastAppVersion);
            Assert.Null(WhatsNew.GetUpdate("1.9.0", reloaded));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static DesktopPreferences LoadCopy(string json)
    {
        var directory = Path.Combine(Path.GetTempPath(), "openza-settings-upgrade", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "settings.json");
        try
        {
            File.WriteAllText(path, json);
            return new DesktopPreferencesStore(path).Load();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
