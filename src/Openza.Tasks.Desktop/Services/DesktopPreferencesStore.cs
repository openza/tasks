using System.Collections.Concurrent;
using System.Text.Json;
using Openza.Tasks.Core.Services;

namespace Openza.Tasks.Desktop.Services;

public sealed class DesktopPreferencesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly ConcurrentDictionary<string, PathState> PathStates = new(StringComparer.Ordinal);
    private readonly string _path;
    private readonly PathState _state;

    public DesktopPreferencesStore(string? path = null)
    {
        _path = Path.GetFullPath(path ?? DesktopDataPaths.SettingsPath);
        _state = PathStates.GetOrAdd(_path, static _ => new PathState());
    }

    public DesktopPreferences Load()
    {
        lock (_state.Gate)
        {
            return Clone(LoadCached());
        }
    }

    public Task SaveAsync(DesktopPreferences preferences)
    {
        lock (_state.Gate)
        {
            SaveCore(preferences);
            _state.Preferences = Clone(preferences);
        }

        return Task.CompletedTask;
    }

    public Task UpdateAsync(Func<DesktopPreferences, DesktopPreferences> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        lock (_state.Gate)
        {
            var preferences = update(Clone(LoadCached()));
            SaveCore(preferences);
            _state.Preferences = Clone(preferences);
        }

        return Task.CompletedTask;
    }

    private DesktopPreferences LoadCached() => _state.Preferences ??= LoadCore();

    private static DesktopPreferences Clone(DesktopPreferences preferences) => preferences with
    {
        ProjectSortSettings = new Dictionary<string, Openza.Tasks.Core.Data.ProjectSortSettings>(
            preferences.ProjectSortSettings ?? new Dictionary<string, Openza.Tasks.Core.Data.ProjectSortSettings>(),
            StringComparer.Ordinal),
        TaskViewSettings = new Dictionary<string, DesktopTaskViewPreferences>(
            preferences.TaskViewSettings ?? new Dictionary<string, DesktopTaskViewPreferences>(),
            StringComparer.Ordinal),
        WindowsContinuityNotices = (preferences.WindowsContinuityNotices ?? []).ToArray(),
    };

    private DesktopPreferences LoadCore()
    {
        PrivateFilePermissions.EnsureFile(_path);
        if (!File.Exists(_path))
        {
            return new DesktopPreferences();
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            return DeserializeExisting(document.RootElement) ?? new DesktopPreferences();
        }
        catch (JsonException)
        {
            return new DesktopPreferences();
        }
    }

    internal static DesktopPreferences? DeserializeExisting(JsonElement settings)
    {
        var preferences = settings.Deserialize<DesktopPreferences>();
        if (preferences is null) return null;
        if (!settings.TryGetProperty(nameof(DesktopPreferences.AutomaticSyncEnabled), out _))
            preferences = preferences with { AutomaticSyncEnabled = true };
        // Releases before the What's new banner never wrote this setting, so a file without it
        // comes from an update, not a fresh install (which writes it as null).
        if (!settings.TryGetProperty(nameof(DesktopPreferences.LastAppVersion), out _))
            preferences = preferences with { LastAppVersion = WhatsNew.LastReleaseWithoutBanner };
        return preferences;
    }

    private void SaveCore(DesktopPreferences preferences)
    {
        var directory = Path.GetDirectoryName(_path) ?? ".";
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(preferences, JsonOptions));
            PrivateFilePermissions.EnsureFile(temporaryPath);
            File.Move(temporaryPath, _path, overwrite: true);
            PrivateFilePermissions.EnsureFile(_path);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private sealed class PathState
    {
        public object Gate { get; } = new();
        public DesktopPreferences? Preferences { get; set; }
    }
}

public sealed record DesktopPreferences
{
    public Dictionary<string, Openza.Tasks.Core.Data.ProjectSortSettings> ProjectSortSettings { get; init; } = new(StringComparer.Ordinal);
    public string Theme { get; init; } = "System";
    public string? SelectedSpaceId { get; init; }
    public bool HasSelectedSpace { get; init; }
    public bool AutomaticSyncEnabled { get; init; }
    public bool AutomaticRestorePointsEnabled { get; init; } = true;
    public bool ShowGetStarted { get; init; } = true;
    /// <summary>Set by pairing with an existing Personal Cloud, cleared when the user is done with the list.</summary>
    public bool ShowSetupChecklist { get; init; }
    public string LastView { get; init; } = "Inbox";
    public string? LastAppVersion { get; init; }
    public string? PendingWhatsNewVersion { get; init; }
    public string? LastWhatsNewVersion { get; init; }
    public double WindowWidth { get; init; } = 1440;
    public double WindowHeight { get; init; } = 800;
    public bool WindowMaximized { get; init; } = true;
    public MicrosoftAccount? MicrosoftToDoAccount { get; init; }
    public MicrosoftAccount? OneDriveAccount { get; init; }
    public bool OneDriveEnabled { get; init; }
    public bool OneDriveEncrypted { get; init; }
    public Dictionary<string, DesktopTaskViewPreferences> TaskViewSettings { get; init; } = new(StringComparer.Ordinal);
    public IReadOnlyList<string> WindowsContinuityNotices { get; init; } = [];
    public bool WindowsCloudRecoveryRequired { get; init; }
    /// <summary>Quick add: a key that adds a task to the Inbox from anywhere. Off until turned on.</summary>
    public bool QuickAddEnabled { get; init; }
    public string QuickAddKey { get; init; } = DefaultQuickAddKey;
    /// <summary>Start Openza by the clock, without its window, when the person signs in. Off until turned on.</summary>
    public bool StartAtSignIn { get; init; }
    /// <summary>One notification at each reminder's time. On until turned off.</summary>
    public bool RemindersEnabled { get; init; } = true;
    public const string DefaultQuickAddKey = "Ctrl+Alt+Space";
}

public sealed record DesktopTaskViewPreferences
{
    public int SortIndex { get; init; }
    public int SortDirectionIndex { get; init; }
    public int GroupIndex { get; init; }
    public int PriorityFilterIndex { get; init; }
    public int RepeatFilterIndex { get; init; }
    public string? LabelFilterId { get; init; }
}
