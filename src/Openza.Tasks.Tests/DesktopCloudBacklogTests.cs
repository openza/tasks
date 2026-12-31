using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.Shell;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

[Collection(nameof(EditorTestCollection))]
public sealed partial class DesktopCloudBacklogTests(EditorTestSession fixture)
{
    private const string Instance = "instance_backlog";
    private const string Device = "device_backlog";

    [Theory]
    [InlineData(1, false, "1 change waiting to upload. Choose Sync now, or turn on automatic sync.")]
    [InlineData(3, false, "3 changes waiting to upload. Choose Sync now, or turn on automatic sync.")]
    [InlineData(3, true, "3 changes waiting to upload. The next automatic sync sends them, or choose Sync now.")]
    public Task Waiting_changes_replace_connected_and_say_what_to_do(int count, bool automaticSync, string expected) => Run(async context =>
    {
        await context.QueueAsync(count);
        await context.StartAsync(automaticSync);
        Assert.Equal("Changes waiting", context.Vm.PersonalCloudStatusText);
        Assert.Equal(expected, context.Vm.CloudChangesWaitingText);
        Assert.True(context.Vm.CanSyncWaitingChanges);
        Assert.Equal(automaticSync, context.Preferences.Load().AutomaticSyncEnabled);
    });

    [Fact]
    public Task Automatic_sync_off_with_changes_waiting_warns_on_the_main_screen() => Run(async context =>
    {
        const string warning = "Automatic sync is off, so your changes are waiting to upload.";
        await context.QueueAsync(2);
        await context.StartAsync(automaticSync: false);
        Assert.True(context.Vm.ShowNeedsYouLine);
        Assert.Equal(warning, context.Vm.NeedsYouLineText);
        Assert.True(context.Vm.FirstNeedsYouProblem!.OpensSettings);

        // Closed once, later edits don't bring the line back; the Sync page still shows the warning.
        context.Vm.HideNeedsYouLine();
        await context.QueueAsync(1, first: 2);
        await context.Vm.RefreshCloudBacklogAsync();
        Assert.False(context.Vm.ShowNeedsYouLine);
        Assert.Contains(context.Vm.SyncProblems, problem => problem.Title == warning);

        context.Vm.SetAutomaticSyncEnabled(true);
        Assert.DoesNotContain(context.Vm.SyncProblems, problem => problem.Title == warning);
        context.Vm.SetAutomaticSyncEnabled(false);
        Assert.True(context.Vm.ShowNeedsYouLine);
    });

    [Fact]
    public Task Automatic_sync_off_with_nothing_waiting_shows_no_warning() => Run(async context =>
    {
        await context.StartAsync(automaticSync: false);
        Assert.False(context.Vm.ShowNeedsYouLine);
        Assert.False(context.Vm.HasSyncProblems);
    });

    [Fact]
    public Task Empty_queue_reads_connected_without_a_waiting_line() => Run(async context =>
    {
        await context.StartAsync();
        Assert.Equal("Connected", context.Vm.PersonalCloudStatusText);
        Assert.False(context.Vm.HasCloudChangesWaitingText);
        Assert.False(context.Vm.CanSyncWaitingChanges);
        Assert.False(context.Vm.HasProviderRequestsWaiting);
    });

    [Fact]
    public Task Changes_held_for_a_cloud_update_do_not_suggest_another_sync() => Run(async context =>
    {
        await context.QueueAsync(2);
        await context.ExecuteAsync("UPDATE personal_cloud_outbox SET device_sequence=NULL");
        await context.StartAsync();
        Assert.Equal("Changes waiting", context.Vm.PersonalCloudStatusText);
        Assert.Equal("2 changes waiting for a Personal Cloud update. Choose Manage Personal Cloud to update it.", context.Vm.CloudChangesWaitingText);
        Assert.False(context.Vm.CanSyncWaitingChanges);
    });

