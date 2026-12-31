using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Openza.Tasks.Core.Services;
using Openza.Tasks.Desktop.Dialogs;

namespace Openza.Tasks.Desktop.Shell;

public sealed partial class MainWindow
{
    private async void OnConnectMicrosoftClicked(object? sender, RoutedEventArgs e)
    {
        if (await new SignInWindow("Connect Microsoft To Do", (show, cancellation) =>
                ViewModel.ConnectMicrosoftAsync("todo", show, cancellation)).ShowDialog<bool>(this))
        {
            await ViewModel.RunTodoistSyncAsync();
            await ShowMicrosoftToDoMoveAsync();
        }
    }
    private async void OnMicrosoftToDoMoveClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsSyncing)
        {
            ViewModel.ReportError("Wait for sync to finish, then select the button again.");
            return;
        }
        var button = (Button)sender!;
        var label = button.Content;
        try
        {
            if (!await ShowMicrosoftToDoMoveAsync())
            {
                // The lists are known only after a sync, which takes a while: the button says so.
                button.IsEnabled = false;
                button.Content = "Reading your To Do lists…";
                await ViewModel.RunTodoistSyncAsync();
                button.Content = label;
                button.IsEnabled = true;
                if (!await ShowMicrosoftToDoMoveAsync())
                    ViewModel.ReportError("Sync Microsoft To Do successfully with at least one list before bringing in lists.");
            }
        }
        catch (Exception exception)
        {
            ViewModel.ReportError(exception.Message);
        }
        finally
        {
            button.Content = label;
            button.IsEnabled = true;
        }
    }

    private async Task<bool> ShowMicrosoftToDoMoveAsync()
    {
        var options = await ViewModel.GetMicrosoftToDoMoveOptionsAsync();
        if (options is null || options.Lists.Count == 0)
            return false;

        var dialog = new MicrosoftToDoMoveWindow(options, ViewModel.MoveMicrosoftToDoListsAsync);
        if (await dialog.ShowDialog<bool>(this))
            await OnMicrosoftToDoDisconnectConfirmedAsync();
        return true;
    }

    private async void OnDisconnectMicrosoftClicked(object? sender, RoutedEventArgs e)
        => await OnMicrosoftToDoDisconnectConfirmedAsync();

    private async Task OnMicrosoftToDoDisconnectConfirmedAsync()
    {
        if (await new ConfirmWindow("Disconnect Microsoft To Do?", "Existing tasks remain in Openza. Repeating tasks keep repeating here and are no longer linked to To Do.", "Disconnect", true).ShowDialog<bool>(this))
            await ViewModel.DisconnectMicrosoftAsync();
    }
    private async void OnConnectOneDriveClicked(object? sender, RoutedEventArgs e)
    {
        if (await new SignInWindow("Choose OneDrive account", (show, cancellation) =>
                ViewModel.ConnectMicrosoftAsync("backup", show, cancellation)).ShowDialog<bool>(this))
            await ViewModel.RefreshCloudBackupsAsync();
    }
    private async void OnCloudEnabledChanged(object? sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not ToggleSwitch toggle || toggle.IsChecked == ViewModel.OneDriveEnabled) return;
        try { await ViewModel.SetCloudEnabledAsync(toggle.IsChecked == true); }
        catch (Exception exception) { ViewModel.ReportError(exception.Message); }
        finally
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => toggle.IsChecked = ViewModel.OneDriveEnabled);
        }
    }
    private async void OnCloudEncryptionChanged(object? sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not ToggleSwitch toggle || toggle.IsChecked == ViewModel.OneDriveEncrypted) return;
        try
        {
            var enabled = toggle.IsChecked == true;
            var passphrase = enabled ? await PromptPassphraseAsync(confirm: true) : null;
            if (!enabled || passphrase is not null) await ViewModel.SetCloudEncryptionAsync(enabled, passphrase);
        }
        catch (Exception exception) { ViewModel.ReportError(exception.Message); }
        finally { toggle.IsChecked = ViewModel.OneDriveEncrypted; }
    }
    private async void OnChangeCloudPassphraseClicked(object? sender, RoutedEventArgs e)
    {
        if (await PromptPassphraseAsync(confirm: true) is not { } passphrase) return;
        try { await ViewModel.SetCloudEncryptionAsync(true, passphrase); }
        catch (Exception exception) { ViewModel.ReportError(exception.Message); }
    }
    private async void OnUploadCloudClicked(object? sender, RoutedEventArgs e) => await ViewModel.UploadCloudBackupsAsync(createNew: true);
    private async void OnRefreshCloudClicked(object? sender, RoutedEventArgs e) => await ViewModel.RefreshCloudBackupsAsync();
    private void OnOneDriveCheckTick(object? sender, EventArgs e) => ViewModel.RefreshOneDriveCheckTime();
    private async Task RestoreOneDriveBackupAsync(CloudBackupInfo backup)
    {
        var encrypted = string.Equals(backup.EncryptionMode, CloudBackupEncryptionModes.Passphrase, StringComparison.OrdinalIgnoreCase);
        var passphrase = encrypted ? await PromptPassphraseAsync(confirm: false) : null;
        if (encrypted && passphrase is null) return;
        await ShowRestoreProgressAsync(fromOneDrive: true, (window, progress, cancellation) =>
            ViewModel.RestoreCloudBackupAsync(backup, passphrase, cancellation, progress,
                encrypted ? () => Dispatcher.UIThread.InvokeAsync(() => PromptPassphraseAsync(confirm: false, retry: true, owner: window)) : null));
    }

    private Task<string?> PromptPassphraseAsync(bool confirm, bool retry = false, Window? owner = null)
    {
        var window = new Window { Title = "Backup passphrase", Width = 480, SizeToContent = SizeToContent.Height,
            CanResize = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var password = new TextBox { PasswordChar = '●', PlaceholderText = "Passphrase" };
        var repeated = new TextBox { PasswordChar = '●', PlaceholderText = "Confirm passphrase", IsVisible = confirm };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var save = new Button { Content = "Continue", Classes = { "accent" } }; var cancel = new Button { Content = "Cancel", IsCancel = true };
        Avalonia.Automation.AutomationProperties.SetName(password, "Passphrase");
        Avalonia.Automation.AutomationProperties.SetName(repeated, "Confirm passphrase");
        window.Content = new StackPanel { Margin = new Thickness(24), Spacing = 12, Children =
        { new TextBlock { Text = "Backup passphrase", Classes = { "dialog-title" } },
          new TextBlock { Text = confirm ? "Keep this passphrase safe. It is required to restore encrypted backups. Changing it affects future backups only."
              : retry ? "That passphrase didn’t unlock this backup. Try the passphrase used when this backup was created, or cancel to leave your data unchanged."
              : "Enter the passphrase used when this backup was created.", TextWrapping = TextWrapping.Wrap }, password, repeated, error,
          new StackPanel { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Orientation = Avalonia.Layout.Orientation.Horizontal,
              Spacing = 8, Children = { cancel, save } } } };
        save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(password.Text) || (confirm && password.Text != repeated.Text)) { error.Text = "Enter matching, non-empty passphrases."; return; }
            window.Close(password.Text);
        };
        cancel.Click += (_, _) => window.Close(null);
        password.Focus();
        return window.ShowDialog<string?>(owner ?? this);
    }
}
