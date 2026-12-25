using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Desktop.Views;

/// <summary>
/// The open task's editor. Its DataContext is the window's <see cref="MainWindowViewModel"/>,
/// which keeps the fields and does the saving. Actions that need the window, such as dialogs,
/// list selection or completing a task, go to <see cref="Host"/>.
/// </summary>
public sealed partial class TaskEditorView : UserControl
{
    public TaskEditorView()
    {
        InitializeComponent();
        DetailLabelsBox.TextFilter = FilterLabelSuggestion;
        DetailLabelsBox.TextSelector = SelectLabelSuggestion;
        // Pressing a date opens its calendar, as pressing any other detail opens its choice.
        // Typing a date still works by keyboard.
        foreach (var picker in new[] { DetailDatePicker, DetailDeadlinePicker, DetailScheduleDatePicker, DetailReminderPicker })
        {
            picker.AddHandler(PointerReleasedEvent, (_, e) =>
            {
                // Only a press on the date itself: a day picked in the open calendar also
                // reaches here, and must not open it again.
                if (picker.IsEnabled && !picker.IsDropDownOpen && e.InitialPressMouseButton == MouseButton.Left &&
                    e.Source is Visual source && source.FindAncestorOfType<TextBox>(includeSelf: true)?.TemplatedParent == picker)
                    picker.IsDropDownOpen = true;
            }, RoutingStrategies.Bubble, handledEventsToo: true);
        }
    }

    public ITaskEditorHost? Host { get; set; }

    /// <summary>
    /// True when the panel covers the task list, in a narrow window. It then shows Back,
    /// which returns to the list, in place of Close.
    /// </summary>
    public bool CoversList
    {
        get => DetailBackButton.IsVisible;
        set
        {
            DetailBackButton.IsVisible = value;
            DetailCloseButton.IsVisible = !value;
            // Keep the line hanging from the ring, which Back moves to the right.
            var shift = value ? 36 : 0;
            DetailRail.Margin = new Thickness(31 + shift, 0, 14, 0);
            SourceDateMessage.Margin = new Thickness(56 + shift, 10, 20, 0);
            DetailActionBar.Margin = new Thickness(51 + shift, 6, 14, 12);
        }
    }

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    // Edits save only once the window has finished starting, while a task is open,
    // and not while the editor is being filled from the task.
    private bool CanSaveDetails =>
        Host?.IsTaskEditorReady == true && ViewModel is { HasSelectedTask: true, IsUpdatingDetails: false };

    private bool FilterLabelSuggestion(string? search, string? suggestion)
    {
        if (string.IsNullOrWhiteSpace(suggestion) || ViewModel is not { } viewModel)
        {
            return false;
        }

        search ??= string.Empty;
        return !viewModel.DetailLabelItems.Any(label => string.Equals(label, suggestion, StringComparison.CurrentCultureIgnoreCase)) &&
            suggestion.Contains(search, StringComparison.CurrentCultureIgnoreCase);
    }

    private static string SelectLabelSuggestion(string? search, string? suggestion)
        => suggestion ?? string.Empty;

    private void OnCloseDetailsClicked(object? sender, RoutedEventArgs e) => Host?.OnCloseDetailsClicked(sender, e);

    private void OnToggleCompletionClicked(object? sender, RoutedEventArgs e) => Host?.OnToggleCompletionClicked(sender, e);

    private void OnDetailEditorLostFocus(object? sender, RoutedEventArgs e) => Host?.OnDetailEditorLostFocus(sender, e);

    private void OnDetailProjectPickerClicked(object? sender, RoutedEventArgs e) => Host?.OnDetailProjectPickerClicked(sender, e);

    private void OnDetailGoToProjectClicked(object? sender, RoutedEventArgs e) => Host?.OnDetailGoToProjectClicked(sender, e);

    private void OnCopyTaskFieldClicked(object? sender, RoutedEventArgs e) => Host?.OnCopyTaskFieldClicked(sender, e);

    private void OnGitHubActionClicked(object? sender, RoutedEventArgs e) => Host?.OnGitHubActionClicked(sender, e);

    private void OnMoveTaskToSpaceClicked(object? sender, RoutedEventArgs e) => Host?.OnMoveTaskToSpaceClicked(sender, e);

    private void OnDeleteTaskClicked(object? sender, RoutedEventArgs e) => Host?.OnDeleteTaskClicked(sender, e);

    internal void OnSubtaskCompletionClickedFromChecklist(object? sender, RoutedEventArgs e) => Host?.OnSubtaskCompletionClicked(sender, e);

    private async void OnDetailStatusChosen(object? sender, RoutedEventArgs e)
    {
        // The status row keeps focus, so the arrow keys can go on choosing.
        if (CanSaveDetails)
        {
            await ViewModel!.SaveSelectedAsync();
        }
    }

    // Move to space lists the spaces as they are when the menu opens.
    private void OnMoreMenuOpening(object? sender, EventArgs e)
    {
        if (ViewModel is not { } viewModel) return;
        DetailMoveMenu.Items.Clear();
        foreach (var space in viewModel.EditableSpaceItems)
        {
            var item = new MenuItem { Header = space.Title, Tag = space };
            item.Click += OnMoveTaskToSpaceClicked;
            DetailMoveMenu.Items.Add(item);
        }
        DetailMoveMenu.IsEnabled = DetailMoveMenu.Items.Count > 0;
    }

