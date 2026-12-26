using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Desktop.Dialogs;

public sealed partial class PersonalCloudSetupWindow : Window
{
    private static readonly PersonalCloudSetupStep[] OrderedSteps =
    [
        PersonalCloudSetupStep.AwaitingAuthorization,
        PersonalCloudSetupStep.ResolvingAccount,
        PersonalCloudSetupStep.CreatingDatabase,
        PersonalCloudSetupStep.DeployingApplication,
        PersonalCloudSetupStep.PreparingDatabase,
        PersonalCloudSetupStep.VerifyingConnection,
        PersonalCloudSetupStep.PairingDesktop,
        PersonalCloudSetupStep.CreatingOwnerAccess,
    ];

    private readonly MainWindowViewModel _viewModel;
    private bool _setupStarted;
    private bool _setupFinished;
    private CancellationTokenSource? _setupCancellation;

    public PersonalCloudSetupWindow()
    {
        InitializeComponent();
        _viewModel = null!;
    }

    public PersonalCloudSetupWindow(MainWindowViewModel viewModel, bool pairExisting = false, PersonalCloudPairingComparison? waitingChoice = null) : this()
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        Title = "Set up Personal Cloud";
        if (waitingChoice is not null) _ = ShowChoiceAsync(waitingChoice);
        else if (pairExisting) OnPairExistingClicked(this, new RoutedEventArgs());
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnPairExistingClicked(object? sender, RoutedEventArgs e)
    {
        ReviewPanel.IsVisible = false;
        PairPanel.IsVisible = true;
        Title = "Connect to your Personal Cloud";
    }

    private void OnPairBackClicked(object? sender, RoutedEventArgs e)
    {
        PairPanel.IsVisible = false;
        ReviewPanel.IsVisible = true;
        PairingError.IsVisible = false;
        Title = "Set up Personal Cloud";
    }

    private async void OnConfirmPairExistingClicked(object? sender, RoutedEventArgs e)
    {
        if (_setupStarted) return;
        _setupStarted = true;
        _setupCancellation = new CancellationTokenSource();
        PairExistingButton.IsEnabled = false;
        PairingError.IsVisible = false;
        var result = await _viewModel.PairExistingPersonalCloudAsync(
            ExistingCloudAddress.Text ?? string.Empty,
            ExistingPairingGrant.Text ?? string.Empty,
            ExistingProviderBridge.IsChecked == true,
            _setupCancellation.Token);
        if (result is not null)
        {
            _setupFinished = true;
            if (await _viewModel.GetWaitingPairingChoiceAsync() is { } waiting)
            {
                await ShowChoiceAsync(waiting);
                return;
            }
            Close();
            return;
        }
        _setupStarted = false;
        _setupCancellation.Dispose();
        _setupCancellation = null;
        PairExistingButton.IsEnabled = true;
        PairingError.Text = _viewModel.PersonalCloudSummaryText;
        PairingError.IsVisible = true;
    }

    private async void OnContinueClicked(object? sender, RoutedEventArgs e)
    {
        if (_setupStarted) return;
        _setupStarted = true;
        _setupCancellation = new CancellationTokenSource();
        ReviewPanel.IsVisible = false;
        ProgressPanel.IsVisible = true;
        CloseButton.IsVisible = true;

        var progress = new Progress<PersonalCloudSetupProgress>(UpdateProgress);
        try
        {
            var result = await _viewModel.ConnectPersonalCloudAsync(_setupCancellation.Token, progress);
            if (_setupCancellation.IsCancellationRequested)
            {
                _setupFinished = true;
                Close();
                return;
            }
            if (result is null)
            {
                if (_viewModel.IsPersonalCloudConnected)
                {
                    _setupFinished = true;
                    ProgressTitle.Text = "Your cloud is ready";
                    ProgressSummary.Text = _viewModel.PersonalCloudSummaryText;
                    CloseButton.Content = "Close";
                    return;
                }
                ShowFailure(_viewModel.PersonalCloudSummaryText);
                return;
            }

            UpdateProgress(new PersonalCloudSetupProgress(PersonalCloudSetupStep.Complete));
            ProgressTitle.Text = "Personal Cloud is ready";
            ProgressSummary.Text = _viewModel.InitialSyncProgress is { IsComplete: true }
                ? "Your cloud is ready. The first sync is complete. Finish passkey security in the browser window Openza opened."
                : "Your cloud is ready. Upload progress remains available in Tasks and Settings. Finish passkey security in the browser window Openza opened.";
            AddressText.Text = result.ServiceOrigin.AbsoluteUri;
            AddressPanel.IsVisible = true;
            _setupFinished = true;
            CloseButton.IsVisible = true;
            CloseButton.Content = "Close";
        }
        catch
        {
            ShowFailure("Personal Cloud setup stopped safely. Close this window and choose Set up Personal Cloud to resume.");
        }
    }

