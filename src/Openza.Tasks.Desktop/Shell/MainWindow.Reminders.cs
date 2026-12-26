using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Desktop.Services.Reminders;

namespace Openza.Tasks.Desktop.Shell;

/// <summary>Quiet reminders: one notification at the time that was set, snooze, and an off switch.</summary>
public partial class MainWindow
{
    private readonly DispatcherTimer _reminderTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private IReminderNotifier? _reminderNotifier;
    private ReminderCoordinator? _reminders;
    private bool _updatingReminderSettings;

    /// <summary>Set by the app; tests supply their own, or none so nothing reaches the desktop.</summary>
    internal Func<IReminderNotifier?> ReminderNotifierFactory { get; set; } = static () => null;

    /// <summary>The reminders shown in the line above the list, oldest first.</summary>
    internal IReadOnlyList<PendingReminder> EarlierReminders => _reminders?.Earlier ?? [];

    private async Task StartRemindersAsync()
    {
        if (ViewModel.ReminderStore is not { } store || (_reminderNotifier ??= ReminderNotifierFactory()) is not { } notifier) return;
        _reminders = new ReminderCoordinator(store, notifier, () => _preferencesStore.Load().RemindersEnabled);
        notifier.Acted += OnReminderActed;
        _reminderTimer.Tick += OnReminderTick;
        Closed += (_, _) => DisposeReminders();
        ViewModel.PropertyChanged += OnReminderTaskOpened;
        UpdateReminderSettings();
        await RefreshRemindersAsync();
        if (_initialized) _reminderTimer.Start();
    }

    /// <summary>
    /// Answers that arrived before the window was ready, such as the one Openza was started with. Runs
    /// after the last screen is restored, so an opened task stays in front.
    /// </summary>
    private async Task HandleWaitingReminderActionsAsync()
    {
        if (_reminders is null) return;
        while (ReminderActivations.TryTake() is { } waiting) await HandleReminderActionAsync(waiting);
        if (_quitAfterSnooze && !KeepsRunningByTheClock && !IsVisible)
        {
            QuitFromClock();
        }
    }

    private void DisposeReminders()
    {
        _reminderTimer.Stop();
        _reminderTimer.Tick -= OnReminderTick;
        if (_reminderNotifier is null) return;
        ViewModel.PropertyChanged -= OnReminderTaskOpened;
        _reminderNotifier.Acted -= OnReminderActed;
        _reminderNotifier.Dispose();
        _reminderNotifier = null;
        _reminders = null;
    }

    private async void OnReminderTaskOpened(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ViewModel.SelectedTask) || ViewModel.SelectedTask is not { } task || _reminders is null) return;
        try
        {
            await _reminders.TaskOpenedAsync(task.Task.Id);
            UpdateEarlierReminderLine();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Could not settle a reminder: {0}", exception.Message);
        }
    }

    private async void OnReminderTick(object? sender, EventArgs e) => await RefreshRemindersAsync();

    internal async Task RefreshRemindersAsync()
    {
        if (_reminders is null) return;
        try
        {
            await _reminders.RefreshAsync();
            UpdateEarlierReminderLine();
        }
        catch (Exception exception)
        {
            // The next tick tries again.
            System.Diagnostics.Trace.TraceWarning("Could not read reminders: {0}", exception.Message);
        }
    }

    private void UpdateEarlierReminderLine()
    {
        var earlier = EarlierReminders;
        EarlierReminderLine.IsVisible = earlier.Count > 0;
        if (earlier.Count == 0) return;
        var first = earlier[0];
        var local = first.At.ToLocalTime();
        var when = local.Date == DateTime.Today ? local.ToString("HH:mm") : $"{local:ddd d MMM, HH:mm}";
        var more = earlier.Count == 1 ? string.Empty : $" and {earlier.Count - 1} more";
        EarlierReminderText.Text = $"Earlier reminder: {first.Title} ({when}){more}";
    }

    private void OnReminderActed(ReminderAction action) =>
        Dispatcher.UIThread.Post(async () => await HandleReminderActionAsync(action));

    internal async Task HandleReminderActionAsync(ReminderAction action)
    {
        if (_reminders is null) return;
        try
        {
            if (action.Kind == ReminderActionKind.Snooze)
                await _reminders.SnoozeAsync(action.TaskId, action.At, action.Snooze);
            else
            {
                if (await OpenReminderTaskAsync(action.TaskId))
                    await _reminders.DismissAsync(action.TaskId, action.At);
            }
            UpdateEarlierReminderLine();
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Could not act on a reminder: {0}", exception.Message);
        }
    }

    private async Task<bool> OpenReminderTaskAsync(string taskId)
    {
        ShowFromClock();
        if (!await ViewModel.SaveSelectedAsync()) return false;
        ShowTaskWorkspace();
        var opened = await ViewModel.OpenTaskByIdAsync(taskId);
        UpdateConnectedPaneForCurrentView(autoOpen: false);
        UpdateWorkbenchLayout();
        return opened;
    }

    private async void OnOpenEarlierReminderClicked(object? sender, RoutedEventArgs e)
    {
        if (EarlierReminders.Count > 0)
            await HandleReminderActionAsync(new ReminderAction(EarlierReminders[0].TaskId, EarlierReminders[0].At, ReminderActionKind.Open));
    }

    private async void OnDismissEarlierRemindersClicked(object? sender, RoutedEventArgs e)
    {
        if (_reminders is null) return;
        try
        {
            foreach (var reminder in EarlierReminders.ToArray())
                await _reminders.DismissAsync(reminder.TaskId, reminder.At);
            UpdateEarlierReminderLine();
        }
        catch (Exception exception)
        {
            ViewModel.ReportError($"Could not dismiss the reminder: {exception.Message}");
        }
    }

    private void UpdateReminderSettings()
    {
        _updatingReminderSettings = true;
        try
        {
            RemindersCard.IsVisible = _reminderNotifier is not null;
            RemindersToggle.IsChecked = _preferencesStore.Load().RemindersEnabled;
            RemindersText.Text = _reminderNotifier?.ShowsWhenClosed == true
                ? "One notification at the time you set, even when Openza is closed. Turn off to keep reminder times without notifications."
                : "One notification at the time you set, while Openza is open or running by the clock. Turn off to keep reminder times without notifications.";
        }
        finally { _updatingReminderSettings = false; }
    }

    private async void OnRemindersChanged(object? sender, RoutedEventArgs e)
    {
        if (_updatingReminderSettings || !_initialized) return;
        var enabled = RemindersToggle.IsChecked == true;
        try
        {
            await _preferencesStore.UpdateAsync(preferences => preferences with { RemindersEnabled = enabled });
        }
        catch (Exception exception)
        {
            ViewModel.ReportError($"Could not save the reminder setting: {exception.Message}");
            UpdateReminderSettings();
            return;
        }
        await RefreshRemindersAsync();
    }
}