    private async void OnUseSourceDatesClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel) await viewModel.UseSourceDatesAsync();
    }

    private async void OnKeepOpenzaDatesClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel) await viewModel.KeepOpenzaDatesAsync();
    }

    private void OnDetailLabelBoxGotFocus(object? sender, RoutedEventArgs e) => DetailLabelsBox.IsDropDownOpen = true;

    private async void OnDetailLabelSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DetailLabelsBox.SelectedItem is not string label || ViewModel is not { } viewModel)
        {
            return;
        }

        var changed = viewModel.AddDetailLabels(label);
        // A suggestion picked with the mouse is still being selected in the drop-down list.
        // Clearing the box now filters that list under it, and when no suggestion is left the
        // list crashes. Clear it once the selection, and the box's own text update that it
        // queues, have finished. Text typed in the meantime is kept.
        Dispatcher.UIThread.Post(() =>
        {
            if (!string.IsNullOrEmpty(DetailLabelsBox.Text) &&
                !string.Equals(DetailLabelsBox.Text, label, StringComparison.Ordinal)) return;
            DetailLabelsBox.SelectedItem = null;
            DetailLabelsBox.Text = string.Empty;
        }, DispatcherPriority.Background);
        if (changed && CanSaveDetails)
        {
            await viewModel.SaveSelectedAsync();
        }
    }

    private async void OnDetailLabelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.OemComma) || ViewModel is not { } viewModel)
        {
            return;
        }

        var changed = viewModel.AddDetailLabels(DetailLabelsBox.Text);
        DetailLabelsBox.Text = string.Empty;
        DetailLabelsBox.SelectedItem = null;
        DetailLabelsBox.IsDropDownOpen = false;
        e.Handled = true;
        if (changed && CanSaveDetails)
        {
            await viewModel.SaveSelectedAsync();
        }
    }

    private async void OnRemoveDetailLabelClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: string label } || ViewModel is not { } viewModel || !viewModel.RemoveDetailLabel(label))
        {
            return;
        }

        if (CanSaveDetails)
        {
            await viewModel.SaveSelectedAsync();
        }
        DetailLabelsBox.Focus();
    }

    private async void OnDetailEditorSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (CanSaveDetails)
        {
            await ViewModel!.SaveSelectedAsync();
        }
    }

    private async void OnScheduleDateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!CanSaveDetails) return;
        ViewModel!.DetailScheduleDate = DetailScheduleDatePicker.SelectedDate;
        await ViewModel.SaveSelectedAsync();
    }

    private async void OnScheduleTimeChanged(object? sender, TimePickerSelectedValueChangedEventArgs e)
    {
        if (!CanSaveDetails) return;
        ViewModel!.DetailScheduleTime = DetailScheduleTimePicker.SelectedTime;
        await ViewModel.SaveSelectedAsync();
    }

    private async void OnScheduleDurationChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (!CanSaveDetails) return;
        ViewModel!.DetailScheduleDurationMinutes = DetailScheduleDurationPicker.Value;
        await ViewModel.SaveSelectedAsync();
    }

    private async void OnClearScheduleClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { HasSelectedTask: true } viewModel) return;
        var selected = viewModel.SelectedTask;
        viewModel.ClearDetailSchedule();
        // Say "Unscheduled" only once the change is saved.
        if (await viewModel.SaveSelectedAsync() && selected is not null) viewModel.CalendarDay.AnnounceUnscheduled(selected);
    }

    private async void OnReminderDateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!CanSaveDetails) return;
        ViewModel!.DetailReminderDate = DetailReminderPicker.SelectedDate;
        await ViewModel.SaveSelectedAsync();
    }

    private async void OnReminderTimeChanged(object? sender, TimePickerSelectedValueChangedEventArgs e)
    {
        if (!CanSaveDetails) return;
        ViewModel!.DetailReminderTime = DetailReminderTimePicker.SelectedTime;
        await ViewModel.SaveSelectedAsync();
    }

    private async void OnClearReminderClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel) return;
        viewModel.DetailReminder = null;
        await viewModel.SaveSelectedAsync();
    }

    private async void OnDetailDateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (CanSaveDetails && sender is CalendarDatePicker picker)
        {
            // CalendarDatePicker can raise this event before its two-way binding.
            // Capture the actual control value, including a cleared date, first.
            if (ReferenceEquals(picker, DetailDatePicker)) ViewModel!.DetailCalendarDate = picker.SelectedDate;
            else if (ReferenceEquals(picker, DetailDeadlinePicker)) ViewModel!.DetailCalendarDeadline = picker.SelectedDate;
            await ViewModel!.SaveSelectedAsync();
        }
    }
}

/// <summary>
/// What the task editor needs from the window that holds it. These actions share state
/// with the task list and the calendar, or open dialogs, so they stay with the window.
/// </summary>
public interface ITaskEditorHost
{
    /// <summary>True once the window has finished starting, so edits may be saved.</summary>
    bool IsTaskEditorReady { get; }

    void OnCloseDetailsClicked(object? sender, RoutedEventArgs e);
    void OnSubtaskCompletionClicked(object? sender, RoutedEventArgs e);
    void OnToggleCompletionClicked(object? sender, RoutedEventArgs e);
    void OnDetailEditorLostFocus(object? sender, RoutedEventArgs e);
    void OnDetailProjectPickerClicked(object? sender, RoutedEventArgs e);
    void OnDetailGoToProjectClicked(object? sender, RoutedEventArgs e);
    void OnCopyTaskFieldClicked(object? sender, RoutedEventArgs e);
    void OnGitHubActionClicked(object? sender, RoutedEventArgs e);
    void OnMoveTaskToSpaceClicked(object? sender, RoutedEventArgs e);
    void OnDeleteTaskClicked(object? sender, RoutedEventArgs e);
}
