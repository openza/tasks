using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Openza.Tasks.Core.Services;

namespace Openza.Tasks.Desktop.Dialogs;

public sealed class RestoreProgressWindow : Window
{
    private readonly (RestoreStage Stage, string Label, TextBlock Text)[] _steps;
    private readonly ProgressBar _progressBar = new() { IsIndeterminate = true };
    private readonly Button _cancel = new() { Content = "Cancel download", IsCancel = true };
    private readonly Button _close = new() { Content = "Close", IsDefault = true, IsVisible = false };
    private readonly TextBlock _result = new() { Text = "Backup restored.", IsVisible = false, TextWrapping = TextWrapping.Wrap };
    private bool _finished;

    public RestoreProgressWindow(bool fromOneDrive, CancellationTokenSource downloadCancellation)
    {
        Title = "Restore progress";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var steps = new List<(RestoreStage, string)>();
        if (fromOneDrive) steps.Add((RestoreStage.Downloading, "Downloading backup"));
        steps.AddRange([
            (RestoreStage.Verifying, "Verifying backup"),
            (RestoreStage.CreatingSafetyPoint, "Creating safety restore point"),
            (RestoreStage.Replacing, "Replacing database"),
        ]);
        _steps = steps.Select(step => (step.Item1, step.Item2, new TextBlock())).ToArray();
        var content = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        content.Children.Add(new TextBlock { Text = Title, Classes = { "dialog-title" } });
        foreach (var step in _steps) content.Children.Add(step.Text);
        AutomationProperties.SetName(_progressBar, "Restore in progress");
        content.Children.Add(_progressBar);
        content.Children.Add(_result);
        content.Children.Add(new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, Children = { _cancel, _close } });
        Content = content;

        void CancelDownload()
        {
            if (!_cancel.IsVisible || !_cancel.IsEnabled) return;
            _cancel.IsEnabled = false;
            downloadCancellation.Cancel();
        }

        _cancel.Click += (_, _) => CancelDownload();
        _close.Click += (_, _) => Close();
        Closing += (_, args) =>
        {
            if (_finished) return;
            args.Cancel = true;
            CancelDownload();
        };
        ReportStage(_steps[0].Stage);
    }

    public void ReportStage(RestoreStage stage)
    {
        if (_finished) return;
        _cancel.IsVisible = stage == RestoreStage.Downloading;
        foreach (var step in _steps)
            step.Text.Text = step.Stage < stage ? $"Done: {step.Label}"
                : step.Stage == stage ? $"In progress: {step.Label}" : $"Waiting: {step.Label}";
    }

    public void Finish(bool restored, RestoreResult? result = null)
    {
        _finished = true;
        if (!restored)
        {
            Close();
            return;
        }
        foreach (var step in _steps) step.Text.Text = $"{(step.Stage == RestoreStage.CreatingSafetyPoint && result is { SafetyPointCreated: false } ? "Not needed" : "Done")}: {step.Label}";
        _progressBar.IsVisible = false;
        _cancel.IsVisible = false;
        if (result?.Notice is not null) _result.Text = "Backup restored. " + string.Join("\n\n", result.NoticeParagraphs);
        _result.IsVisible = true;
        _close.IsVisible = true;
        _close.Focus();
    }
}
