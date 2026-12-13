using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Services;
using Openza.Tasks.Desktop.Dialogs;
using Openza.Tasks.Desktop.Shell;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

public sealed partial class DesktopControlBehaviorTests
{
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
            passphrase.GetVisualDescendants().OfType<TextBox>().First().Text = "synthetic-passphrase";
            Click(passphrase, "Continue");
            await Until(() => vm.CloudStatus.Contains("safety restore point"));
            Assert.Equal("Control test 0", (await context.Store.GetTaskAsync("task-0"))!.Title);
            Toggle("Automatic OneDrive backup").IsChecked = false;
            await Until(() => !vm.OneDriveEnabled);
            Toggle("Encrypt backups with a passphrase").IsChecked = false;
            await Until(() => !vm.OneDriveEncrypted);
            Assert.False(FindButton(settings, "Back up now").IsEnabled);
        }
        finally { window.Close(); }
    });

    private sealed class ControlBackupProvider(Task? releaseListing = null) : ICloudBackupProvider
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        public void Seed(CloudBackupInfo backup) =>
            _files[CloudBackupPaths.BackupFilePath(backup.AppFlavor, backup.BackupId + ".json")] = JsonSerializer.SerializeToUtf8Bytes(backup);
        public int Uploads { get; private set; }
        public Task UploadFileAsync(string remotePath, string localPath, string contentType, CancellationToken cancellationToken = default)
        { _files[remotePath] = File.ReadAllBytes(localPath); Uploads++; return Task.CompletedTask; }
        public Task DownloadFileAsync(string remotePath, string localPath, CancellationToken cancellationToken = default)
        { Directory.CreateDirectory(Path.GetDirectoryName(localPath)!); File.WriteAllBytes(localPath, _files[remotePath]); return Task.CompletedTask; }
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
