using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Services;
using Openza.Tasks.Desktop.Dialogs;
using Openza.Tasks.Desktop.Shell;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

public sealed partial class DesktopControlBehaviorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Get_started_opens_the_shared_restore_list(bool connected) => Run(async context =>
    {
        var directory = Path.GetDirectoryName(context.Store.DatabasePath)!;
        var store = new SqliteTaskStore(Path.Combine(directory, "empty.db"));
        var preferences = new Openza.Tasks.Desktop.Services.DesktopPreferencesStore(Path.Combine(directory, "onboarding.json"));
        await preferences.SaveAsync(new()
        {
            ShowGetStarted = true,
            AutomaticRestorePointsEnabled = false,
            OneDriveAccount = connected ? new("synthetic-account", "synthetic-user") : null,
        });
        var provider = new ControlBackupProvider();
        provider.Seed(new() { BackupId = "onboarding", AppFlavor = Openza.Tasks.Desktop.Services.DesktopDataPaths.Runtime.Channel.ToString().ToLowerInvariant() });
        var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences, cloudService: new CloudBackupService(provider));
        var window = new MainWindow(vm) { Width = 1150, Height = 800 };
        window.Show(context.Window);
        try
        {
            var getStarted = window.FindControl<Border>("GetStartedPanel")!;
            await Until(() => getStarted.IsVisible && vm.IsGetStartedVisible && !vm.IsBusy);
            Click(getStarted, "Restore from a backup");
            var settings = window.FindControl<ScrollViewer>("SettingsWorkspace")!;
            await Until(() => settings.IsVisible && settings.Offset.Y > 0);
            Assert.True(window.FindControl<ListBox>("RestoreBackupList")!.IsVisible);
            Assert.True(FindButton(settings, "Restore from file").IsVisible);
            Assert.Equal(!connected, FindButton(settings, "Connect OneDrive").IsVisible);
            if (connected) await Until(() => vm.RestoreBackups.Any(row => row.Cloud?.BackupId == "onboarding"));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Canceling_OneDrive_download_removes_partial_payload_and_does_not_restore() => Run(async context =>
    {
        var directory = Path.GetDirectoryName(context.Store.DatabasePath)!;
        var backup = new BackupService(context.Store.DatabasePath, Path.Combine(directory, "restore"));
        await context.Preferences.UpdateAsync(value => value with { OneDriveAccount = new("synthetic-account", "synthetic-user") });
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ControlBackupProvider(download: async (path, token) =>
        {
            await File.WriteAllTextAsync(path, "partial backup", token);
            started.SetResult(path);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        provider.Seed(new()
        {
            BackupId = "partial",
            AppFlavor = Openza.Tasks.Desktop.Services.DesktopDataPaths.Runtime.Channel.ToString().ToLowerInvariant(),
            CloudPath = "partial.db.gz",
        });
        var vm = new MainWindowViewModel(context.Store, new InMemoryCredentialStore(), preferencesStore: context.Preferences,
            cloudService: new CloudBackupService(provider), backupService: backup);
        var window = new MainWindow(vm) { Width = 1150, Height = 800 };
        window.Show(context.Window);
        try
        {
            await Until(() => vm.StatusMessage.StartsWith("Local data") && !vm.IsBusy);
            window.FindControl<Button>("SettingsNavigationButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var settings = window.FindControl<ScrollViewer>("SettingsWorkspace")!;
            await Until(() => settings.IsVisible); window.UpdateLayout();
            await window.ShowSettingsSectionAsync("BackupAndRestore");
            Click(settings, "Refresh");
            await Until(() => vm.SelectedRestoreBackup?.Cloud is not null);
            Click(settings, "Restore selected");
            await Until(() => window.OwnedWindows.OfType<ConfirmWindow>().Any());
            Click(window.OwnedWindows.OfType<ConfirmWindow>().Single(), "Restore");
            var path = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(File.Exists(path));
            var progress = Assert.Single(window.OwnedWindows.OfType<RestoreProgressWindow>());
            Assert.Contains(progress.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "In progress: Downloading backup");
            Click(progress, "Cancel download");
            await Until(() => !window.OwnedWindows.OfType<RestoreProgressWindow>().Any());
            Assert.Contains("Your data was not changed", vm.CloudStatus);
            Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
            Assert.Equal("Control test 0", (await context.Store.GetTaskAsync("task-0"))!.Title);
            Assert.Empty(backup.ListBackupInfo());
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Settings_does_not_contact_OneDrive_while_backup_is_off() => Run(async context =>
    {
        await context.Preferences.UpdateAsync(value => value with { OneDriveAccount = new("synthetic-account", "synthetic-user") });
        // As with a missing token cache, every OneDrive request fails with a sign-in error.
        var provider = new ControlBackupProvider(Task.FromException(new InvalidOperationException("Sign in to your Microsoft account again.")));
        var vm = new MainWindowViewModel(context.Store, new InMemoryCredentialStore(), preferencesStore: context.Preferences,
            cloudService: new CloudBackupService(provider));
        var window = new MainWindow(vm) { Width = 1150, Height = 800 };
        window.Show(context.Window);
        try
        {
            await Until(() => vm.StatusMessage.StartsWith("Local data") && !vm.IsBusy);
            window.FindControl<Button>("SettingsNavigationButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var settings = window.FindControl<ScrollViewer>("SettingsWorkspace")!;
            await Until(() => settings.IsVisible && vm.CloudStatus.StartsWith("OneDrive backup is off.")); window.UpdateLayout();
            Assert.DoesNotContain("Couldn't load", vm.StatusMessage);
            Assert.Equal("Not checked yet", vm.OneDriveLastCheckedText);
            Assert.True(FindButton(settings, "Sign in to OneDrive").IsVisible);

            await window.ShowSettingsSectionAsync("BackupAndRestore");
            Click(settings, "Refresh");
            await Until(() => vm.CloudStatus.StartsWith("Couldn't load OneDrive backups"));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Opening_Settings_shows_a_OneDrive_sign_in_error_in_its_card_without_covering_the_list() => Run(async context =>
    {
        await context.Preferences.UpdateAsync(value => value with
        {
            AutomaticSyncEnabled = false,
            OneDriveEnabled = true,
            OneDriveAccount = new("synthetic-account", "synthetic-user"),
        });
        var provider = new ControlBackupProvider(Task.FromException(new InvalidOperationException("Sign in to your Microsoft account again.")));
        var vm = new MainWindowViewModel(context.Store, new InMemoryCredentialStore(), preferencesStore: context.Preferences,
            cloudService: new CloudBackupService(provider));
        var window = new MainWindow(vm) { Width = 1150, Height = 800 };
        window.Show(context.Window);
        try
        {
            await Until(() => vm.StatusMessage.StartsWith("Local data") && !vm.IsBusy && vm.CloudStatus.StartsWith("Backup uploaded"));
            window.FindControl<Button>("SettingsNavigationButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => Task.FromResult(vm.CloudStatus.StartsWith("Couldn't load OneDrive backups")), () => $"{vm.CloudStatus} | {vm.StatusMessage}");
            Assert.DoesNotContain("Couldn't load", vm.StatusMessage);

            // Pressing Refresh is a request, so its failure is reported as well.
            await window.ShowSettingsSectionAsync("BackupAndRestore");
            Click(window.FindControl<ScrollViewer>("SettingsWorkspace")!, "Refresh");
            await Until(() => vm.StatusMessage.StartsWith("Couldn't load OneDrive backups"));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Settings_startup_uploads_pending_backups_after_listing() => Run(async context =>
    {
        await context.Preferences.UpdateAsync(value => value with
        {
            LastView = "Settings",
            AutomaticSyncEnabled = false,
            OneDriveEnabled = true,
            OneDriveAccount = new("synthetic-account", "synthetic-user"),
        });
        var releaseListing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ControlBackupProvider(releaseListing.Task);
        var backupService = new BackupService(context.Store.DatabasePath,
            Path.Combine(Path.GetDirectoryName(context.Store.DatabasePath)!, "restore-points"));
        var vm = new MainWindowViewModel(context.Store, new InMemoryCredentialStore(), preferencesStore: context.Preferences,
            cloudService: new CloudBackupService(provider), backupService: backupService);
        await vm.CreateRestorePointAsync();
        var window = new MainWindow(vm);
        window.Show(context.Window);
        try
        {
            await Until(() => window.FindControl<ScrollViewer>("SettingsWorkspace")!.IsVisible && vm.CloudStatus == "Loading backups…");
            Assert.Equal(0, provider.Uploads);
            releaseListing.SetResult();
            await Until(() => vm.CloudBackups.Count == 1 && vm.CloudStatus.StartsWith("Backup uploaded"));
            Assert.True(provider.Uploads > 0);
        }
        finally
        {
            releaseListing.TrySetResult();
            window.Close();
        }
    });

    [Fact]
    public Task Cloud_backup_settings_upload_refresh_select_restore_and_encryption_use_simulated_storage() => Run(async context =>
    {
        await context.Preferences.UpdateAsync(value => value with { OneDriveAccount = new("synthetic-account", "synthetic-user") });
        var provider = new ControlBackupProvider();
        var backupService = new BackupService(context.Store.DatabasePath,
            Path.Combine(Path.GetDirectoryName(context.Store.DatabasePath)!, "restore-points"),
            context: new("test", "dev", "0.0.1"));
        var vm = new MainWindowViewModel(context.Store, new InMemoryCredentialStore(), preferencesStore: context.Preferences,
            cloudService: new CloudBackupService(provider), backupService: backupService);
        await vm.CreateRestorePointAsync();
        var priorBackup = backupService.ListBackupInfo().First();
        var flavor = Openza.Tasks.Desktop.Services.DesktopDataPaths.Runtime.Channel.ToString().ToLowerInvariant();
        var older = new CloudBackupInfo
        {
            BackupId = "prior", AppFlavor = flavor, CreatedAt = DateTimeOffset.Now.AddDays(-3),
            AppVersion = "0.0.1", Reason = BackupReasons.Daily, TaskCount = priorBackup.TaskCount, DatabaseSizeBytes = 4096,
        };
        provider.Seed(older);
        var window = new MainWindow(vm) { Width = 1440, Height = 900 };
        window.Show(context.Window);
        try
        {
            await Until(() => vm.StatusMessage.StartsWith("Local data") && !vm.IsBusy);
            window.FindControl<Button>("SettingsNavigationButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var settings = window.FindControl<ScrollViewer>("SettingsWorkspace")!;
            await Until(() => settings.IsVisible); window.UpdateLayout();
            await window.ShowSettingsSectionAsync("BackupAndRestore");
            Click(settings, "Refresh");
            await Until(() => vm.CloudBackups.Count == 1 && vm.OneDriveLastCheckedText == "Checked just now");
            Assert.False(vm.OneDriveEnabled);
            var list = window.FindControl<ListBox>("RestoreBackupList")!;
            Assert.NotNull(list);
            Assert.Equal(new[] { "On this device", "OneDrive" }, vm.RestoreBackups.Where(row => !row.IsBackup).Select(row => row.Heading));
            var olderRow = Assert.Single(vm.RestoreBackups, row => row.Cloud?.BackupId == "prior");
            var olderDate = $"3 days ago {older.CreatedAt.LocalDateTime:t}";
            Assert.Equal(olderDate, olderRow.Date);
            Assert.Equal("Daily", olderRow.Reason);
            Assert.Contains("4 KB", olderRow.Details);
            Assert.Contains("older app version", olderRow.VersionNote);
            list.SelectedItem = olderRow;
            Click(settings, "Restore selected");
            await Until(() => window.OwnedWindows.OfType<ConfirmWindow>().Any());
            var olderConfirmation = window.OwnedWindows.OfType<ConfirmWindow>().Single();
            Assert.Contains($"OneDrive backup from {olderDate}", olderConfirmation.FindControl<TextBlock>("MessageText")!.Text);
            Click(olderConfirmation, "Cancel");
            ToggleSwitch Toggle(string text) => settings.GetVisualDescendants().OfType<ToggleSwitch>().Single(toggle => Equals(toggle.Content, text));
            Toggle("Encrypt backups with a passphrase").IsChecked = true;
            await Until(() => window.OwnedWindows.Any(dialog => dialog.Title == "Backup passphrase"));
            var passphrase = window.OwnedWindows.Single(dialog => dialog.Title == "Backup passphrase");
            foreach (var box in passphrase.GetVisualDescendants().OfType<TextBox>()) box.Text = "synthetic-passphrase";
            Click(passphrase, "Continue"); await Until(() => vm.OneDriveEncrypted);
            Toggle("Automatic OneDrive backup").IsChecked = true;
            await Until(() => vm.OneDriveEnabled && vm.CloudStatus.StartsWith("Backup uploaded"));
            Click(settings, "Back up now");
            await Until(() => provider.Uploads >= 2 && vm.CloudStatus.StartsWith("Backup uploaded"));
            await Until(() => vm.CloudBackups.Count > 1);
            list.SelectedItem = vm.RestoreBackups.First(row => row.Cloud is not null && row.IsEncrypted);
            Assert.True(FindButton(settings, "Restore selected").IsEnabled);
            Assert.False(FindButton(settings, "Delete selected").IsEnabled);
            Assert.False(FindButton(settings, "Export selected").IsEnabled);
            await window.ShowSettingsSectionAsync("BackupAndRestore");
            Click(settings, "Refresh");
            await Until(() => vm.CloudStatus.EndsWith("OneDrive backups"));
            Assert.True(vm.SelectedRestoreBackup?.IsEncrypted);
            await context.Store.UpsertTaskAsync((await context.Store.GetTaskAsync("task-0"))! with { Title = "After cloud snapshot" });
            Click(settings, "Restore selected");
            await Until(() => window.OwnedWindows.OfType<ConfirmWindow>().Any());
            var confirmation = window.OwnedWindows.OfType<ConfirmWindow>().Single();
            var comparison = confirmation.FindControl<TextBlock>("MessageText")!.Text;
            Assert.Contains("OneDrive backup from", comparison);
            Assert.Contains("Your data now:", comparison);
            Assert.Contains("Disconnect Personal Cloud before restoring.", comparison);
            Assert.Contains("Sign-ins are not restored", comparison);
            Click(confirmation, "Cancel");
            Assert.Equal("After cloud snapshot", (await context.Store.GetTaskAsync("task-0"))!.Title);
            Click(settings, "Restore selected");
            await Until(() => window.OwnedWindows.OfType<ConfirmWindow>().Any());
            Click(window.OwnedWindows.OfType<ConfirmWindow>().Single(), "Restore");
            await Until(() => window.OwnedWindows.Any(dialog => dialog.Title == "Backup passphrase"));
            passphrase = window.OwnedWindows.Single(dialog => dialog.Title == "Backup passphrase");
            passphrase.GetVisualDescendants().OfType<TextBox>().First().Text = "wrong passphrase";
            Click(passphrase, "Continue");
            await Until(() => window.OwnedWindows.OfType<RestoreProgressWindow>().Any());
            var progress = Assert.Single(window.OwnedWindows.OfType<RestoreProgressWindow>());
            await Until(() => progress.OwnedWindows.Any(dialog => dialog.Title == "Backup passphrase"));
            passphrase = progress.OwnedWindows.Single();
            Assert.Contains(passphrase.GetVisualDescendants().OfType<TextBlock>(), text => text.Text?.Contains("didn’t unlock") == true);
            Assert.False(FindButton(progress, "Cancel download").IsVisible);
            Click(passphrase, "Cancel");
            await Until(() => !window.OwnedWindows.OfType<RestoreProgressWindow>().Any());
            Assert.Equal("After cloud snapshot", (await context.Store.GetTaskAsync("task-0"))!.Title);
            Assert.DoesNotContain(backupService.ListBackupInfo(), point => point.Reason == BackupReasons.PreRestore);

            Click(settings, "Restore selected");
            await Until(() => window.OwnedWindows.OfType<ConfirmWindow>().Any());
            Click(window.OwnedWindows.OfType<ConfirmWindow>().Single(), "Restore");
            await Until(() => window.OwnedWindows.Any(dialog => dialog.Title == "Backup passphrase"));
            passphrase = window.OwnedWindows.Single(dialog => dialog.Title == "Backup passphrase");
            passphrase.GetVisualDescendants().OfType<TextBox>().First().Text = "wrong passphrase";
            Click(passphrase, "Continue");
            await Until(() => window.OwnedWindows.OfType<RestoreProgressWindow>().Any());
            progress = Assert.Single(window.OwnedWindows.OfType<RestoreProgressWindow>());
            await Until(() => progress.OwnedWindows.Any(dialog => dialog.Title == "Backup passphrase"));
            passphrase = progress.OwnedWindows.Single();
            passphrase.GetVisualDescendants().OfType<TextBox>().First().Text = "synthetic-passphrase";
            Click(passphrase, "Continue");
            await Until(() => vm.CloudStatus.Contains("safety restore point"));
            Assert.Equal("Control test 0", (await context.Store.GetTaskAsync("task-0"))!.Title);
            Assert.Equal(2, provider.Downloads);
            await Until(() => FindButton(progress, "Close").IsVisible);
            Click(progress, "Close");
            Toggle("Automatic OneDrive backup").IsChecked = false;
            await Until(() => !vm.OneDriveEnabled);
            Toggle("Encrypt backups with a passphrase").IsChecked = false;
            await Until(() => !vm.OneDriveEncrypted);
            Assert.False(FindButton(settings, "Back up now").IsEnabled);
        }
        finally { window.Close(); }
    });

    private sealed class ControlBackupProvider(Task? releaseListing = null, Func<string, CancellationToken, Task>? download = null) : ICloudBackupProvider
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        public void Seed(CloudBackupInfo backup) =>
            _files[CloudBackupPaths.BackupFilePath(backup.AppFlavor, backup.BackupId + ".json")] = JsonSerializer.SerializeToUtf8Bytes(backup);
        public int Uploads { get; private set; }
        public int Downloads { get; private set; }
        public Task UploadFileAsync(string remotePath, string localPath, string contentType, CancellationToken cancellationToken = default)
        { _files[remotePath] = File.ReadAllBytes(localPath); Uploads++; return Task.CompletedTask; }
        public Task DownloadFileAsync(string remotePath, string localPath, CancellationToken cancellationToken = default)
        {
            Downloads++;
            if (download is not null) return download(localPath, cancellationToken);
            File.WriteAllBytes(localPath, _files[remotePath]);
            return Task.CompletedTask;
        }
        public async Task<IReadOnlyList<CloudBackupInfo>> ListBackupsAsync(string appFlavor, CancellationToken cancellationToken = default)
        {
            if (releaseListing is not null) await releaseListing;
            return _files.Where(pair => pair.Key.StartsWith(CloudBackupPaths.BackupDirectory(appFlavor), StringComparison.Ordinal) && pair.Key.EndsWith(".json", StringComparison.Ordinal))
                .Select(pair => JsonSerializer.Deserialize<CloudBackupInfo>(pair.Value)!).ToList();
        }
        public Task DeleteBackupAsync(CloudBackupInfo backup, CancellationToken cancellationToken = default)
        { _files.Remove(backup.CloudPath); _files.Remove(backup.MetadataPath); return Task.CompletedTask; }
        public Task UploadManifestAsync(string appFlavor, CloudBackupManifest manifest, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
