using Avalonia.Controls;
using Avalonia.Interactivity;
using Openza.Tasks.Desktop.Services;

namespace Openza.Tasks.Desktop.Shell;

public sealed partial class MainWindow
{
    private Version? _whatsNewUpdate;
    private bool _whatsNewRecorded;

    private async Task InitializeWhatsNewAsync()
    {
        var appVersion = ViewModel.AppVersion;
        try
        {
            var preferences = _preferencesStore.Load();
            _whatsNewUpdate = WhatsNew.GetUpdate(appVersion, preferences);
            if (preferences.LastAppVersion != appVersion && WhatsNew.TryParseRelease(appVersion, out _))
            {
                await _preferencesStore.UpdateAsync(value => value with
                {
                    LastAppVersion = appVersion,
                    PendingWhatsNewVersion = _whatsNewUpdate is null ? null : appVersion,
                });
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _whatsNewUpdate = null;
            if (!ViewModel.IsStatusMessagePersistent)
                ViewModel.ReportError($"Could not save update notification preferences: {exception.Message}");
            return;
        }

        if (ViewModel.StartupView is not ("Settings" or "Sync")) await UpdateWhatsNewBannerAsync();
    }

    private async Task UpdateWhatsNewBannerAsync()
    {
        if (_whatsNewUpdate is not { } update || ViewModel.IsStatusMessagePersistent || !TaskWorkspace.IsVisible)
        {
            WhatsNewBanner.IsVisible = false;
            return;
        }

        if (!_whatsNewRecorded)
        {
            try
            {
                await _preferencesStore.UpdateAsync(value => value with
                {
                    LastWhatsNewVersion = update.ToString(),
                    PendingWhatsNewVersion = null,
                });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _whatsNewUpdate = null;
                ViewModel.ReportError($"Could not save update notification preferences: {exception.Message}");
                return;
            }
            _whatsNewRecorded = true;
            WhatsNewBannerVersion.Text = $"Updated to {update.ToString(2)} ·";
        }

        WhatsNewBanner.IsVisible = true;
    }

    private void OnDismissWhatsNewClicked(object? sender, RoutedEventArgs e)
    {
        _whatsNewUpdate = null;
        WhatsNewBanner.IsVisible = false;
    }

    private async void OnProjectLinkClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url }) return;
        var failure = await ProjectLinks.TryOpenAsync(Launcher, url);
        if (failure is not null) ViewModel.ReportError(failure);
    }
}
