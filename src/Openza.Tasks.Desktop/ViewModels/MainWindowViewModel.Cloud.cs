using System.Collections.ObjectModel;
using System.Security.Cryptography;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Services;
using Openza.Tasks.Desktop.Services;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const string CloudPassphraseKey = "onedrive-backup-passphrase";
    private readonly SemaphoreSlim _cloudGate = new(1, 1);
    private string _cloudStatus = "Not connected.";
    private DateTimeOffset? _oneDriveLastChecked;
    public ObservableCollection<CloudBackupInfo> CloudBackups { get; } = [];
    public string CloudStatus { get => _cloudStatus; private set => SetProperty(ref _cloudStatus, value); }
    public string MicrosoftConnectionText => _preferencesStore.Load().MicrosoftToDoAccount?.Username ?? "Not connected.";
    public string OneDriveConnectionText => _preferencesStore.Load().OneDriveAccount?.Username ?? "Not connected.";
    public bool OneDriveEnabled => _preferencesStore.Load().OneDriveEnabled;
    public bool OneDriveEncrypted => _preferencesStore.Load().OneDriveEncrypted;
    public bool HasOneDriveAccount => _preferencesStore.Load().OneDriveAccount is not null;
    public bool IsOneDriveSignInOffered => HasOneDriveAccount && !OneDriveEnabled && _oneDriveLastChecked is null;
    public string OneDriveLastCheckedText => _oneDriveLastChecked is { } checkedAt
        ? FormatOneDriveLastChecked(DateTimeOffset.Now - checkedAt)
        : "Not checked yet";

    private static string FormatOneDriveLastChecked(TimeSpan age) => age.TotalMinutes switch
    {
        < 1 => "Checked just now",
        < 60 => $"Checked {(int)age.TotalMinutes} min ago",
        < 1440 => $"Checked {(int)age.TotalHours} hr ago",
        < 2880 => "Checked 1 day ago",
        _ => $"Checked {(int)age.TotalDays} days ago",
    };

    public void RefreshOneDriveCheckTime()
    {
        OnPropertyChanged(nameof(OneDriveLastCheckedText));
        OnPropertyChanged(nameof(IsOneDriveSignInOffered));
    }

    public async Task ConnectMicrosoftAsync(string feature, Func<SignInCode, Task> showCode, CancellationToken cancellationToken)
    {
        if (!AllowSessionCloudAccess()) return;
        if (IsSyncing) throw new InvalidOperationException("Wait for sync to finish before changing accounts.");
        if (!await _cloudGate.WaitAsync(0, cancellationToken)) throw new InvalidOperationException("Wait for cloud backup to finish before changing accounts.");
        try
        {
            var access = await _microsoftAuth.ConnectAsync(feature, showCode, cancellationToken);
            await _preferencesStore.UpdateAsync(preferences => feature == "todo"
                ? preferences with { MicrosoftToDoAccount = access.Account }
                : preferences with { OneDriveAccount = access.Account });
            if (feature == "todo")
            {
                _currentMicrosoftToDoLists = null;
                await _store.SetIntegrationConfiguredAsync(IntegrationIds.MicrosoftToDo, true);
                OnPropertyChanged(nameof(HasConnectedTaskApp));
                OnPropertyChanged(nameof(IsMicrosoftToDoConnected));
            }
            else
            {
                CloudBackups.Clear();
                _oneDriveLastChecked = null;
                ClearOneDriveSignInProblem();
                CloudStatus = "Not checked yet.";
                OnPropertyChanged(nameof(HasOneDriveAccount));
                RefreshOneDriveCheckTime();
                RebuildRestoreBackups();
            }
            OnPropertyChanged(nameof(MicrosoftConnectionText));
            OnPropertyChanged(nameof(OneDriveConnectionText));
            StatusMessage = "Microsoft account connected";
        }
        finally { _cloudGate.Release(); }
    }

    public async Task DisconnectMicrosoftAsync()
    {
        if (!AllowSessionCloudAccess()) return;
        if (IsSyncing) { ReportError("Wait for sync to finish before disconnecting."); return; }
        await RunBusyAsync(async () =>
        {
            // While still connected: repeating tasks leave To Do and keep repeating here.
            var repeats = await _taskService.TakeOverMicrosoftToDoRepeatsAsync();
            await _microsoftAuth.DisconnectAsync("todo");
            await _preferencesStore.UpdateAsync(preferences => preferences with { MicrosoftToDoAccount = null });
            _currentMicrosoftToDoLists = null;
            await _store.SetIntegrationConfiguredAsync(IntegrationIds.MicrosoftToDo, false);
            await _store.SetIntegrationActiveAsync(IntegrationIds.MicrosoftToDo, false);
            OnPropertyChanged(nameof(MicrosoftConnectionText));
            OnPropertyChanged(nameof(HasConnectedTaskApp));
            OnPropertyChanged(nameof(IsMicrosoftToDoConnected));
            ClearProviderProblem(IntegrationIds.MicrosoftToDo);
            if (repeats > 0) await RefreshAsyncCore(SelectedTask?.Task.Id, preserveEditor: true);
            StatusMessage = repeats switch
            {
                0 => "Microsoft To Do disconnected; existing tasks remain",
                1 => "Microsoft To Do disconnected; 1 repeating task now repeats in Openza",
                _ => $"Microsoft To Do disconnected; {repeats} repeating tasks now repeat in Openza",
            };
        });
    }

    private string BackupFlavor => DesktopDataPaths.Runtime.Channel.ToString().ToLowerInvariant();
    private CloudBackupService CreateCloudService() => _cloudService ?? new(new OneDriveBackupProvider(_httpClient,
        cancellationToken => _microsoftAuth.GetTokenAsync("backup", _preferencesStore.Load().OneDriveAccount, cancellationToken)));

    public async Task SetCloudEnabledAsync(bool enabled)
    {
        if (enabled && _preferencesStore.Load().OneDriveAccount is null)
            throw new InvalidOperationException("Connect a OneDrive account first.");
        await _preferencesStore.UpdateAsync(preferences => preferences with { OneDriveEnabled = enabled });
        OnPropertyChanged(nameof(OneDriveEnabled));
        OnPropertyChanged(nameof(IsOneDriveSignInOffered));
        if (enabled) await UploadCloudBackupsAsync(createNew: false);
        else SetOneDriveProblem(null);
    }

    public async Task SetCloudEncryptionAsync(bool enabled, string? passphrase)
    {
        if (!await _cloudGate.WaitAsync(0)) throw new InvalidOperationException("Wait for cloud backup to finish before changing encryption.");
        try
        {
            if (enabled)
            {
                if (string.IsNullOrWhiteSpace(passphrase)) throw new InvalidOperationException("Enter a passphrase.");
                await _credentials.SaveAsync(CloudPassphraseKey, passphrase);
            }
            else await _credentials.RemoveAsync(CloudPassphraseKey);
            await _preferencesStore.UpdateAsync(preferences => preferences with { OneDriveEncrypted = enabled });
            OnPropertyChanged(nameof(OneDriveEncrypted));
        }
        finally { _cloudGate.Release(); }
    }

    public async Task UploadCloudBackupsAsync(bool createNew)
    {
        if (!AllowSessionCloudAccess()) return;
        if (!HasOneDriveAccount || !OneDriveEnabled || _backupService.Value is not { } backup) return;
        if (createNew)
        {
            if (!await _cloudGate.WaitAsync(0)) return;
        }
        else
            await _cloudGate.WaitAsync();
        try
        {
            var preferences = _preferencesStore.Load();
            if (preferences.OneDriveAccount is null || !preferences.OneDriveEnabled) return;
            CloudStatus = "Uploading backups…";
            var uploaded = await Task.Run(async () =>
            {
                if (createNew) await backup.CreateBackupAsync();
                var passphrase = preferences.OneDriveEncrypted ? await _credentials.GetAsync(CloudPassphraseKey) : null;
                return await CreateCloudService().UploadPendingBackupsAsync(backup.ListBackupInfo(),
                    new CloudBackupOptions(true, preferences.OneDriveEncrypted, passphrase, BackupFlavor));
            });
            LoadRestorePointsCore();
            var uploadedStatus = $"Backup uploaded · {DateTimeOffset.Now:g}";
            SetOneDriveProblem(null);
            if (uploaded.Count == 0 || await RefreshCloudBackupsCoreAsync())
                CloudStatus = uploadedStatus;
        }
        catch (Exception exception)
        {
            CloudStatus = $"Cloud backup failed: {exception.Message}";
            // Backup may have been turned off while this upload ran: then there is nothing to fix.
            if (_preferencesStore.Load().OneDriveEnabled) SetOneDriveProblem(exception, fromUpload: true);
        }
        finally { _cloudGate.Release(); }
    }

    /// <summary>Loads the backup list when Settings opens, but only contacts OneDrive if backup is on.</summary>
    public Task RefreshCloudBackupsOnOpenAsync()
    {
        // Settings shows the result in the OneDrive card; a failure here must not also cover the task list.
        if (OneDriveEnabled) return RefreshCloudBackupsAsync(quiet: true);
        // Keep a list or result the user already asked for, and any backup activity still running.
        if (HasOneDriveAccount && _oneDriveLastChecked is null && _cloudGate.CurrentCount > 0)
            CloudStatus = "OneDrive backup is off. Sign in to turn it on or to restore a backup.";
        return Task.CompletedTask;
    }

    public async Task RefreshCloudBackupsAsync() => await RefreshCloudBackupsAsync(quiet: false);

    private async Task RefreshCloudBackupsAsync(bool quiet)
    {
        if (!HasOneDriveAccount || !AllowSessionCloudAccess()) return;
        await _cloudGate.WaitAsync();
        try
        {
            CloudStatus = "Loading backups…";
            if (await RefreshCloudBackupsCoreAsync(quiet))
                CloudStatus = CloudBackups.Count switch
                {
                    0 => "No OneDrive backups.",
                    1 => "1 OneDrive backup",
                    _ => $"{CloudBackups.Count} OneDrive backups",
                };
        }
        finally { _cloudGate.Release(); }
    }

    private async Task<bool> RefreshCloudBackupsCoreAsync(bool quiet = false)
    {
        try
        {
            var backups = await Task.Run(() => CreateCloudService().ListBackupsAsync(BackupFlavor));
            CloudBackups.Clear();
            foreach (var backup in backups) CloudBackups.Add(backup);
            _oneDriveLastChecked = DateTimeOffset.Now;
            SetOneDriveProblem(null, clearsUpload: false);
            RefreshOneDriveCheckTime();
            RebuildRestoreBackups();
            return true;
        }
        catch (Exception exception)
        {
            CloudStatus = $"Couldn't load OneDrive backups: {exception.Message}";
            if (IsSignInRequired(exception) && _preferencesStore.Load().OneDriveEnabled) SetOneDriveProblem(exception);
            if (!quiet) ReportError(CloudStatus);
            return false;
        }
    }

    public async Task<bool> RestoreCloudBackupAsync(CloudBackupInfo backup, string? passphrase,
        CancellationToken downloadCancellation = default, IProgress<RestoreStage>? progress = null,
        Func<Task<string?>>? retryPassphrase = null)
    {
        if (!AllowSessionCloudAccess()) return false;
        if (IsSyncing) { ReportError("Wait for sync to finish before restoring."); return false; }
        if (!await _cloudGate.WaitAsync(0))
        {
            ReportError("Wait for OneDrive backup activity to finish before restoring.");
            return false;
        }
        var directory = Path.Combine(Path.GetTempPath(), "openza-cloud-restore", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "restore.db");
        try
        {
            Directory.CreateDirectory(directory);
            CloudStatus = "Downloading backup…";
            var downloaded = await Task.Run(() => CreateCloudService().DownloadBackupAsync(
                backup, path, passphrase, downloadCancellation, progress, retryPassphrase));
            downloadCancellation.ThrowIfCancellationRequested();
            if (!downloaded)
            {
                CloudStatus = "Restore canceled. Your data was not changed.";
                return false;
            }
            var restored = await RestoreDatabaseAsync(path, progress);
            CloudStatus = StatusMessage;
            return restored;
        }
        catch (OperationCanceledException) when (downloadCancellation.IsCancellationRequested)
        {
            CloudStatus = "Restore canceled. Your data was not changed.";
            return false;
        }
        catch (AuthenticationTagMismatchException)
        {
            CloudStatus = "Restore failed: The passphrase didn’t unlock this backup.";
            ReportError(CloudStatus);
            return false;
        }
        catch (Exception exception)
        {
            CloudStatus = $"Restore failed: {exception.Message}";
            ReportError(CloudStatus);
            return false;
        }
        finally
        {
            try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally { _cloudGate.Release(); }
        }
    }
}