    [Fact]
    public Task Provider_requests_are_counted_for_each_app() => Run(async context =>
    {
        await context.AddProviderRequestAsync("todoist-1", IntegrationIds.Todoist, "pending_desktop");
        await context.AddProviderRequestAsync("todoist-2", IntegrationIds.Todoist, "pending_desktop");
        await context.AddProviderRequestAsync("todoist-3", IntegrationIds.Todoist, "confirmed");
        await context.AddProviderRequestAsync("microsoft-1", IntegrationIds.MicrosoftToDo, "pending_desktop");
        await context.StartAsync();
        Assert.Equal(string.Join(Environment.NewLine,
            "2 changes waiting for Todoist. They are sent when a computer connected to Todoist syncs.",
            "1 change waiting for Microsoft To Do. It is sent when a computer connected to Microsoft To Do syncs."),
            context.Vm.ProviderRequestsWaitingText);
        // Provider delivery is separate from uploading to Personal Cloud.
        Assert.Equal("Connected", context.Vm.PersonalCloudStatusText);
    });

    [Fact]
    public Task Pairing_says_that_automatic_sync_is_off_without_changing_it() => Run(async context =>
    {
        await context.StartAsync();
        Assert.False(context.Vm.HasAutomaticSyncOffText);
        Assert.NotNull(await context.Vm.PairExistingPersonalCloudAsync("https://backlog.example.test/", "synthetic-pair-code-1234567890", false));
        Assert.Equal("Connected", context.Vm.PersonalCloudStatusText);
        Assert.Equal("This computer is connected with backlog.example.test.", context.Vm.PersonalCloudSummaryText);
        Assert.Contains("Automatic sync is off", context.Vm.AutomaticSyncOffText);
        Assert.False(context.Preferences.Load().AutomaticSyncEnabled);
        context.Vm.SetAutomaticSyncEnabled(true);
        Assert.False(context.Vm.HasAutomaticSyncOffText);
    }, paired: false);

    [Fact]
    public Task The_automatic_sync_switch_saves_the_choice_and_the_main_screen_warns_while_off() => Run(async context =>
    {
        await context.QueueAsync(4);
        var window = new MainWindow(context.Vm) { Width = 1200, Height = 800 };
        try
        {
            window.Show();
            await Until(() => context.Vm.SelectedNavigation is not null && !context.Vm.IsBusy);
            await Until(() => window.FindControl<Border>("NeedsYouLine")!.IsVisible);
            Capture(window, "automatic-sync-off-warning");
            var toggle = window.FindControl<ToggleSwitch>("AutomaticSyncToggle")!;
            context.Service.OnSync = () => Task.CompletedTask;
            toggle.IsChecked = true;
            await Until(() => context.Preferences.Load().AutomaticSyncEnabled);
            Assert.True(new DesktopPreferencesStore(context.SettingsPath).Load().AutomaticSyncEnabled);
            Assert.False(window.FindControl<Border>("NeedsYouLine")!.IsVisible);
            await Until(() => context.Service.SyncCalls > 0 && !context.Vm.IsBusy);
            toggle.IsChecked = false;
            await Until(() => !context.Preferences.Load().AutomaticSyncEnabled);
        }
        finally { window.Close(); await Task.Delay(100); }
    });