    private void UpdateProgress(PersonalCloudSetupProgress progress)
    {
        if (progress.Step == PersonalCloudSetupStep.Complete)
        {
            SetupProgressBar.Value = 9;
            SetStepStates(OrderedSteps.Length);
            return;
        }

        var index = Array.IndexOf(OrderedSteps, progress.Step);
        if (index < 0) return;
        SetupProgressBar.Value = index + 1;
        SetStepStates(index);
        ProgressSummary.Text = progress.Step == PersonalCloudSetupStep.AwaitingAuthorization
            ? "Approve the requested permissions in the Cloudflare page opened in your browser."
            : "Keep Openza open while it completes this step. Completed work is saved safely.";
    }

    private void SetStepStates(int currentIndex)
    {
        var controls = new[] { AuthorizationStep, AccountStep, DatabaseStep, ApplicationStep, MigrationStep, HealthStep, PairingStep, OwnerAccessStep };
        var labels = new[] { "Authorize Cloudflare", "Confirm Cloudflare account", "Create database", "Deploy Web app", "Prepare database", "Verify connection", "Connect this computer", "Finish security setup" };
        for (var index = 0; index < controls.Length; index++)
        {
            var marker = index < currentIndex ? "✓" : index == currentIndex ? "●" : "○";
            controls[index].Text = $"{marker} {labels[index]}";
        }
    }

