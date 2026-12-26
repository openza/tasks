using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Services;
using Openza.Tasks.Desktop.Services.Continuity;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private string? _shownMoveNotice;
    private int _moveNoticeTurn;

    /// <summary>
    /// Shows what is still left to do after the move to the new Windows app, and forgets the rest.
    /// With <paramref name="onlyUpdate"/> it changes the note that is on screen and never brings one back.
    /// </summary>
    public async Task ShowWindowsMoveNoticeAsync(bool onlyUpdate = false)
    {
        bool OnScreen() => _shownMoveNotice is not null && StatusMessage == _shownMoveNotice;
        if (onlyUpdate && !OnScreen()) return;
        var turn = ++_moveNoticeTurn;
        var saved = _preferencesStore.Load().WindowsContinuityNotices;
        if (saved.Count == 0) return;
        var codes = WindowsMoveNotice.Read(saved);
        // Without the credential store nobody can tell who is signed in: keep everything for next time.
        var known = _continuitySession?.CloudAccessInhibited != true;
        var shown = codes;
        if (known)
        {
            try
            {
                var state = await ReadWindowsMoveStateAsync();
                if (turn != _moveNoticeTurn) return;
                shown = WindowsMoveNotice.StillNeeded(codes, state);
                var finished = codes.Except(shown).ToHashSet(StringComparer.Ordinal);
                await _preferencesStore.UpdateAsync(value => value with
                {
                    WindowsContinuityNotices = WindowsMoveNotice.Read(value.WindowsContinuityNotices).Where(code => !finished.Contains(code)).ToArray(),
                });
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.TraceWarning("Could not check the note about the Windows move: {0}", exception.GetType().Name);
                known = false;
            }
        }
        if (!known) shown = codes.Where(code => !WindowsMoveNotice.IsMovePart(code)).ToArray();
        if (turn != _moveNoticeTurn || (onlyUpdate && !OnScreen())) return;
        var message = WindowsMoveNotice.Message(shown);
        if (message is not null) ReportError(message);
        else if (OnScreen()) DismissStatusMessage();
        _shownMoveNotice = message;
    }

    /// <summary>Closing the note means it has been read: it does not come back at the next start.</summary>
    public async Task ForgetWindowsMoveNoticeAsync()
    {
        if (_shownMoveNotice is null || StatusMessage != _shownMoveNotice) return;
        _moveNoticeTurn++;
        _shownMoveNotice = null;
        try
        {
            await _preferencesStore.UpdateAsync(value => value with
            {
                WindowsContinuityNotices = WindowsMoveNotice.Read(value.WindowsContinuityNotices).Where(code => !WindowsMoveNotice.IsMovePart(code)).ToArray(),
            });
        }
        catch (Exception exception) when (IsSettingsStorageError(exception))
        {
            System.Diagnostics.Trace.TraceWarning("Could not forget the note about the Windows move: {0}", exception.GetType().Name);
        }
    }

    private async Task<WindowsMoveNotice.State> ReadWindowsMoveStateAsync()
    {
        var preferences = _preferencesStore.Load();
        var configured = (await _store.GetIntegrationsAsync()).Where(item => item.IsConfigured).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        async Task<bool> MissingAsync(string key) => string.IsNullOrWhiteSpace(await Task.Run(() => _credentials.GetAsync(key)));
        return new(
            AutomaticSyncEnabled,
            configured.Contains(IntegrationIds.Todoist) || preferences.MicrosoftToDoAccount is not null || _personalCloudSetup?.CurrentConnection is not null,
            preferences.OneDriveEnabled,
            preferences.OneDriveAccount is not null,
            configured.Contains(IntegrationIds.Todoist) && await MissingAsync(TodoistTokenKey),
            configured.Contains(IntegrationIds.GitHub) && await MissingAsync(GitHubIssueService.TokenKey),
            preferences.MicrosoftToDoAccount is not null && await MissingAsync("microsoft-todo-msal-cache"),
            preferences.OneDriveAccount is not null && await MissingAsync("microsoft-backup-msal-cache"));
    }
}
