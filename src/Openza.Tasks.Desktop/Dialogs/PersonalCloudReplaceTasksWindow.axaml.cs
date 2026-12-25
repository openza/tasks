using Avalonia.Controls;
using Avalonia.Interactivity;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Desktop.Dialogs;

/// <summary>
/// "Replace this computer's tasks" (#251, design step 10): counts first, then a restore point and the replacement.
/// Cancel has the focus, so Enter never replaces.
/// </summary>
public sealed partial class PersonalCloudReplaceTasksWindow : Window
{
    private readonly MainWindowViewModel? _viewModel;
    private readonly CancellationTokenSource _cancellation = new();
    private PersonalCloudReplacePreview? _shown;
    private bool _replacing;

    public PersonalCloudReplaceTasksWindow() => InitializeComponent();

    public PersonalCloudReplaceTasksWindow(MainWindowViewModel viewModel) : this()
    {
        _viewModel = viewModel;
        Opened += async (_, _) =>
        {
            CancelButton.Focus();
            await CheckAsync();
        };
    }

    private async Task CheckAsync()
    {
        if (_viewModel is null) return;
        var result = await _viewModel.CheckReplaceTasksAsync(_cancellation.Token);
        if (result.Outcome == ReplaceTasksOutcome.Ready) ShowPreview(result.Preview!, changed: false);
        else ShowMessage(result.Message ?? "Openza could not check your Personal Cloud. Nothing was changed.");
    }

    internal void ShowPreview(PersonalCloudReplacePreview preview, bool changed)
    {
        _shown = preview;
        CheckingPanel.IsVisible = false;
        PreviewPanel.IsVisible = true;
        LocalCount.Text = Tasks(preview.TasksHere);
        CloudCount.Text = Tasks(preview.TasksInCloud);
        KeptLine.Text = preview.Kept == 1 ? "1 task is in both places and takes the Personal Cloud version."
            : $"{preview.Kept} tasks are in both places and take the Personal Cloud version.";
        ChangeLine.Text = ChangeText(preview);
        MessageText.IsVisible = changed;
        MessageText.Text = changed ? "The tasks changed while Openza was checking. These are the new numbers." : null;
        ReplaceButton.IsVisible = true;
        ReplaceButton.IsEnabled = true;
        CancelButton.Focus();
    }

    internal static string ChangeText(PersonalCloudReplacePreview preview)
    {
        var removed = preview.Removed == 0 ? "No task will be removed."
            : preview.Removed == 1 ? "1 task on this computer will be removed."
            : $"{preview.Removed} tasks on this computer will be removed.";
        var trash = preview.RemovedFromRecentlyDeleted == 0 ? ""
            : preview.RemovedFromRecentlyDeleted == 1 ? " 1 task in Recently deleted will be removed too."
            : $" {preview.RemovedFromRecentlyDeleted} tasks in Recently deleted will be removed too.";
        var added = preview.Added == 0 ? "" : preview.Added == 1 ? " 1 task will be added from Personal Cloud."
            : $" {preview.Added} tasks will be added from Personal Cloud.";
        return removed + trash + added;
    }

    private void ShowMessage(string message)
    {
        CheckingPanel.IsVisible = false;
        MessageText.IsVisible = true;
        MessageText.Text = message;
        CancelButton.Content = "Close";
        CancelButton.Focus();
    }

    private static string Tasks(int count) => count == 1 ? "1 task" : $"{count} tasks";

    private async void OnReplaceClicked(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null || _shown is null || _replacing) return;
        _replacing = true;
        ReplaceButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        MessageText.IsVisible = false;
        CheckingText.Text = "Saving a copy and replacing the tasks…";
        CheckingPanel.IsVisible = true;
        try
        {
            var result = await _viewModel.ReplaceTasksAsync(_shown, _cancellation.Token);
            switch (result.Outcome)
            {
                case ReplaceTasksOutcome.Replaced:
                    _replacing = false;
                    Close(true);
                    return;
                case ReplaceTasksOutcome.CountsChanged:
                    ShowPreview(result.Preview!, changed: true);
                    break;
                default:
                    PreviewPanel.IsVisible = false;
                    ReplaceButton.IsVisible = false;
                    ShowMessage(result.Message ?? "Openza could not replace the tasks on this computer. Nothing was changed.");
                    break;
            }
        }
        finally
        {
            _replacing = false;
            CheckingPanel.IsVisible = false;
            CancelButton.IsEnabled = true;
        }
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close(false);

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // Once the replacement started it runs to the end; it is one transaction either way.
        if (_replacing) e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _cancellation.Cancel();
        _cancellation.Dispose();
        base.OnClosed(e);
    }
}