    private void ShowFailure(string message)
    {
        _setupFinished = true;
        ProgressTitle.Text = "Setup needs attention";
        ProgressSummary.Text = message;
        SetupProgressBar.IsVisible = false;
        CloseButton.IsVisible = true;
        CloseButton.Content = "Close and try again";
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e)
    {
        if (_setupStarted && !_setupFinished)
        {
            CloseButton.IsEnabled = false;
            CloseButton.Content = "Cancelling…";
            ProgressSummary.Text = "Stopping setup safely…";
            _setupCancellation?.Cancel();
            return;
        }
        Close();
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_applyingChoice) { e.Cancel = true; return; }
        if (!_setupStarted || _setupFinished) return;
        e.Cancel = true;
        OnCloseClicked(sender, new RoutedEventArgs());
    }

    private PersonalCloudPairingCounts? _choiceCounts;
    private bool _applyingChoice;

    private async Task ShowChoiceAsync(PersonalCloudPairingComparison comparison)
    {
        ReviewPanel.IsVisible = false;
        PairPanel.IsVisible = false;
        ProgressPanel.IsVisible = false;
        ChoicePanel.IsVisible = true;
        Title = "Set up Personal Cloud";
        if (comparison.Counts is not { } counts) return;
        ShowChoiceCounts(counts, preselect: true);
        var edits = await _viewModel.CountEditsSincePairingAsync();
        ChoiceEditsLine.Text = edits == 1
            ? "1 task here was added or changed after pairing. It is kept only in the saved copy."
            : $"{edits} tasks here were added or changed after pairing. They are kept only in the saved copy.";
        ChoiceEditsLine.IsVisible = edits > 0;
    }

    private void ShowChoiceCounts(PersonalCloudPairingCounts counts, bool preselect)
    {
        _choiceCounts = counts;
        var now = DateTimeOffset.Now;
        ChoiceLocalFacts.Text = Facts(counts.LocalTasks, counts.LocalLastChanged, now);
        ChoiceCloudFacts.Text = Facts(counts.CloudTasks, counts.CloudLastChanged, now);
        ChoiceMatched.Text = counts.Matched switch
        {
            0 => "No task looks the same in both places.",
            1 => "1 task looks the same in both places.",
            var n => $"{n} tasks look the same in both places.",
        };
        var details = counts.OnlyHereRecent switch
        {
            0 => "No task only here changed in the last 30 days.",
            1 => "1 task only here changed in the last 30 days.",
            var n => $"{n} tasks only here changed in the last 30 days.",
        };
        if (counts.SameTitle == 1) details += " 1 task only here matches a Personal Cloud task by title, project and date.";
        else if (counts.SameTitle > 1) details += $" {counts.SameTitle} tasks only here match a Personal Cloud task by title, project and date.";
        ChoiceDetails.Text = details;
        CombineDescription.Text = counts.OnlyHere == 1
            ? "The 1 task that is only on this computer is added to your Personal Cloud and your other computers."
            : $"The {counts.OnlyHere} tasks that are only on this computer are added to your Personal Cloud and your other computers.";
        SuggestedTag.IsVisible = counts.SuggestCloudCopy;
        if (preselect && counts.SuggestCloudCopy) UseCloudChoice.IsChecked = true;
        UpdateChoiceState();
    }

    internal static string Facts(int tasks, DateTimeOffset? lastChanged, DateTimeOffset now)
    {
        var count = tasks == 1 ? "1 task" : $"{tasks} tasks";
        if (lastChanged is not { } changed) return count;
        var local = changed.ToLocalTime();
        var day = (now.Date - local.Date).Days;
        var when = day switch
        {
            0 => "today",
            1 => "yesterday",
            _ when local.Year == now.Year => local.ToString("d MMMM", CultureInfo.CurrentCulture),
            _ => local.ToString("d MMMM yyyy", CultureInfo.CurrentCulture),
        };
        return $"{count}, last changed {when}";
    }

    private void OnUseCloudOptionPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_applyingChoice) UseCloudChoice.IsChecked = true;
    }

    private void OnCombineOptionPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_applyingChoice) CombineChoice.IsChecked = true;
    }

    private void OnPairingChoiceChanged(object? sender, RoutedEventArgs e) => UpdateChoiceState();

    private void UpdateChoiceState()
    {
        UseCloudOption.Classes.Set("selected", UseCloudChoice.IsChecked == true);
        CombineOption.Classes.Set("selected", CombineChoice.IsChecked == true);
        ChoiceContinueButton.IsEnabled = !_applyingChoice && (UseCloudChoice.IsChecked == true || CombineChoice.IsChecked == true);
    }

    private void SetChoiceBusy(bool busy, string? message)
    {
        _applyingChoice = busy;
        ChoiceCancelButton.IsEnabled = !busy;
        ExportBackupButton.IsEnabled = !busy;
        UseCloudChoice.IsEnabled = !busy;
        CombineChoice.IsEnabled = !busy;
        if (this.TryFindResource(busy ? "OpenzaTextSecondaryBrush" : "OpenzaDangerBrush", ActualThemeVariant, out var brush) && brush is Avalonia.Media.IBrush foreground)
            ChoiceMessage.Foreground = foreground;
        ChoiceMessage.Text = message ?? string.Empty;
        ChoiceMessage.IsVisible = message is not null;
        UpdateChoiceState();
    }

    private async void OnChoiceContinueClicked(object? sender, RoutedEventArgs e)
    {
        if (_applyingChoice || _choiceCounts is not { } shown) return;
        var choice = UseCloudChoice.IsChecked == true ? PersonalCloudPairingChoice.UseCloud : PersonalCloudPairingChoice.Combine;
        SetChoiceBusy(true, "Saving a copy of the tasks on this computer, then applying your choice…");
        var result = await _viewModel.ApplyPairingChoiceAsync(choice, shown);
        switch (result.Outcome)
        {
            case PairingChoiceOutcome.Applied:
                _applyingChoice = false;
                Close();
                return;
            case PairingChoiceOutcome.CountsChanged when result.Counts is { } counts:
                SetChoiceBusy(false, null);
                UseCloudChoice.IsChecked = false;
                CombineChoice.IsChecked = false;
                ShowChoiceCounts(counts, preselect: false);
                ChoiceMessage.Text = "Your tasks changed while this window was open. Check the new numbers and choose again.";
                ChoiceMessage.IsVisible = true;
                return;
            default:
                SetChoiceBusy(false, result.Message ?? "Openza could not apply your choice. Nothing was changed. Try again.");
                return;
        }
    }

    private async void OnChoiceCancelClicked(object? sender, RoutedEventArgs e)
    {
        if (_applyingChoice) return;
        SetChoiceBusy(true, "Unpairing this computer…");
        var error = await _viewModel.CancelPairingAsync();
        if (error is null) { _applyingChoice = false; Close(); return; }
        SetChoiceBusy(false, error);
    }

    private async void OnExportBackupClicked(object? sender, RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Openza Tasks backup",
            SuggestedFileName = $"openza-tasks-backup-{DateTime.Now:yyyy-MM-dd}.db",
            DefaultExtension = "db",
            FileTypeChoices = [new FilePickerFileType("SQLite database") { Patterns = ["*.db"] }],
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) await _viewModel.ExportDatabaseAsync(path);
    }
}