    [Fact]
    public Task Settings_and_sync_pages_show_the_waiting_lines_and_sync_now_runs_a_sync() => Run(async context =>
    {
        await context.QueueAsync(4);
        await context.AddProviderRequestAsync("todoist-1", IntegrationIds.Todoist, "pending_desktop");
        var window = new MainWindow(context.Vm) { Width = 1200, Height = 1000 };
        try
        {
            window.Show();
            await Until(() => context.Vm.SelectedNavigation is not null && !context.Vm.IsBusy);
            Click(window, "Settings");
            var button = window.FindControl<Button>("SyncWaitingChangesButton")!;
            await Until(() => button.IsVisible);
            Assert.StartsWith("4 changes waiting to upload.", window.FindControl<TextBlock>("CloudChangesWaitingLine")!.Text);
            Assert.True(window.FindControl<TextBlock>("CloudProviderRequestsLine")!.IsVisible);
            Assert.True(window.FindControl<TextBlock>("CloudAutomaticSyncOffLine")!.IsVisible);
            Capture(window, "settings-waiting");
            context.Service.OnSync = () => context.ExecuteAsync("UPDATE personal_cloud_outbox SET acknowledged_at=1");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => context.Service.SyncCalls > 0 && !context.Vm.IsBusy && !button.IsVisible);
            Assert.Equal("Connected", context.Vm.PersonalCloudStatusText);
            Assert.Equal("Sync complete", context.Vm.SyncNotice);
            Click(window, "Sync");
            await Until(() => window.FindControl<ScrollViewer>("SyncWorkspace")!.IsVisible);
            Assert.StartsWith("1 change waiting for Todoist.", window.FindControl<TextBlock>("SyncProviderRequestsLine")!.Text);
            Assert.False(window.FindControl<TextBlock>("SyncChangesWaitingLine")!.IsVisible);
            Capture(window, "sync-waiting");
        }
        finally { window.Close(); await Task.Delay(100); }
    });

    private static void Click(Window window, string navigation) => window.GetVisualDescendants().OfType<Button>().First(button =>
        button.Classes.Contains("nav-command") && button.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == navigation))
        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task Until(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(10, deadline.Token);
    }

    private static void Capture(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("OPENZA_CLOUD_UI_SCREENSHOT_DIR") is not { Length: > 0 } directory) return;
        window.UpdateLayout();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        Directory.CreateDirectory(directory);
        frame.Save(Path.Combine(directory, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    private Task Run(Func<Context, Task> test, bool paired = true) => fixture.Session.Dispatch(async () =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "openza-cloud-backlog", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var context = new Context(directory, paired);
            await context.Store.InitializeAsync();
            await context.Preferences.SaveAsync(new() { AutomaticRestorePointsEnabled = false, ShowGetStarted = false });
            await test(context);
        }
        finally { TestDirectory.Delete(directory); }
        return true;
    }, CancellationToken.None);

    private sealed partial class Context
    {
        private readonly string _databasePath;
        private readonly string _settingsPath;
        public Context(string directory, bool paired)
        {
            _databasePath = Path.Combine(directory, "tasks.db");
            _settingsPath = Path.Combine(directory, "settings.json");
            Store = new(_databasePath);
            Preferences = new(_settingsPath);
            Service = new(paired);
            Vm = Restart();
        }

        public MainWindowViewModel Restart() =>
            new(Store, Credentials, preferencesStore: Preferences, personalCloudSetup: Service);

        /// <summary>A folder where the settings file belongs: what was read stays, and every save fails.</summary>
        public void BlockSettingsSaves()
        {
            Preferences.Load();
            File.Delete(_settingsPath);
            Directory.CreateDirectory(_settingsPath);
        }

        public string SettingsPath => _settingsPath;
        public InMemoryCredentialStore Credentials { get; } = new();
        public SqliteTaskStore Store { get; }
        public DesktopPreferencesStore Preferences { get; }
        public PairedService Service { get; }
        public MainWindowViewModel Vm { get; }

        public async Task StartAsync(bool automaticSync = false)
        {
            await Preferences.UpdateAsync(value => value with { AutomaticSyncEnabled = automaticSync });
            await Vm.InitializeAsync();
            await Vm.RunDeferredStartupAsync();
        }

        /// <summary>The upload was refused: the changes leave the queue and exist only on this computer.</summary>
        public Task ParkQueuedChangesAsync() => ExecuteAsync("""
            INSERT INTO personal_cloud_task_conflicts(mutation_id,instance_id,device_id,entity_id,device_sequence,canonical_json,rejection_code)
              SELECT mutation_id,instance_id,device_id,entity_id,device_sequence,canonical_json,'version_conflict' FROM personal_cloud_outbox;
            DELETE FROM personal_cloud_outbox;
            """);

        public async Task QueueAsync(int count, int first = 0)
        {
            for (var index = first; index < first + count; index++)
                await Store.CreateTaskWithPersonalCloudIntentAsync(
                    new() { Id = $"local_waiting_{index:D8}", Title = "Synthetic", SpaceId = SpaceIds.Default }, Instance, Device);
        }

        public Task AddProviderRequestAsync(string taskId, string app, string state) => ExecuteAsync("""
            INSERT INTO personal_cloud_provider_sources(instance_id,task_id,source_json)
              VALUES($instance,$task,$source);
            INSERT INTO personal_cloud_provider_commands(instance_id,task_id,requested_seq,command,state)
              VALUES($instance,$task,(SELECT COUNT(*)+1 FROM personal_cloud_provider_commands),'complete',$state);
            """, ("$instance", Instance), ("$task", taskId), ("$state", state),
            ("$source", PersonalCloudK0Codec.Serialize(PersonalCloudK0Mapper.CreateSafeSourceDescriptor(new()
            {
                Id = taskId, Title = "Synthetic source", SourceIntegrationId = app, SourceExternalId = taskId,
            })!)));

        public Task AddAttemptAsync(string taskId, string state) => ExecuteAsync("""
            INSERT INTO personal_cloud_provider_attempts(claim_id,instance_id,task_id,requested_seq,device_id,account_binding,command,source_json,state)
              SELECT 'claim-'||$task,c.instance_id,c.task_id,c.requested_seq,$device,'synthetic','complete',s.source_json,$state
              FROM personal_cloud_provider_commands c JOIN personal_cloud_provider_sources s ON s.task_id=c.task_id WHERE c.task_id=$task
            """, ("$task", taskId), ("$device", Device), ("$state", state));

        public async Task ExecuteAsync(string sql, params (string Name, string Value)[] parameters)
        {
            await using var connection = new SqliteConnection($"Data Source={_databasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class PairedService(bool paired) : IPersonalCloudSetupService, IPersonalCloudDispatchStatusService
    {
        private static PersonalCloudConnectionProfile Profile => new()
        {
            ServiceOrigin = new("https://backlog.example.test/"), InstanceId = Instance, DeviceId = Device,
            ArtifactVersion = "synthetic", ConnectedAt = DateTimeOffset.UtcNow,
        };
        public bool IsConfigured => true;
        public PersonalCloudConnectionProfile? CurrentConnection { get; private set; } = paired ? Profile : null;
        public int SyncCalls { get; private set; }
        public PersonalCloudDispatchStatus? Pause { get; set; }
        public Task<PersonalCloudDispatchStatus?> GetDispatchStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Pause is { ResumeAt: { } resume } && resume > DateTimeOffset.UtcNow ? Pause : null);
        public Func<Task>? OnSync { get; set; }
        public Func<Task>? OnPair { get; set; }

        public async Task<PersonalCloudSyncResult> SyncAsync(CancellationToken cancellationToken = default)
        {
            SyncCalls++;
            if (OnSync is not null) await OnSync();
            return new(0, 0, 7);
        }

        public async Task<PersonalCloudConnectionProfile> PairExistingAsync(Uri serviceOrigin, string grant, string deviceName,
            bool providerBridge, CancellationToken cancellationToken = default)
        {
            if (OnPair is not null) await OnPair();
            return CurrentConnection = Profile;
        }

        public Task OpenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) { CurrentConnection = null; return Task.CompletedTask; }
        public Task RemoveAsync(CancellationToken cancellationToken = default) { CurrentConnection = null; return Task.CompletedTask; }
        public Task<CloudflareD1Export> ExportAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PersonalCloudUpgradeResult> UpgradeAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PersonalCloudProvisioningResult> ConnectAsync(CancellationToken cancellationToken = default,
            IProgress<PersonalCloudSetupProgress>? progress = null) => throw new NotSupportedException();
    }
}
