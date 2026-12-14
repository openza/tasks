using Openza.Tasks.Desktop.Services;

namespace Openza.Tasks.Tests;

public sealed class DesktopAutomaticSyncPreferencesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "openza-sync-preferences", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(null, false)]
    [InlineData("{}", true)]
    [InlineData("{\"AutomaticSyncEnabled\":true}", true)]
    [InlineData("{\"AutomaticSyncEnabled\":false}", false)]
    public async Task Fresh_and_existing_profiles_keep_their_effective_automatic_sync_preference(string? settings, bool expected)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "settings.json");
        if (settings is not null) await File.WriteAllTextAsync(path, settings);
        var preferences = new DesktopPreferencesStore(path);

        Assert.Equal(expected, preferences.Load().AutomaticSyncEnabled);
        await preferences.UpdateAsync(value => value with { LastAppVersion = "1.8.0" });
        using var saved = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal(expected, saved.RootElement.GetProperty(nameof(DesktopPreferences.AutomaticSyncEnabled)).GetBoolean());
    }

    public void Dispose() => TestDirectory.Delete(_directory);
}
