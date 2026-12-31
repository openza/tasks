using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.ComponentModel;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Services;
using Openza.Tasks.Desktop.Commands;
using Openza.Tasks.Desktop.Dialogs;
using Openza.Tasks.Desktop.Connected;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.Settings;
using Openza.Tasks.Desktop.ViewModels;
using Openza.Tasks.Desktop.Views;

namespace Openza.Tasks.Desktop.Shell;

public sealed partial class MainWindow : Window, ITaskEditorHost
{
    private const double ExpandedNavigationWidth = 208;
    private const double CompactNavigationWidth = 64;
    private bool _initialized;
    private bool _changingNavigation;
    private bool _changingTaskSelection;
    private bool _reconcilingTaskRows;
    private (TaskListKind? Kind, string? ProjectId, bool Timeline) _taskSelectionContext;
    private bool _calendarTodayCompletionPointerPending;
    private bool _calendarTodayCompletionAutosavePending;
    private int? _calendarTodayCompletionPointerId;
    private long _calendarTodayCompletionPointerGeneration;
    private readonly SemaphoreSlim _taskSelectionGate = new(1, 1);
    private bool _connectedPaneOpen;
    private bool _navigationCollapsed;
    // A task open beside the projects list shrinks the sidebar to icons, so projects and tasks keep their room.
    private bool _reviewCompactsNavigation;
    private bool _navigationKeptOpen;
    private bool _narrowProjectsOpen;
    private bool _automaticSyncRunning;
    private bool _taskCompletionInProgress;
    private bool _listSearchOpen;
    private bool _changingListFilters;
    private bool _applyingListOptions;
    private bool _pendingListOptionsApply;
    private bool _closingAfterSave;
    private Size _normalWindowSize;
    private readonly DesktopPreferencesStore _preferencesStore;
    private readonly DispatcherTimer _automaticSyncTimer = new()
    {
        Interval = TimeSpan.FromMinutes(5),
    };
    // Sends an edit to Personal Cloud soon after it is made, so a phone need not wait five minutes.
    private readonly DispatcherTimer _editSyncTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _editSyncChecking;
    private readonly DispatcherTimer _statusHideTimer = new()
    {
        Interval = TimeSpan.FromSeconds(4),
    };
    private readonly DispatcherTimer _syncNoticeTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    // A quick read shows nothing; only a slow one gets the progress line.
    private readonly DispatcherTimer _listProgressTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _taskSearchTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(250),
    };
    private readonly DispatcherTimer _calendarClockTimer = new()
    {
        Interval = TimeSpan.FromMinutes(1),
    };
    private readonly DispatcherTimer _oneDriveCheckTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    // Notices a new day, so "Today", "Tomorrow" and the date beside Today stay true.
    private readonly DispatcherTimer _dayTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private DateTime _shownDay = DateTime.Today;
    private readonly DispatcherTimer _cloudPauseTimer = new();
    private readonly DispatcherTimer _databaseChangeTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private TaskDatabaseChangeMonitor? _databaseChangeMonitor;
    private bool _confirmingRestore;
    public MainWindow()
        : this(new MainWindowViewModel(new SqliteTaskStore(DesktopDataPaths.DatabasePath)))
    {
    }

    public MainWindow(MainWindowViewModel viewModel)
    {
        _preferencesStore = viewModel.PreferencesStore;
        InitializeComponent();
        // The list of Settings parts sits beside the page and shows with it, at once.
        SettingsWorkspace.PropertyChanged += (_, change) =>
        {
            if (change.Property == IsVisibleProperty) SettingsHost.IsVisible = SettingsWorkspace.IsVisible;
        };
        InitializeQuickAdd();
        InitializeShortcuts();
        TaskList.AddHandler(KeyDownEvent, OnTaskListKeyDownTunnel, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnWindowKeyDownTunnel, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        ViewModel = viewModel;
        DataContext = viewModel;
        var windowPreferences = _preferencesStore.Load();
        Width = double.IsFinite(windowPreferences.WindowWidth) ? Math.Clamp(windowPreferences.WindowWidth, 640, 7680) : 1440;
        Height = double.IsFinite(windowPreferences.WindowHeight) ? Math.Clamp(windowPreferences.WindowHeight, 480, 4320) : 800;
        _normalWindowSize = new Size(Width, Height);
        WindowState = windowPreferences.WindowMaximized ? WindowState.Maximized : WindowState.Normal;
        TaskEditor.Host = this;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.PublishTaskRows = PublishTaskRows;
        ViewModel.ReplaceTaskRows = update => PublishTaskRows(() =>
        {
            TaskList.Selection.Clear();
            update();
            ShowNewListFromTop();
        });
        _taskSelectionContext = (ViewModel.SelectedNavigation?.Kind, ViewModel.SelectedProject?.Project.Id, ViewModel.IsCalendarTimelineView);
        TaskList.SelectionCleared += OnTaskSelectionCleared;
        var rowFold = new TaskRowFold(TaskList);
        ViewModel.FoldRows = rowFold.FoldAsync;
        CalendarDayView.TaskSelected += OnCalendarTaskSelected;
        CalendarDayView.TaskSelectionChanged += (_, _) => UpdateTaskSelectionLayout();
        CalendarDayView.TaskSelectionCleared += OnTaskSelectionCleared;
        CalendarDayView.GoToProjectRequested += OnCalendarGoToProjectRequested;
        CalendarDayView.BlockPickerRequested += OnCalendarBlockPickerRequested;
        CalendarDayView.BlockPickerRequestFailed += OnCalendarBlockPickerRequestFailed;
        CalendarDayView.BlockScheduleChangeRequested += OnCalendarBlockScheduleChangeRequested;
        CalendarDayView.TaskDateChangeRequested += async (task, date) =>
        {
            if (await ViewModel.SaveSelectedAsync()) await ViewModel.SetTaskDateFromRowAsync(task, date);
        };
        CalendarDayView.BlockEditRequested += OnCalendarBlockEditRequested;
        CalendarDayView.TodayTaskCompletionRequested += OnCalendarTodayTaskCompletionRequested;
        AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(InputElement.PointerCaptureLostEvent, OnPointerCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
        _automaticSyncTimer.Tick += OnAutomaticSyncTick;
        _editSyncTimer.Tick += OnEditSyncTick;
        _statusHideTimer.Tick += OnStatusHideTick;
        // The full time starts again when the pointer or focus leaves.
        StatusOverlay.PointerExited += (_, _) => RestartStatusHideTimer();
        StatusOverlay.LostFocus += (_, _) => RestartStatusHideTimer();
        _syncNoticeTimer.Tick += OnSyncNoticeTick;
        _listProgressTimer.Tick += OnListProgressTick;
        _taskSearchTimer.Tick += OnTaskSearchTick;
        _calendarClockTimer.Tick += OnCalendarClockTick;
        _cloudPauseTimer.Tick += OnCloudPauseTick;
        _oneDriveCheckTimer.Tick += OnOneDriveCheckTick;
        _databaseChangeTimer.Tick += OnDatabaseChangeTick;
        _dayTimer.Tick += OnDayTimerTick;
        _dayTimer.Start();
    }

    private void OnDayTimerTick(object? sender, EventArgs e)
    {
        if (DateTime.Today == _shownDay) return;
        _shownDay = DateTime.Today;
        ViewModel.RefreshForNewDay();
        TaskEditor.RefreshFriendlyDates();
    }

    public MainWindowViewModel ViewModel { get; }

    bool ITaskEditorHost.IsTaskEditorReady => _initialized;

    private async void OnOpened(object? sender, EventArgs e)
    {
        if (_initialized)
        {
            return;
        }

        string? recoveryError = null;
        try
        {
            if (await ViewModel.FindStartupRecoveryAsync() is { } recovery &&
                await new ConfirmWindow("Restore previous tasks?", "This database is empty. A previous local restore point is available. Restore it before continuing?", "Restore", showCancel: true).ShowDialog<bool>(this))
            {
                if (!await ViewModel.RestoreDatabaseAsync(recovery.Path)) recoveryError = ViewModel.StatusMessage;
                else if (ViewModel.LastRestore is { Notice: not null } result) await new ConfirmWindow("Backup restored", string.Join("\n\n", result.NoticeParagraphs), "Close", showCancel: false).ShowDialog<bool>(this);
            }
        }
        catch (Exception exception)
        {
            recoveryError = $"Startup recovery failed: {exception.Message}";
        }
        if (!await ViewModel.InitializeAsync()) return;
        AutomaticSyncToggle.IsChecked = ViewModel.AutomaticSyncEnabled;
        _initialized = true;
        StartQuickAdd();
        await StartRemindersAsync();
        if (!_initialized) return;
        // A click made during startup moved a highlight and nothing else.
        ShowWantedInControls();
        if (File.Exists(ViewModel.DatabasePath))
        {
            _databaseChangeMonitor = new TaskDatabaseChangeMonitor(ViewModel.DatabasePath);
            _databaseChangeTimer.Start();
        }
        UpdateConnectedPaneForCurrentView(autoOpen: true);
        UpdateWorkbenchLayout();
        await ViewModel.RunDeferredStartupAsync();
        if (!_initialized) return;
        UpdateAutomaticSyncTimer();
        if (recoveryError is not null)
        {
            ViewModel.ReportError(recoveryError);
            await HandleWaitingReminderActionsAsync();
            await InitializeWhatsNewAsync();
            return;
        }
        await ViewModel.ShowWindowsMoveNoticeAsync();
        if (ViewModel.SessionCloudNotice is { } sessionNotice) ViewModel.ReportError(sessionNotice);
        if (ViewModel.StartupView == "Settings")
        {
            // Opening Settings during startup also saves it as the last view. Do not open it again.
            if (!SettingsWorkspace.IsVisible) OnSettingsClicked(this, new RoutedEventArgs());
        }
        else if (ViewModel.StartupView == "Sync") OnSyncNavigationClicked(this, new RoutedEventArgs());
        await HandleWaitingReminderActionsAsync();
        await InitializeWhatsNewAsync();
        if (ViewModel.AutomaticSyncEnabled) OnAutomaticSyncTick(this, EventArgs.Empty);
        else await ViewModel.UploadCloudBackupsAsync(createNew: false);
    }

    private async void OnAutomaticSyncTick(object? sender, EventArgs e)
    {
        if (!_initialized || ViewModel.IsFinishingStartup || _automaticSyncRunning)
        {
            return;
        }

        _automaticSyncRunning = true;
        try
        {
            await ViewModel.RunAutomaticTodoistSyncAsync();
            await ViewModel.UploadCloudBackupsAsync(createNew: false);
        }
        finally
        {
            _automaticSyncRunning = false;
        }
    }

    private async void OnEditSyncTick(object? sender, EventArgs e)
    {
        if (!_initialized || ViewModel.IsFinishingStartup || ViewModel.IsSyncing || _automaticSyncRunning || _editSyncChecking)
        {
            return;
        }

        _editSyncChecking = true;
        try
        {
            var newest = await ViewModel.GetNewestPendingPersonalCloudChangeAsync();
            if (ViewModel.EditSync.ShouldSync(newest, DateTimeOffset.UtcNow))
            {
                // Marked here too, so a sync that is turned away is not asked for again every few seconds.
                ViewModel.EditSync.SyncStarting(newest, DateTimeOffset.UtcNow);
                OnAutomaticSyncTick(this, EventArgs.Empty);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Only an early start: the five-minute sync still sends the change and reports any problem.
        }
        finally
        {
            _editSyncChecking = false;
        }
    }

    private async void OnAutomaticSyncChanged(object? sender, RoutedEventArgs e)
    {
        if (!_initialized)
        {
            return;
        }

        var enabled = AutomaticSyncToggle.IsChecked == true;
        ViewModel.SetAutomaticSyncEnabled(enabled);
        await _preferencesStore.UpdateAsync(preferences => preferences with { AutomaticSyncEnabled = enabled });
        UpdateAutomaticSyncTimer();
        if (enabled) OnAutomaticSyncTick(this, EventArgs.Empty);
    }

    private void UpdateAutomaticSyncTimer()
    {
        if (ViewModel.AutomaticSyncEnabled)
        {
            _automaticSyncTimer.Start();
            _editSyncTimer.Start();
        }
        else
        {
            _automaticSyncTimer.Stop();
            _editSyncTimer.Stop();
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _initialized = false;
        _databaseChangeTimer.Stop();
        _databaseChangeTimer.Tick -= OnDatabaseChangeTick;
        _databaseChangeMonitor?.Dispose();
        _automaticSyncTimer.Stop();
        _automaticSyncTimer.Tick -= OnAutomaticSyncTick;
        _editSyncTimer.Stop();
        _editSyncTimer.Tick -= OnEditSyncTick;
        _statusHideTimer.Stop();
        _statusHideTimer.Tick -= OnStatusHideTick;
        _syncNoticeTimer.Stop();
        _syncNoticeTimer.Tick -= OnSyncNoticeTick;
        _listProgressTimer.Stop();
        _listProgressTimer.Tick -= OnListProgressTick;
        _taskSearchTimer.Stop();
        _taskSearchTimer.Tick -= OnTaskSearchTick;
        _calendarClockTimer.Stop();
        _calendarClockTimer.Tick -= OnCalendarClockTick;
        _dayTimer.Stop();
        _dayTimer.Tick -= OnDayTimerTick;
        _cloudPauseTimer.Stop();
        _cloudPauseTimer.Tick -= OnCloudPauseTick;
        _oneDriveCheckTimer.Stop();
        _oneDriveCheckTimer.Tick -= OnOneDriveCheckTick;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
        RemoveHandler(InputElement.PointerReleasedEvent, OnPointerReleased);
        RemoveHandler(InputElement.PointerCaptureLostEvent, OnPointerCaptureLost);
    }

    private async void OnDatabaseChangeTick(object? sender, EventArgs e)
    {
        if (!_initialized || _databaseChangeMonitor?.TakeChange() != true) return;
        _databaseChangeTimer.Stop();
        try
        {
            await ViewModel.RefreshExternalTaskChangesAsync();
            await RefreshRemindersAsync();
            if (SettingsWorkspace.IsVisible || SyncWorkspace.IsVisible)
            {
                // Conflicts first: an emptied queue alone would read as "Connected".
                await ViewModel.RefreshPersonalCloudTaskConflictsAsync(onlyIfChanged: true);
                await ViewModel.RefreshCloudBacklogAsync();
            }
            // Another window or the CLI may, for example, have made a kept change sendable.
            if (SyncWorkspace.IsVisible) await ViewModel.RefreshSyncPageAsync();
        }
        catch (Microsoft.Data.Sqlite.SqliteException exception)
        {
            // The next change reads again.
            System.Diagnostics.Trace.TraceWarning("Could not read Personal Cloud changes: {0}", exception.SqliteErrorCode);
        }
        finally
        {
            if (_initialized) _databaseChangeTimer.Start();
        }
    }

    private async void OnCloudPauseTick(object? sender, EventArgs e)
    {
        _cloudPauseTimer.Stop();
        try { await ViewModel.RefreshPersonalCloudPauseAsync(); }
        catch (Exception exception) { System.Diagnostics.Trace.TraceWarning("Could not read the Personal Cloud pause: {0}", exception.GetType().Name); }
        finally { if (_initialized) WatchCloudPause(); }
    }

    /// <summary>Reads the pause again when it may have ended, at most a minute later in case the clock changed.</summary>
    private void WatchCloudPause()
    {
        _cloudPauseTimer.Stop();
        if (!ViewModel.IsPersonalCloudPaused) return;
        var wait = (ViewModel.PersonalCloudPauseEndsAt ?? DateTimeOffset.MaxValue) - DateTimeOffset.UtcNow;
        _cloudPauseTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(wait.TotalSeconds, 1, 60));
        _cloudPauseTimer.Start();
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closingAfterSave || !_initialized)
        {
            return;
        }

        e.Cancel = true;
        ViewModel.ConnectedAdoptionProgress.Stop();
        if (!await SaveProjectNotesEditorAsync() || !await ViewModel.SaveSelectedAsync())
        {
            return;
        }
        // Windows keeps the schedule while Openza is closed, so it must match what was just saved.
        await RefreshRemindersAsync();

        // With quick add on, closing the window keeps Openza by the clock; Quit on its icon closes it.
        if (e.CloseReason == WindowCloseReason.WindowClosing && KeepsRunningByTheClock)
        {
            Hide();
            return;
        }

        _closingAfterSave = true;
        var bounds = WindowState == WindowState.Normal ? Bounds.Size : _normalWindowSize;
        await _preferencesStore.UpdateAsync(preferences => preferences with
        {
            WindowWidth = bounds.Width > 0 ? bounds.Width : preferences.WindowWidth,
            WindowHeight = bounds.Height > 0 ? bounds.Height : preferences.WindowHeight,
            WindowMaximized = WindowState == WindowState.Maximized,
        });
        Close();
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (WindowState == WindowState.Normal && _initialized) _normalWindowSize = e.NewSize;
        UpdateWorkbenchLayout();
    }

    private void OnNavigationCollapseClicked(object? sender, RoutedEventArgs e)
    {
        // While a review shrinks the sidebar on its own, the button opens it again and keeps it open.
        if (_reviewCompactsNavigation && !_navigationCollapsed)
            _navigationKeptOpen = !_navigationKeptOpen;
        else
        {
            _navigationCollapsed = !_navigationCollapsed;
            _navigationKeptOpen = false;
        }
        UpdateWorkbenchLayout();
    }

    private void ApplyNavigationWidth(bool compact)
    {
        ShellGrid.Classes.Set("navigation-compact", compact);
        ShellGrid.ColumnDefinitions[0].Width = new GridLength(compact ? CompactNavigationWidth : ExpandedNavigationWidth);
        var label = compact ? "Expand navigation" : "Collapse navigation";
        ToolTip.SetTip(NavigationCollapseButton, label);
        Avalonia.Automation.AutomationProperties.SetName(NavigationCollapseButton, label);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.SelectedProject)) UpdateProjectNotesView();
        if (e.PropertyName == nameof(MainWindowViewModel.IsPersonalCloudPaused)) WatchCloudPause();

        if (e.PropertyName is nameof(MainWindowViewModel.StatusMessage) or
            nameof(MainWindowViewModel.IsTaskActionBusy) or
            nameof(MainWindowViewModel.CanUndoTaskDeletion) or
            nameof(MainWindowViewModel.ShowUndoTaskBulkAction) or
            nameof(MainWindowViewModel.IsStatusMessagePersistent))
        {
            TaskStatusRow.IsVisible = ViewModel.IsTaskActionBusy || !string.IsNullOrWhiteSpace(ViewModel.StatusMessage);
            UndoTaskDeleteButton.IsVisible = !ViewModel.IsTaskActionBusy && ViewModel.CanUndoTaskDeletion;
            UpdateStatusOverlay();
            RestartStatusHideTimer();
        }
        if (ViewModel.HasSetupChecklist && e.PropertyName is nameof(MainWindowViewModel.AutomaticSyncEnabled) or
            nameof(MainWindowViewModel.TodoistConnectionText) or nameof(MainWindowViewModel.HasNoTodoistRoutingRules) or
            nameof(MainWindowViewModel.MicrosoftConnectionText) or nameof(MainWindowViewModel.GitHubConnectionText) or
            nameof(MainWindowViewModel.OneDriveEnabled))
            _ = ViewModel.RefreshSetupChecklistAsync();
        // The note about the Windows move loses a line as each thing is turned back on.
        if (e.PropertyName is nameof(MainWindowViewModel.AutomaticSyncEnabled) or nameof(MainWindowViewModel.TodoistConnectionText) or
            nameof(MainWindowViewModel.MicrosoftConnectionText) or nameof(MainWindowViewModel.GitHubConnectionText) or
            nameof(MainWindowViewModel.OneDriveEnabled))
            _ = ViewModel.ShowWindowsMoveNoticeAsync(onlyUpdate: true);
        if (e.PropertyName is nameof(MainWindowViewModel.SyncNotice) or nameof(MainWindowViewModel.IsSyncPhaseRunning))
        {
            SyncNoticeRow.IsVisible = !string.IsNullOrWhiteSpace(ViewModel.SyncNotice);
            UpdateStatusOverlay();
            _syncNoticeTimer.Stop();
            if (!ViewModel.IsSyncPhaseRunning && SyncNoticeRow.IsVisible) _syncNoticeTimer.Start();
        }

        if (e.PropertyName == nameof(MainWindowViewModel.IsStatusMessagePersistent))
            _ = UpdateWhatsNewBannerAsync();

        if (e.PropertyName == nameof(MainWindowViewModel.IsListPending))
        {
            if (!ViewModel.IsListPending)
            {
                _listProgressTimer.Stop();
                ListProgressBar.IsVisible = false;
            }
            else if (!_listProgressTimer.IsEnabled)
                _listProgressTimer.Start();
        }

        if (e.PropertyName is nameof(MainWindowViewModel.SelectedNavigation) or
            nameof(MainWindowViewModel.SelectedProject) or
            nameof(MainWindowViewModel.IsCalendarTimelineView))
        {
            // A refresh raises these even when the view has not changed; the selection stays then.
            var context = (ViewModel.SelectedNavigation?.Kind, ViewModel.SelectedProject?.Project.Id, ViewModel.IsCalendarTimelineView);
            if (context != _taskSelectionContext)
            {
                _taskSelectionContext = context;
                if (TaskList.IsSelectingTasks) TaskList.ResetTaskSelection();
                CalendarDayView.ResetTaskSelection();
                UpdateTaskSelectionLayout();
            }
        }

        if (e.PropertyName is nameof(MainWindowViewModel.SelectedNavigation) or
            nameof(MainWindowViewModel.SelectedProject) or
            nameof(MainWindowViewModel.SelectedTask) or
            nameof(MainWindowViewModel.IsCalendarDayView) or
            nameof(MainWindowViewModel.IsCalendarWeekView) or
            nameof(MainWindowViewModel.IsCalendarTimelineView) or
            nameof(MainWindowViewModel.CanReturnFromProject))
        {
            if (!ViewModel.CanReturnFromProject)
                _showProjectJumpList = false;
            UpdateWorkbenchLayout();
        }

        if (e.PropertyName == nameof(MainWindowViewModel.IsCalendarTimelineView) && ViewModel.IsCalendarTimelineView)
        {
            ViewModel.RefreshCalendarTime();
            _calendarClockTimer.Start();
            CalendarDayView.ScrollToCurrentTime();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.IsCalendarTimelineView))
        {
            _calendarClockTimer.Stop();
        }

        if (e.PropertyName == nameof(MainWindowViewModel.ConnectedTaskCount))
        {
            UpdateConnectedPaneForCurrentView(autoOpen: true);
            UpdateWorkbenchLayout();
        }
    }

    private bool StatusOffersUndo => ViewModel.CanUndoTaskDeletion || ViewModel.ShowUndoTaskBulkAction;

    private void RestartStatusHideTimer()
    {
        _statusHideTimer.Stop();
        if (ViewModel.IsTaskActionBusy || ViewModel.IsStatusMessagePersistent || string.IsNullOrWhiteSpace(ViewModel.StatusMessage)) return;
        _statusHideTimer.Interval = TimeSpan.FromSeconds(StatusOffersUndo ? 10 : 4);
        _statusHideTimer.Start();
    }

    private void OnStatusHideTick(object? sender, EventArgs e)
    {
        _statusHideTimer.Stop();
        if (ViewModel.IsTaskActionBusy || ViewModel.IsStatusMessagePersistent) return;
        // Undo stays while the pointer or keyboard focus is on its message.
        if (StatusOffersUndo && (StatusOverlay.IsPointerOver || StatusOverlay.IsKeyboardFocusWithin))
        {
            _statusHideTimer.Start();
            return;
        }
        // Cleared, not only hidden: a later change of view or busy state must not bring it back.
        ViewModel.DismissStatusMessage();
    }

    private void OnSyncNoticeTick(object? sender, EventArgs e)
    {
        _syncNoticeTimer.Stop();
        if (!ViewModel.IsSyncPhaseRunning) ViewModel.ClearSyncNotice();
    }

    private void OnListProgressTick(object? sender, EventArgs e)
    {
        _listProgressTimer.Stop();
        ListProgressBar.IsVisible = ViewModel.IsListPending;
    }

    private void UpdateStatusOverlay() =>
        StatusOverlay.IsVisible = !_globalSearchOpen && (TaskStatusRow.IsVisible || SyncNoticeRow.IsVisible);

    private void OnCalendarClockTick(object? sender, EventArgs e) => ViewModel.RefreshCalendarTime();

    private void UpdateWorkbenchLayout()
    {
        if (ClientSize.Width <= 0)
        {
            return;
        }

        var showProjects = TaskWorkspace.IsVisible &&
            (ViewModel.SelectedProject is not null ||
                ViewModel.SelectedNavigation?.Kind is TaskListKind.Open or TaskListKind.NoProject);
        var showDetails = TaskWorkspace.IsVisible && ViewModel.HasSelectedTask && !_connectedPaneOpen &&
            !ViewModel.IsRecentlyDeletedView && ActiveTaskListSelectionCount < 2;
        // Weekly review: projects, their tasks and the open task sit side by side; only the sidebar gives way.
        _reviewCompactsNavigation = showProjects && showDetails && ClientSize.Width - CompactNavigationWidth >= 900;
        if (!_reviewCompactsNavigation) _navigationKeptOpen = false;
        var compactNavigation = _navigationCollapsed || (_reviewCompactsNavigation && !_navigationKeptOpen);
        ApplyNavigationWidth(compactNavigation);
        var navigationWidth = compactNavigation ? CompactNavigationWidth : ExpandedNavigationWidth;
        var width = Math.Max(0, ClientSize.Width - navigationWidth);
        var narrow = width < 900;
        if (narrow && _showProjectJumpList)
            showDetails = false;
        var secondaryWidth = _connectedPaneOpen || (showDetails && !showProjects) ? Math.Clamp(width * 0.4, 440, 520) : showDetails ? 440 : 0;
        // Project names get room to show whole; beside an open task the projects list narrows before the
        // task list gets too narrow for readable titles, and steps aside only when even that won't fit.
        var projectWidth = !showProjects ? 0
            : secondaryWidth == 0 ? Math.Min(400, width * 0.4)
            : width - secondaryWidth - 420 >= 260 ? Math.Min(400, width - secondaryWidth - 420) : 0;
        var narrowProjectWidth = narrow && showProjects && _narrowProjectsOpen ? Math.Min(400, width * 0.42) : 0;
        var listWidth = narrow ? width - narrowProjectWidth : width - secondaryWidth - projectWidth;
        // Date and More stay on pointing unless the list is too narrow for them; More is also the right-click menu.
        TaskList.Classes.Set("hide-row-actions", listWidth < 480);
        // A narrow list (an open task beside it) leaves the project out of rows; the open task names it.
        TaskList.Classes.Set("narrow-rows", listWidth < 640);
        // A wide list has room for most project names in full.
        TaskList.Classes.Set("wide-rows", listWidth >= 1000);
        UpdateTaskFilterLayout(listWidth < 1000);
        Grid.SetRow(TaskHeaderCommands, narrowProjectWidth > 0 ? 2 : 0);
        Grid.SetRowSpan(TaskHeaderCommands, 1);
        Grid.SetColumn(TaskHeaderCommands, narrowProjectWidth > 0 ? 0 : 1);
        Grid.SetColumnSpan(TaskHeaderCommands, narrowProjectWidth > 0 ? 2 : 1);

        ProjectsCommand.IsVisible = narrow && showProjects && !showDetails && !_connectedPaneOpen;
        TaskEditor.CoversList = narrow && showDetails;

        if (narrow && (showDetails || _connectedPaneOpen))
        {
            WorkbenchGrid.ColumnDefinitions[0].Width = new GridLength(0);
            WorkbenchGrid.ColumnDefinitions[1].Width = new GridLength(0);
            WorkbenchGrid.ColumnDefinitions[2].Width = showDetails
                ? new GridLength(1, GridUnitType.Star)
                : new GridLength(0);
            WorkbenchGrid.ColumnDefinitions[3].Width = _connectedPaneOpen
                ? new GridLength(1, GridUnitType.Star)
                : new GridLength(0);
            ProjectsPane.IsVisible = false;
            TaskListPane.IsVisible = false;
            DetailsPane.IsVisible = showDetails;
            ConnectedPane.IsVisible = _connectedPaneOpen;
            return;
        }

        if (narrow)
        {
            WorkbenchGrid.ColumnDefinitions[0].Width = new GridLength(narrowProjectWidth);
            WorkbenchGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            WorkbenchGrid.ColumnDefinitions[2].Width = new GridLength(0);
            WorkbenchGrid.ColumnDefinitions[3].Width = new GridLength(0);
            ProjectsPane.IsVisible = showProjects && _narrowProjectsOpen;
            if (ProjectsPane.IsVisible) UpdateProjectOptionsNotice();
            TaskListPane.IsVisible = true;
            DetailsPane.IsVisible = false;
            ConnectedPane.IsVisible = false;
            return;
        }

        _narrowProjectsOpen = false;

        WorkbenchGrid.ColumnDefinitions[0].Width = new GridLength(projectWidth);
        WorkbenchGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
        WorkbenchGrid.ColumnDefinitions[2].Width = showDetails
            ? new GridLength(secondaryWidth)
            : new GridLength(0);
        WorkbenchGrid.ColumnDefinitions[3].Width = _connectedPaneOpen
            ? new GridLength(secondaryWidth)
            : new GridLength(0);
        ProjectsPane.IsVisible = projectWidth > 0;
        if (ProjectsPane.IsVisible) UpdateProjectOptionsNotice();
        TaskListPane.IsVisible = true;
        DetailsPane.IsVisible = showDetails;
        ConnectedPane.IsVisible = _connectedPaneOpen;
    }

    private void OnProjectsCommandClicked(object? sender, RoutedEventArgs e)
    {
        _narrowProjectsOpen = !_narrowProjectsOpen;
        UpdateWorkbenchLayout();
    }

    private void OnCalendarListViewClicked(object? sender, RoutedEventArgs e) => ViewModel.SetCalendarViewMode(CalendarViewMode.List);

    private void OnCalendarDayViewClicked(object? sender, RoutedEventArgs e) => ViewModel.SetCalendarViewMode(CalendarViewMode.Day);

    private void OnCalendarWeekViewClicked(object? sender, RoutedEventArgs e) => ViewModel.SetCalendarViewMode(CalendarViewMode.Week);

    private void OnCalendarTodayPanelClicked(object? sender, RoutedEventArgs e) => ViewModel.ToggleCalendarTodayPanel();

    private async void OnCalendarTaskSelected(object? sender, TaskListItemViewModel task)
    {
        if (await SelectTaskAfterSavingAsync(task))
        {
            UpdateWorkbenchLayout();
        }
    }

    private async Task OnCalendarBlockPickerRequested(DateTimeOffset start)
    {
        var dialog = new CalendarBlockPickerWindow(ViewModel.CalendarDay, start);
        if (await dialog.ShowDialog<CalendarBlockPickerResult?>(this) is not { } result) return;
        await ViewModel.SetCalendarTaskScheduleAsync(result.Item, result.Start, result.End);
    }

    private void OnCalendarBlockPickerRequestFailed(Exception exception) =>
        ViewModel.ReportError($"Could not complete the time block request: {exception.Message}");

    private async Task OnCalendarBlockEditRequested(TaskListItemViewModel task, DateTimeOffset start, DateTimeOffset end)
    {
        var durationMinutes = (int)Math.Clamp(Math.Round((end - start).TotalMinutes), 1, int.MaxValue);
        var dialog = new CalendarBlockPickerWindow(ViewModel.CalendarDay, start, task, durationMinutes);
        if (await dialog.ShowDialog<CalendarBlockPickerResult?>(this) is not { } result) return;
        await ViewModel.SetCalendarTaskScheduleAsync(result.Item, result.Start, result.End);
    }

    private Task OnCalendarBlockScheduleChangeRequested(TaskListItemViewModel task, DateTimeOffset? start, DateTimeOffset? end) =>
        ViewModel.SetCalendarTaskScheduleAsync(task, start, end);

    private async Task<bool> OnCalendarTodayTaskCompletionRequested(TaskListItemViewModel task)
    {
        ClearCalendarTodayCompletionPointerState();
        if (_taskCompletionInProgress) return task.Task.IsCompleted;
        _taskCompletionInProgress = true;
        try
        {
            // The ring completes the task where it is, without opening it. Edits to the
            // open task are saved first.
            if (!await ViewModel.SaveSelectedAsync())
            {
                return task.Task.IsCompleted;
            }

            return await ViewModel.ToggleTaskCompletionAsync(task.Task)
                ? !task.Task.IsCompleted
                : task.Task.IsCompleted;
        }
        finally
        {
            _taskCompletionInProgress = false;
        }
    }

    private void UpdateTaskFilterLayout(bool compact)
    {
        // Search opens in the header, beside its icon; a narrow list gives it less room.
        SearchBox.Width = compact ? 180 : 240;
    }

    /// <summary>Opens the list's search box in the header and puts the cursor in it.</summary>
    public void OpenListSearch()
    {
        _listSearchOpen = true;
        UpdateListSearchVisibility();
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    // The header shows a search icon; the box takes its place while it is open or holds text.
    private void UpdateListSearchVisibility()
    {
        var open = _listSearchOpen || !string.IsNullOrEmpty(SearchBox.Text);
        SearchBox.IsVisible = open;
        SearchToggleButton.IsVisible = !open;
    }

    private void OnSearchToggleClicked(object? sender, RoutedEventArgs e) => OpenListSearch();

    private void OnSearchLostFocus(object? sender, RoutedEventArgs e)
    {
        _listSearchOpen = false;
        UpdateListSearchVisibility();
    }

    private void UpdateConnectedPaneForCurrentView(bool autoOpen)
    {
        var isInbox = TaskWorkspace.IsVisible &&
            ViewModel.SelectedNavigation?.Kind == TaskListKind.Inbox;
        ConnectedTasksCommand.IsVisible = isInbox && ViewModel.HasConnectedPaneContent;
        if (!isInbox || !ViewModel.HasConnectedPaneContent)
        {
            _connectedPaneOpen = false;
            return;
        }

        if (autoOpen && !ViewModel.HasSelectedTask)
        {
            _connectedPaneOpen = true;
        }
    }

    // A pick only records what is wanted; ShowWantedListAsync is the one place that loads it. The
    // controls follow the view model, so a selection that already matches it is the app's own change.
    private async void OnNavigationSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || NavigationList.SelectedItem is not NavigationItemViewModel item ||
            TaskWorkspace.IsVisible && ReferenceEquals(ViewModel.SelectedSidebarNavigation, item))
        {
            return;
        }

        await NavigateToAsync(item);
    }

    private async void OnNavigationItemTapped(object? sender, TappedEventArgs e)
    {
        // Choosing the highlighted list again changes no selection: Tasks leaves a project this way.
        if (_initialized && sender is Control { DataContext: NavigationItemViewModel item } &&
            ReferenceEquals(NavigationList.SelectedItem, item))
        {
            await NavigateToAsync(item);
        }
    }

    private async Task NavigateToAsync(NavigationItemViewModel item)
    {
        var leavingAnotherPage = !TaskWorkspace.IsVisible;
        if (leavingAnotherPage)
        {
            if (!await ViewModel.SaveSelectedAsync())
            {
                ShowWantedInControls();
                return;
            }

            ShowTaskWorkspace();
        }

        if (!ViewModel.Want(navigation: item, evenIfShown: leavingAnotherPage))
            return;

        ShowWantedInControls();
        await ShowWantedListAsync();
    }

    private async void OnSpaceSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || SpacePicker.SelectedItem is not SpaceNavigationItemViewModel item ||
            ReferenceEquals(ViewModel.SelectedSpace, item) || !ViewModel.Want(space: item))
        {
            return;
        }

        ShowWantedInControls();
        await ShowWantedListAsync();
    }

    private void ShowWantedInControls()
    {
        NavigationList.SetCurrentValue(ListBox.SelectedItemProperty, ViewModel.SelectedSidebarNavigation);
        ProjectList.SetCurrentValue(ListBox.SelectedItemProperty, ViewModel.SelectedProjectPaneRow);
        SpacePicker.SetCurrentValue(ComboBox.SelectedItemProperty, ViewModel.SelectedSpace);
    }

    // One loop at a time. Picks made while it runs change what is wanted, and it goes round again.
    private async Task ShowWantedListAsync()
    {
        if (_changingNavigation)
            return;

        _changingNavigation = true;
        try
        {
            while (ViewModel.IsListPending)
            {
                if (!await ViewModel.SaveSelectedAsync())
                {
                    ViewModel.CancelAskedList();
                    ShowWantedInControls();
                    break;
                }

                await ViewModel.LoadWantedListAsync();
                UpdateConnectedPaneForCurrentView(autoOpen: true);
                UpdateWorkbenchLayout();
            }
        }
        catch (Exception exception)
        {
            ViewModel.CancelAskedList();
            ShowWantedInControls();
            ViewModel.ReportError($"Could not open the list: {exception.Message}");
        }
        finally
        {
            _changingNavigation = false;
        }
    }

    private void OnCompactSpaceSelected(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SpaceNavigationItemViewModel item })
        {
            return;
        }

        SpacePicker.SelectedItem = item;
        CompactSpacePickerButton.Flyout?.Hide();
    }

    private async void OnProjectSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || ViewModel.IsRebuildingProjects ||
            ProjectList.SelectedItem is not ProjectPaneRow item ||
            ReferenceEquals(ViewModel.SelectedProjectPaneRow, item) || !ViewModel.Want(item))
        {
            return;
        }

        ShowWantedInControls();
        await ShowWantedListAsync();
    }

    private async void OnProjectSortClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag }) return;
        var settings = ViewModel.ProjectSort;
        settings = tag switch
        {
            "Ascending" => settings with { Descending = false },
            "Descending" => settings with { Descending = true },
            "Favorites" => settings with { FavoritesFirst = !settings.FavoritesFirst },
            _ when Enum.TryParse<ProjectSortMode>(tag, out var mode) => settings with { Mode = mode },
            _ => settings,
        };
        await ViewModel.SetProjectSortAsync(settings);
        UpdateProjectOptionsNotice();
    }

    private async void OnProjectSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (!ProjectSearchBox.IsFocused) UpdateProjectSearchVisibility();
        if (_initialized)
        {
            await ViewModel.ApplyProjectFilterAsync();
        }
    }

    // Like the list's search: an icon until it is opened or holds text.
    private bool _projectSearchOpen;

    private void UpdateProjectSearchVisibility()
    {
        var open = _projectSearchOpen || !string.IsNullOrEmpty(ProjectSearchBox.Text);
        ProjectSearchBox.IsVisible = open;
        ProjectSearchToggleButton.IsVisible = !open;
    }

    private void OnProjectSearchToggleClicked(object? sender, RoutedEventArgs e)
    {
        _projectSearchOpen = true;
        UpdateProjectSearchVisibility();
        ProjectSearchBox.Focus();
    }

    private void OnProjectSearchLostFocus(object? sender, RoutedEventArgs e)
    {
        _projectSearchOpen = false;
        UpdateProjectSearchVisibility();
    }

    private async void OnProjectShowClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } || !int.TryParse(tag, out var index)) return;
        ViewModel.ProjectFilterIndex = index;
        UpdateProjectOptionsNotice();
        if (_initialized) await ViewModel.ApplyProjectFilterAsync();
    }

    private void OnProjectOptionsMenuOpening(object? sender, EventArgs e)
    {
        foreach (var item in ProjectShowMenu.Items.OfType<MenuItem>())
            item.IsChecked = item.Tag is string tag && tag == ViewModel.ProjectFilterIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var item in ProjectSortMenu.Items.OfType<MenuItem>())
        {
            if (item.Tag is not string tag) continue;
            item.ToggleType = tag == "Favorites" ? MenuItemToggleType.CheckBox : MenuItemToggleType.Radio;
            item.IsChecked = tag switch
            {
                "Ascending" => ViewModel.ProjectSort.HasDirection && !ViewModel.ProjectSort.Descending,
                "Descending" => ViewModel.ProjectSort.HasDirection && ViewModel.ProjectSort.Descending,
                "Favorites" => ViewModel.ProjectSort.FavoritesFirst,
                _ => ViewModel.ProjectSort.Mode.ToString() == tag,
            };
        }
    }

    // Active projects in the usual order need no words; anything else is said under the title.
    private void UpdateProjectOptionsNotice()
    {
        var parts = new List<string>();
        var show = ViewModel.ProjectFilterIndex switch { 1 => "All projects", 2 => "Completed projects", 3 => "Archived projects", _ => null };
        if (show is not null) parts.Add(show);
        if (ViewModel.ProjectSort.HasDirection)
            parts.Add($"Sorted by {ViewModel.ProjectSort.Mode switch
            {
                ProjectSortMode.Name => "name",
                ProjectSortMode.Created => "created date",
                ProjectSortMode.Updated => "updated date",
                _ => "open tasks",
            }}{(ViewModel.ProjectSort.Descending ? ", descending" : string.Empty)}");
        ProjectOptionsNotice.Text = string.Join(" · ", parts);
        ProjectOptionsNotice.IsVisible = parts.Count > 0;
    }

    private async void OnProjectFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initialized)
        {
            await ViewModel.ApplyProjectFilterAsync();
        }
    }

    private async void OnAddTaskClicked(object? sender, RoutedEventArgs e)
    {
        var dialog = new AddTaskWindow(ViewModel);
        var draft = await dialog.ShowDialog<AddTaskDraft?>(this);
        if (draft is not null)
        {
            await ViewModel.CreateTaskAsync(draft);
        }
    }

    private async void OnImportClicked(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import Markdown tasks",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Markdown and text")
                {
                    Patterns = ["*.md", "*.markdown", "*.txt"],
                },
            ],
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            await ViewModel.ImportMarkdownAsync(path);
        }
    }

    private async void OnExportClicked(object? sender, RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Openza tasks",
            SuggestedFileName = $"openza-tasks-{DateTime.Now:yyyy-MM-dd}.md",
            DefaultExtension = "md",
            FileTypeChoices =
            [
                new FilePickerFileType("Markdown") { Patterns = ["*.md"] },
            ],
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            await ViewModel.ExportMarkdownAsync(path);
        }
    }

    private async void OnBackupClicked(object? sender, RoutedEventArgs e)
    {
        await ViewModel.CreateRestorePointAsync();
        await ViewModel.UploadCloudBackupsAsync(createNew: false);
    }

    private async void OnSyncClicked(object? sender, RoutedEventArgs e)
    {
        await ViewModel.RunTodoistSyncAsync();
    }

    private async void OnSettingsClicked(object? sender, RoutedEventArgs e) => await OpenSettingsAsync();

    private async void OnAppConnectionsClicked(object? sender, RoutedEventArgs e) =>
        await OpenSettingsAsync(showAppConnections: true);

    private async void OnGetStartedRestoreClicked(object? sender, RoutedEventArgs e) =>
        await OpenSettingsAsync(showRestore: true);

    private string _settingsSection = "General";

    private void OnSettingsSectionClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string section }) ShowSettingsSection(section);
    }

    /// <summary>Shows one part of Settings; the list on the left marks it.</summary>
    internal void ShowSettingsSection(string section)
    {
        var changed = section != _settingsSection;
        _settingsSection = section;
        foreach (var (key, title) in SettingsSections)
        {
            var shown = key == section;
            this.FindControl<Control>($"SettingsSection{key}")!.IsVisible = shown;
            this.FindControl<Avalonia.Controls.Primitives.ToggleButton>($"SettingsNav{key}")!.IsChecked = shown;
            if (shown) SettingsSectionTitle.Text = title;
        }
        if (changed) SettingsWorkspace.Offset = default;
    }

    /// <summary>Shows the part of Settings that holds this control.</summary>
    internal void ShowSettingsSectionOf(Control control)
    {
        foreach (var (key, _) in SettingsSections)
            if (this.FindControl<Control>($"SettingsSection{key}") is { } section && (control == section || control.GetVisualAncestors().Contains(section) || control.GetLogicalAncestors().Contains(section)))
            {
                ShowSettingsSection(key);
                return;
            }
    }

    private static readonly (string Key, string Title)[] SettingsSections =
    [
        ("General", "General"),
        ("Sync", "Sync"),
        ("ConnectedApps", "Connected apps"),
        ("SpacesAndLabels", "Spaces and labels"),
        ("BackupAndRestore", "Backup and restore"),
        ("About", "About"),
    ];

    private async Task OpenSettingsAsync(bool showAppConnections = false, bool showRestore = false)
    {
        if (!await ViewModel.SaveSelectedAsync()) return;
        await ViewModel.SaveLastViewAsync("Settings");
        TaskWorkspace.IsVisible = false;
        SyncWorkspace.IsVisible = false;
        SettingsWorkspace.IsVisible = true;
        if (showAppConnections) ShowSettingsSection("ConnectedApps");
        else if (showRestore) ShowSettingsSection("BackupAndRestore");
        else if (ViewModel.HasSetupChecklist || ViewModel.HasPersonalCloudTaskConflicts) ShowSettingsSection("Sync");
        else ShowSettingsSection(_settingsSection);
        ViewModel.RefreshOneDriveCheckTime();
        _oneDriveCheckTimer.Start();
        if (showAppConnections)
        {
            // A previously expanded Todoist form can push the other choices out of view.
            TodoistSettingsExpander.IsExpanded = false;
        }
        UpdateWorkspaceNavigation();
        _connectedPaneOpen = false;
        ViewModel.LoadRestorePoints();
        // Choosing to restore is an explicit request for the list, even with OneDrive backup off.
        // Start before the first wait, so this cannot replace the result of a Refresh the user clicks.
        var refreshBackups = showRestore ? ViewModel.RefreshCloudBackupsAsync() : ViewModel.RefreshCloudBackupsOnOpenAsync();
        await RefreshLabelsAsync();
        var preferences = _preferencesStore.Load();
        ShellThemePicker.SelectedIndex = preferences.Theme switch
        {
            "Light" => 1,
            "Dark" => 2,
            _ => 0,
        };
        if (showAppConnections)
        {
            // Wait for the shown Settings pane to finish restoring its previous scroll position.
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (SettingsWorkspace.IsVisible)
                    SettingsWorkspace.Offset = default;
            }, DispatcherPriority.Background);
        }
        else if (showRestore)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!SettingsWorkspace.IsVisible) return;
                RestoreCard.BringIntoView();
                RestoreFromFileButton.Focus();
            }, DispatcherPriority.Background);
        }
        await ViewModel.RefreshTodoistConnectionAsync();
        await ViewModel.RefreshTodoistRoutingRulesAsync();
        await ViewModel.RefreshGitHubConnectionAsync();
        await ViewModel.RefreshPersonalCloudTaskConflictsAsync();
        await ViewModel.RefreshCloudBacklogAsync();
        await ViewModel.RefreshSetupChecklistAsync();
        await refreshBackups;
    }

    private async void OnSetupChecklistItemClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: SetupChecklistItem item }) return;
        TodoistSettingsExpander.IsExpanded |= item.Target is SetupChecklistTarget.Todoist or SetupChecklistTarget.TodoistRules;
        GitHubSettingsExpander.IsExpanded |= item.Target == SetupChecklistTarget.GitHub;
        Control control = item.Target switch
        {
            SetupChecklistTarget.AutomaticSync => AutomaticSyncToggle,
            SetupChecklistTarget.Todoist => TodoistTokenBox,
            SetupChecklistTarget.TodoistRules => AddTodoistRuleButton,
            SetupChecklistTarget.MicrosoftToDo => ConnectMicrosoftToDoButton,
            SetupChecklistTarget.GitHub => GitHubSignInButton,
            _ => ConnectOneDriveBackupButton,
        };
        ShowSettingsSectionOf(control);
        // Focus scrolls to the setting once an expander that was closed has laid out its content.
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            control.BringIntoView();
            control.Focus(NavigationMethod.Tab);
        }, DispatcherPriority.Background);
    }

    private async void OnDismissSetupChecklistClicked(object? sender, RoutedEventArgs e) => await ViewModel.DismissSetupChecklistAsync();

    private async void OnKeepDesktopConflictClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: PersonalCloudTaskConflict conflict })
            await ViewModel.ResolvePersonalCloudTaskConflictAsync(conflict.TaskId, true, conflict.RevisionToken);
    }

    private async void OnUseCloudConflictClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: PersonalCloudTaskConflict conflict })
            await ViewModel.ResolvePersonalCloudTaskConflictAsync(conflict.TaskId, false, conflict.RevisionToken);
    }

    private async void OnChoosePairingClicked(object? sender, RoutedEventArgs e)
    {
        if (await ViewModel.GetWaitingPairingChoiceAsync() is { } waiting)
            await new PersonalCloudSetupWindow(ViewModel, waitingChoice: waiting).ShowDialog(this);
    }

    private async void OnConnectPersonalCloudClicked(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanConnectPersonalCloud) return;
        if (_preferencesStore.Load().WindowsCloudRecoveryRequired)
        {
            await new PersonalCloudSetupWindow(ViewModel, pairExisting: true).ShowDialog(this);
            return;
        }
        if (ViewModel.IsPersonalCloudConnected && await ViewModel.GetWaitingPairingChoiceAsync() is { } waiting)
        {
            await new PersonalCloudSetupWindow(ViewModel, waitingChoice: waiting).ShowDialog(this);
            return;
        }
        if (ViewModel.IsPersonalCloudConnected)
        {
            await new PersonalCloudManageWindow(ViewModel).ShowDialog<bool>(this);
            return;
        }
        await new PersonalCloudSetupWindow(ViewModel).ShowDialog(this);
    }

    private async void OnRetryProviderRequestClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: Openza.Tasks.Core.Data.PersonalCloudProviderRequestStatus request } && request.CanRetry)
            await ViewModel.RetryProviderRequestAsync(request.TaskId);
    }

    private async void OnDismissProviderRequestClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: Openza.Tasks.Core.Data.PersonalCloudProviderRequestStatus request } && request.CanDismiss)
            await ViewModel.DismissProviderRequestAsync(request.TaskId);
    }

    private async void OnDismissSyncNoticeClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: Openza.Tasks.Core.Data.SyncNotice notice })
            await ViewModel.DismissSyncChangeNoticeAsync(notice.Id);
    }

    private async void OnKeepMissingTaskClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: Openza.Tasks.Core.Data.MissingProviderTask task })
            await ViewModel.ReviewMissingProviderTaskAsync(task.TaskId, delete: false);
    }

    private async void OnDeleteMissingTaskClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: Openza.Tasks.Core.Data.MissingProviderTask task })
            await ViewModel.ReviewMissingProviderTaskAsync(task.TaskId, delete: true);
    }

    private async void OnDiscardFailedProviderWriteClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: Openza.Tasks.Core.Models.FailedProviderWrite write })
            await ViewModel.DiscardFailedProviderWriteAsync(write.Id);
    }

    private async void OnSendFailedProviderWriteClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: Openza.Tasks.Core.Models.FailedProviderWrite write })
            await ViewModel.SendFailedProviderWriteAsync(write.Id);
    }

    private async void OnNeedsYouFixClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.FirstNeedsYouProblem is { OpensSettings: true }) await OpenSettingsAsync();
        else OnSyncNavigationClicked(sender, e);
    }

    private void OnHideNeedsYouClicked(object? sender, RoutedEventArgs e) => ViewModel.HideNeedsYouLine();

    private async void OnSyncProblemSettingsClicked(object? sender, RoutedEventArgs e) => await OpenSettingsAsync();

    private async void OnSyncNavigationClicked(object? sender, RoutedEventArgs e)
    {
        if (!await ViewModel.SaveSelectedAsync()) return;
        await ViewModel.SaveLastViewAsync("Sync");
        await ViewModel.RefreshSyncPageAsync();
        await ViewModel.RefreshCloudBacklogAsync();
        TaskWorkspace.IsVisible = false;
        SettingsWorkspace.IsVisible = false;
        _oneDriveCheckTimer.Stop();
        SyncWorkspace.IsVisible = true;
        UpdateWorkspaceNavigation();
        _connectedPaneOpen = false;
    }

    private async void OnConnectedTasksClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedNavigation?.Kind != TaskListKind.Inbox)
        {
            var inbox = ViewModel.NavigationItems.First(item => item.Kind == TaskListKind.Inbox);
            await NavigateToAsync(inbox);
        }

        ShowTaskWorkspace();
        _connectedPaneOpen = true;
        if (ViewModel.ConnectedAdoptionProgress.IsRunning)
        {
            UpdateWorkbenchLayout();
            return;
        }

        _changingTaskSelection = true;
        try { TaskList.SelectedItem = null; }
        finally { _changingTaskSelection = false; }
        ViewModel.SelectedTask = null;
        await ViewModel.LoadConnectedTasksAsync();
        UpdateWorkbenchLayout();
    }

    private async void OnCreateProjectClicked(object? sender, RoutedEventArgs e)
    {
        var prompt = new TextPromptWindow("Create project", string.Empty);
        var name = await prompt.ShowDialog<string?>(this);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }
        ViewModel.NewProjectName = name;
        await ViewModel.CreateProjectAsync();
    }

    private async void OnEditProjectClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: ProjectNavigationItemViewModel item } || !item.CanEdit)
        {
            return;
        }

        if (!await SaveProjectNotesEditorAsync()) return;
        var current = ViewModel.ProjectItems.FirstOrDefault(project => project.Project.Id == item.Project.Id);
        if (current is null) return;
        var dialog = new ProjectEditorWindow(current.Project);
        var draft = await dialog.ShowDialog<ProjectEditDraft?>(this);
        if (draft is not null)
        {
            await ViewModel.UpdateProjectAsync(item.Project.Id, draft.Name, draft.Status, draft.IsFavorite, draft.Color, draft.Description);
        }
    }

    private async void OnMoveProjectClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: ProjectNavigationItemViewModel item } || !item.CanEdit ||
            !await SaveProjectNotesEditorAsync()) return;
        var spaces = ViewModel.EditableSpaceItems
            .Where(space => space.SpaceId is not null && space.SpaceId != item.Project.SpaceId)
            .Select(space => new PickerOption(space.SpaceId!, space.Title)).ToList();
        if (spaces.Count == 0) return;
        var target = await new OptionPickerWindow("Move to space", "Choose a Space for this project.", spaces, spaces[0].Id)
            .ShowDialog<string?>(this);
        if (target is null) return;
        try
        {
            var preview = await ViewModel.PreviewProjectMoveAsync(item.Project.Id, target, null);
            string? name = null;
            while (preview.BlockedTasks.Count == 0 && preview.NameClashes.Count != 0)
            {
                if (!preview.NameClashes.Contains(preview.ProjectName, StringComparer.OrdinalIgnoreCase))
                {
                    await new ConfirmWindow("Project name clash", $"Rename these child projects before moving: {string.Join(", ", preview.NameClashes)}.")
                        .ShowDialog<bool>(this);
                    return;
                }
                name = await new TextPromptWindow($"Name already used in {preview.TargetSpaceName}. Rename project", preview.ProjectName)
                    .ShowDialog<string?>(this);
                if (name is null) return;
                preview = await ViewModel.PreviewProjectMoveAsync(item.Project.Id, target, name);
            }
            if (preview.BlockedTasks.Count != 0)
            {
                await new ConfirmWindow("Could not move project", string.Join("\n", preview.BlockedTasks.Select(task => task.Message)))
                    .ShowDialog<bool>(this);
                return;
            }
            if (await new ConfirmWindow("Move project?", FormatProjectMoveConfirmation(preview), "Move", showCancel: true).ShowDialog<bool>(this))
                await ViewModel.MoveProjectAsync(item.Project.Id, target, name);
        }
        catch (Exception exception)
        {
            await new ConfirmWindow("Could not move project", exception.Message).ShowDialog<bool>(this);
        }
    }

    public static string FormatProjectMoveConfirmation(ProjectMovePreview preview)
    {
        static string Count(int count, string singular, string plural) => $"{count} {(count == 1 ? singular : plural)}";

        var taskCounts = new List<string>();
        if (preview.CompletedTaskCount > 0) taskCounts.Add($"{preview.CompletedTaskCount} completed");
        if (preview.SubtaskCount > 0) taskCounts.Add(Count(preview.SubtaskCount, "subtask", "subtasks"));

        var contents = new List<string>();
        if (preview.ChildProjectCount > 0) contents.Add(Count(preview.ChildProjectCount, "child project", "child projects"));
        if (preview.TaskCount > 0)
        {
            var tasks = Count(preview.TaskCount, "task", "tasks");
            if (taskCounts.Count > 0) tasks += $" ({string.Join(", ", taskCounts)})";
            contents.Add(tasks);
        }

        var summary = $"Move '{preview.ProjectName}'";
        if (contents.Count > 0) summary += $" and its {string.Join(" and ", contents)}";
        summary += $" to {preview.TargetSpaceName}?";
        if (preview.Labels.Count > 0)
        {
            var labels = Count(preview.Labels.Count, $"{preview.SourceSpaceName} label", $"{preview.SourceSpaceName} labels");
            var action = preview.HasLabelMerges ? "move or merge" : "move";
            summary += $"\n\n{labels} will {action} with it: {string.Join(", ", preview.Labels)}.";
        }
        return summary;
    }

    private async void OnOpenMovedProjectClicked(object? sender, RoutedEventArgs e) => await ViewModel.OpenMovedProjectAsync();

    private async void OnDeleteProjectClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: ProjectNavigationItemViewModel item } || !item.CanEdit)
        {
            return;
        }

        var dialog = new ConfirmWindow(
            "Delete project?",
            $"{item.Title} will be deleted. Its tasks will be preserved and moved to Inbox.");
        if (await dialog.ShowDialog<bool>(this))
        {
            await ViewModel.DeleteProjectAsync(item.Project.Id);
        }
    }

    private async void OnListOptionsChanged(object? sender, SelectionChangedEventArgs e)
    {
        // Each filter has an explicit "all" option. A removed-only selection is
        // control teardown/rebinding, not a user choice to save the current view.
        if (e.AddedItems.Count == 0 || !_initialized || _changingNavigation || _changingListFilters ||
            ViewModel.IsTaskViewPreferenceSaveSuppressed)
        {
            return;
        }

        await ApplyListOptionsCoalescedAsync();
    }

    private async Task ApplyListOptionsCoalescedAsync()
    {
        if (_applyingListOptions)
        {
            _pendingListOptionsApply = true;
            return;
        }

        _applyingListOptions = true;
        try
        {
            do
            {
                _pendingListOptionsApply = false;
                await ViewModel.ApplyListOptionsAsync();
            }
            while (_pendingListOptionsApply);
        }
        finally
        {
            _applyingListOptions = false;
        }
    }

    private async void OnSortMenuItemClicked(object? sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not MenuItem { Tag: string value } || !int.TryParse(value, out var index))
        {
            return;
        }

        ViewModel.SortIndex = index;
        await ApplyListOptionsCoalescedAsync();
    }

    private async void OnSortDirectionMenuItemClicked(object? sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not MenuItem { Tag: string value } || !int.TryParse(value, out var index))
        {
            return;
        }

        ViewModel.SortDirectionIndex = index;
        await ApplyListOptionsCoalescedAsync();
    }

    private async void OnGroupMenuItemClicked(object? sender, RoutedEventArgs e)
    {
        if (!_initialized || sender is not MenuItem { Tag: string value } || !int.TryParse(value, out var index))
        {
            return;
        }

        ViewModel.GroupIndex = index;
        await ApplyListOptionsCoalescedAsync();
    }

    async void ITaskEditorHost.OnMoveTaskToSpaceClicked(object? sender, RoutedEventArgs e)
    {
        var targetSpace = sender switch
        {
            MenuItem { Tag: SpaceNavigationItemViewModel space } => space,
            Button { DataContext: SpaceNavigationItemViewModel space } => space,
            _ => null,
        };
        if (targetSpace is not null)
        {
            await ViewModel.MoveSelectedTaskToSpaceAsync(targetSpace);
        }
    }

    private async void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !string.IsNullOrEmpty(SearchBox.Text))
        {
            e.Handled = true;
            SearchBox.Text = string.Empty;
            return;
        }

        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        _taskSearchTimer.Stop();
        ViewModel.SearchText = SearchBox.Text ?? string.Empty;
        await ViewModel.ApplySearchAsync();
    }

    private void OnTaskSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (!SearchBox.IsFocused) UpdateListSearchVisibility();
        if (!_initialized || _changingListFilters)
        {
            return;
        }

        ViewModel.SearchText = SearchBox.Text ?? string.Empty;
        // A focused box stays open while its query is cleared, so a new one can be typed.
        if (!SearchBox.IsFocused) UpdateListSearchVisibility();
        _taskSearchTimer.Stop();
        _taskSearchTimer.Start();
    }

    private async void OnTaskSearchTick(object? sender, EventArgs e)
    {
        _taskSearchTimer.Stop();
        await ViewModel.ApplySearchAsync();
    }

    private async void OnClearPriorityFilterClicked(object? sender, RoutedEventArgs e) =>
        await ChangeListFiltersAsync(() => ViewModel.PriorityFilterIndex = 0);

    private async void OnClearRepeatFilterClicked(object? sender, RoutedEventArgs e) =>
        await ChangeListFiltersAsync(() => ViewModel.RepeatFilterIndex = 0);

    private async void OnClearLabelFilterClicked(object? sender, RoutedEventArgs e) =>
        await ChangeListFiltersAsync(() => ViewModel.SelectedLabelFilter = ViewModel.LabelFilterOptions.FirstOrDefault());

    // One button holds sort, group and filter (Ring decision D). It shows the current choices when it opens.
    private void OnListOptionsMenuOpening(object? sender, EventArgs e)
    {
        static void Check(MenuItem menu, Func<string, bool> isOn)
        {
            foreach (var item in menu.Items.OfType<MenuItem>()) item.IsChecked = item.Tag is string t && isOn(t);
        }
        Check(SortByMenu, t => t == ViewModel.SortIndex.ToString() || t == "d" + ViewModel.SortDirectionIndex);
        Check(GroupByMenu, t => t == ViewModel.GroupIndex.ToString());
        Check(FilterPriorityMenu, t => t == ViewModel.PriorityFilterIndex.ToString());
        Check(FilterRepeatMenu, t => t == ViewModel.RepeatFilterIndex.ToString());
        FilterLabelMenu.Items.Clear();
        foreach (var option in ViewModel.LabelFilterOptions)
        {
            var item = new MenuItem { Header = option.Title, ToggleType = MenuItemToggleType.Radio, IsChecked = ReferenceEquals(option, ViewModel.SelectedLabelFilter) };
            item.Click += async (_, _) => await ChangeListFiltersAsync(() => ViewModel.SelectedLabelFilter = option);
            FilterLabelMenu.Items.Add(item);
        }
    }

    private async void OnSortDirectionOptionClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string t }) { ViewModel.SortDirectionIndex = t == "d1" ? 1 : 0; await ApplyListOptionsCoalescedAsync(); }
    }

    private async void OnPriorityOptionClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string t }) await ChangeListFiltersAsync(() => ViewModel.PriorityFilterIndex = int.Parse(t));
    }

    private async void OnRepeatOptionClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string t }) await ChangeListFiltersAsync(() => ViewModel.RepeatFilterIndex = int.Parse(t));
    }

    private async void OnClearAllFiltersClicked(object? sender, RoutedEventArgs e) =>
        await ChangeListFiltersAsync(() =>
        {
            ViewModel.SearchText = string.Empty;
            ViewModel.PriorityFilterIndex = 0;
            ViewModel.RepeatFilterIndex = 0;
            ViewModel.SelectedLabelFilter = ViewModel.LabelFilterOptions.FirstOrDefault();
        });

    private async Task ChangeListFiltersAsync(Action change)
    {
        _changingListFilters = true;
        try
        {
            change();
        }
        finally
        {
            _changingListFilters = false;
        }

        await ApplyListOptionsCoalescedAsync();
    }

    private async void OnEmptyStateActionClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.HasActiveListFilters)
        {
            await ChangeListFiltersAsync(() =>
            {
                ViewModel.SearchText = string.Empty;
                ViewModel.PriorityFilterIndex = 0;
                ViewModel.RepeatFilterIndex = 0;
                ViewModel.SelectedLabelFilter = ViewModel.LabelFilterOptions.FirstOrDefault();
            });
            return;
        }

        OnAddTaskClicked(sender, e);
    }

    private async void OnTaskCompletionClicked(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_taskCompletionInProgress ||
            sender is not CheckBox { DataContext: TaskListEntryViewModel { Task: { } item } } checkbox)
        {
            return;
        }

        _taskCompletionInProgress = true;
        checkbox.IsEnabled = false;
        var completed = item.Task.IsCompleted;
        try
        {
            // The ring completes the task where it is, without opening it. Edits to the
            // open task are saved first.
            if (!await ViewModel.SaveSelectedAsync())
            {
                return;
            }

            if (await ViewModel.ToggleTaskCompletionAsync(item.Task)) completed = !completed;
        }
        finally
        {
            checkbox.IsChecked = completed;
            checkbox.IsEnabled = true;
            _taskCompletionInProgress = false;
        }
    }

    private async void OnTaskEntrySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not TaskListBox list || e.Source != list) return;
        UpdateTaskSelectionLayout();
        // A multi-selection that drops to one task must show that task, not the one opened before it.
        var droppedToOne = !_reconcilingTaskRows && e.RemovedItems.Count > 0 && list.SelectedTaskCount == 1;
        // Arrow keys only move the highlight while no task is open; with a task open they switch it (Ring decision F).
        var movedByKey = _taskListKeyMove;
        _taskListKeyMove = false;
        if (movedByKey && !ViewModel.HasSelectedTask) return;
        if (!ViewModel.IsRecentlyDeletedView && !_changingTaskSelection && (!list.IsSelectingTasks || droppedToOne) &&
            list.SelectedItem is TaskListEntryViewModel { Task: { } task })
        {
            await SelectTaskAfterSavingAsync(task);
        }
    }

    private bool _taskListKeyMove;

    private async void OnTaskListKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            _taskListKeyMove = true;
            Dispatcher.UIThread.Post(() => _taskListKeyMove = false, DispatcherPriority.Background);
        }
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && !ViewModel.IsRecentlyDeletedView &&
            e.Source is ListBoxItem or TaskListBox && TaskList.SelectedTaskCount == 1 &&
            TaskList.SelectedItem is TaskListEntryViewModel { Task: { } task })
        {
            e.Handled = true;
            await SelectTaskAfterSavingAsync(task);
        }
    }

    private void PublishTaskRows(Action update)
    {
        var selected = TaskList.SelectedTaskCount;
        _reconcilingTaskRows = true;
        try { update(); }
        finally { _reconcilingTaskRows = false; }
        // Rows are removed one at a time, so only the final selection counts. Load it once the refresh has finished.
        if (selected > 1 && TaskList.SelectedTaskCount == 1) Dispatcher.UIThread.Post(LoadSoleSelectedTask);
    }

    private async void LoadSoleSelectedTask()
    {
        if (!ViewModel.IsRecentlyDeletedView && TaskList.SelectedTaskCount == 1 &&
            TaskList.SelectedItem is TaskListEntryViewModel { Task: { } task })
            await SelectTaskAfterSavingAsync(task);
    }

    private int ActiveTaskListSelectionCount => ViewModel.IsCalendarTimelineView
        ? CalendarDayView.SelectedTaskCount
        : TaskList.SelectedTaskCount;

    private void UpdateTaskSelectionLayout()
    {
        if (DataContext is not MainWindowViewModel) return;
        var count = ActiveTaskListSelectionCount;
        TaskSelectionBar.IsVisible = count >= 2;
        // The select boxes on every row show only while several tasks are being selected.
        TaskList.Classes.Set("multi-selecting", count >= 2);
        TaskBulkActions.IsVisible = !ViewModel.IsRecentlyDeletedView;
        TaskSelectionCount.Text = count >= 2 ? $"{count} selected" : null;
        UpdateWorkbenchLayout();
    }

    private async void OnTaskSelectionCleared(object? sender, EventArgs e)
    {
        if (await ViewModel.SaveSelectedAsync())
            ViewModel.CloseTaskDetails();
        UpdateTaskSelectionLayout();
    }

    private void OnTaskGroupHeaderClicked(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { DataContext: TaskListEntryViewModel { IsHeader: true } header })
        {
            ViewModel.ToggleTaskGroup(header.GroupKey);
        }
    }

    private void OnTaskRowPointerEntered(object? sender, RoutedEventArgs e) => BuildRowActions(sender);

    // The row itself takes the focus when arrowing through the list, and its contents when tabbing.
    private void OnTaskListGotFocus(object? sender, RoutedEventArgs e)
    {
        // A row focused by a click keeps its details; focus from the keyboard shows Date and More,
        // so they can be reached with Tab.
        TaskList.Classes.Set("keyboard-focus", e is not FocusChangedEventArgs { NavigationMethod: NavigationMethod.Pointer });
        BuildRowActions((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true));
    }

    // Seven buttons and their menus on every row made a change of list slow, so a row gets them when it
    // is first pointed at or focused. A recycled row keeps them, bound to its new task.
    private void BuildRowActions(object? row)
    {
        if (row is not Control control ||
            control.GetVisualDescendants().OfType<StackPanel>().FirstOrDefault(panel => panel.Classes.Contains("quick-actions"))
                is not { Children.Count: 0 } host)
            return;
        var template = (Avalonia.Controls.Templates.IDataTemplate)Resources["TaskRowActions"]!;
        host.Children.Add(template.Build(host.DataContext)!);
    }

    private async void OnTaskRowTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel.IsRecentlyDeletedView || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift)) != 0 ||
            IsInteractiveElement(e.Source) ||
            sender is not Border { DataContext: TaskListEntryViewModel { Task: { } task } entry })
        {
            return;
        }

        _changingTaskSelection = true;
        TaskList.ActivateTask(entry);
        _changingTaskSelection = false;
        await SelectTaskAfterSavingAsync(task);
    }

    private void OnRowDateFlyoutOpened(object? sender, EventArgs e)
    {
        if (sender is Flyout { Content: Control content, Target.DataContext: TaskListEntryViewModel { Task: { } item } })
        {
            content.DataContext = TaskListEntryViewModel.Item(item);
        }
    }

    private async void OnRowDateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is CalendarDatePicker { DataContext: TaskListEntryViewModel { Task: not null } entry, SelectedDate: { } selectedDate })
        {
            e.Handled = true;
            await ViewModel.SetTaskDateFromRowAsync(entry, DateOnly.FromDateTime(selectedDate));
        }
    }

    private async void OnClearRowDateClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TaskListEntryViewModel { Task: not null } entry })
        {
            e.Handled = true;
            await ViewModel.SetTaskDateFromRowAsync(entry, null);
        }
    }

    // The row's More button and its right-click menu are the same menu, holding every row action.
    private void OnRowMoreClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: TaskListEntryViewModel { Task: { } } entry } button) return;
        e.Handled = true;
        var row = button.FindAncestorOfType<ListBoxItem>() ?? (Control)button;
        var menu = BuildRowMenu(row, entry);
        menu.Placement = PlacementMode.BottomEdgeAlignedRight;
        menu.PlacementTarget = button;
        // Held on the button only while open, so a recycled row never shows another task's menu.
        button.ContextMenu = menu;
        menu.Closed += (_, _) => { if (ReferenceEquals(button.ContextMenu, menu)) button.ContextMenu = null; };
        menu.Open(button);
    }

    internal ContextMenu BuildRowMenu(Control row, TaskListEntryViewModel entry)
    {
        var item = entry.Task!;
        MenuItem Item(string header, EventHandler<RoutedEventArgs>? click, string? tag = null, bool enabled = true)
        {
            var menuItem = new MenuItem { Header = header, DataContext = entry, Tag = tag, IsEnabled = enabled };
            AutomationProperties.SetName(menuItem, header);
            if (click is not null) menuItem.Click += click;
            return menuItem;
        }

        var date = Item("Date", null, enabled: item.CanEditDate);
        date.Items.Add(Item("Choose a date…", (_, _) => OpenRowDatePicker(row, entry)));
        date.Items.Add(Item("Clear date", OnClearRowDateMenuClicked));
        var status = Item("Status", null);
        foreach (var (header, tag) in new[] { ("Inbox", "0"), ("Next", "1"), ("Waiting For", "2"), ("Someday", "3"), ("None", "5") })
            status.Items.Add(Item(header, OnRowStatusClicked, tag));
        var priority = Item("Priority", null);
        foreach (var (header, tag) in new[] { ("Urgent", "1"), ("High", "2"), ("Normal", "3"), ("Low", "4") })
            priority.Items.Add(Item(header, OnRowPriorityClicked, tag));

        var menu = new ContextMenu();
        menu.Items.Add(date);
        menu.Items.Add(Item("Project…", OnRowProjectButtonClicked));
        menu.Items.Add(Item("Labels…", OnRowLabelsButtonClicked));
        menu.Items.Add(status);
        menu.Items.Add(priority);
        menu.Items.Add(Item("Move to Space…", OnRowMoveSpaceButtonClicked));
        if (item.ShowProjectLink)
        {
            var go = Item("Go to project", async (_, _) => await GoToTaskProjectAsync(item));
            AutomationProperties.SetName(go, item.GoToProjectAccessibleName);
            menu.Items.Add(go);
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Delete", OnRowDeleteClicked));
        return menu;
    }

    private void OpenRowDatePicker(Control row, TaskListEntryViewModel entry)
    {
        var picker = new CalendarDatePicker { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, PlaceholderText = "Choose a date", DataContext = entry };
        AutomationProperties.SetName(picker, "Choose a date");
        picker.SelectedDateChanged += OnRowDateChanged;
        var clear = new Button { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, Content = "Clear date", DataContext = entry };
        clear.Click += OnClearRowDateClicked;
        var flyout = new Flyout { Placement = PlacementMode.Bottom, Content = new StackPanel { Width = 270, Spacing = 8, Children = { picker, clear } } };
        flyout.ShowAt(row);
    }

    private async void OnClearRowDateMenuClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: TaskListEntryViewModel { Task: not null } entry }) return;
        e.Handled = true;
        await ViewModel.SetTaskDateFromRowAsync(entry, null);
    }

    private async void OnRowStatusClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: TaskListEntryViewModel { Task: { } item } } menuItem ||
            !int.TryParse(menuItem.Tag?.ToString(), out var statusIndex))
        {
            return;
        }

        var status = statusIndex switch
        {
            1 => Openza.Tasks.Core.Models.TaskItemStatus.Next,
            2 => Openza.Tasks.Core.Models.TaskItemStatus.Waiting,
            3 => Openza.Tasks.Core.Models.TaskItemStatus.Someday,
            5 => Openza.Tasks.Core.Models.TaskItemStatus.None,
            _ => Openza.Tasks.Core.Models.TaskItemStatus.Inbox,
        };
        e.Handled = true;
        await ViewModel.SetTaskStatusFromRowAsync(item, status);
    }

    private async void OnRowPriorityClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TaskListEntryViewModel { Task: { } item } } menuItem &&
            int.TryParse(menuItem.Tag?.ToString(), out var priority))
        {
            e.Handled = true;
            await ViewModel.SetTaskPriorityFromRowAsync(item, priority);
        }
    }

    private async void OnRowProjectButtonClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: TaskListEntryViewModel { Task: { } item } })
        {
            return;
        }

        e.Handled = true;
        await PickProjectForRowAsync(item);
    }

    private async Task PickProjectForRowAsync(TaskListItemViewModel item)
    {
        var options = ViewModel.GetProjectOptionsForSpace(item.Task.SpaceId)
            .Select(option => new PickerOption(option.ProjectId ?? string.Empty, option.Title))
            .ToList();
        var dialog = new ProjectPickerWindow(options, item.Task.ProjectId);
        var result = await dialog.ShowDialog<ProjectPickerResult?>(this);
        if (!string.IsNullOrWhiteSpace(result?.NewProjectName))
        {
            await ViewModel.CreateProjectForTaskFromRowAsync(item, result.NewProjectName);
        }
        else if (result is not null)
        {
            await ViewModel.SetTaskProjectFromRowAsync(item, result.ProjectId);
        }
    }

    private async void OnRowLabelsButtonClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: TaskListEntryViewModel { Task: { } item } })
        {
            return;
        }

        e.Handled = true;
        var visible = await ViewModel.GetVisibleLabelsAsync(item.Task.SpaceId);
        var dialog = new LabelPickerWindow(visible.Select(label => label.Name).Distinct(StringComparer.CurrentCultureIgnoreCase), item.Task.Labels.Select(label => label.Name));
        var labels = await dialog.ShowDialog<string?>(this);
        if (labels is not null)
        {
            await ViewModel.SetTaskLabelsFromRowAsync(item, labels);
        }
    }

    private async void OnRowMoveSpaceButtonClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: TaskListEntryViewModel { Task: { } item } })
        {
            return;
        }

        e.Handled = true;
        var options = ViewModel.EditableSpaceItems
            .Where(space => !string.IsNullOrWhiteSpace(space.SpaceId))
            .Select(space => new PickerOption(space.SpaceId!, space.Title))
            .ToList();
        var dialog = new OptionPickerWindow("Move to Space", "Move this task and its local organization to another Space.", options, item.Task.SpaceId);
        var spaceId = await dialog.ShowDialog<string?>(this);
        if (!string.IsNullOrWhiteSpace(spaceId))
        {
            await ViewModel.MoveTaskFromRowAsync(item, spaceId);
        }
    }

    private async void OnRowDeleteClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: TaskListEntryViewModel { Task: { } item } })
        {
            return;
        }

        e.Handled = true;
        await ConfirmAndDeleteTaskAsync(item.Task, () => ViewModel.DeleteTaskFromRowAsync(item));
    }

    private async Task ConfirmAndDeleteTaskAsync(TaskItem task, Func<Task> delete)
    {
        try
        {
            var preview = await ViewModel.PreviewTaskDeletionAsync(task);
            if (preview.SubtaskCount > 0 && !await new ConfirmWindow("Delete tasks?",
                $"Delete “{task.Title}” and its {preview.SubtaskCount} subtask(s)?").ShowDialog<bool>(this))
                return;
            await delete();
        }
        catch (Exception exception)
        {
            var title = exception is ProviderLinkedTaskDeleteException ? "Task is linked" : "Could not delete task";
            await new ConfirmWindow(title, exception.Message, "Close", showCancel: false).ShowDialog<bool>(this);
        }
    }

    private async void OnRestoreDeletedTaskClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TaskListEntryViewModel { Task.Task.Id: var id } })
            await ChangeTrashAsync(id, permanently: false);
    }

    private async void OnPurgeDeletedTaskClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TaskListEntryViewModel { Task.Task.Id: var id } })
            await ChangeTrashAsync(id, permanently: true);
    }

    private async void OnEmptyRecentlyDeletedClicked(object? sender, RoutedEventArgs e) =>
        await ChangeTrashAsync(null, permanently: true);

    private async void OnUndoTaskDeleteClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { CanUndoTaskDeletion: true, TaskDeletionUndoId: { } id })
            await ChangeTrashAsync(id, permanently: false);
    }

    private async Task ChangeTrashAsync(string? id, bool permanently)
    {
        var visibleIds = id is null && permanently
            ? ViewModel.TaskEntries.Where(entry => entry.IsTask).Select(entry => entry.Task!.Task.Id).ToArray()
            : null;
        if (permanently && !await new ConfirmWindow(id is null ? "Empty Recently deleted?" : "Delete permanently?",
            "This cannot be undone.").ShowDialog<bool>(this))
            return;
        try
        {
            await ViewModel.ChangeRecentlyDeletedAsync(id, permanently, visibleIds);
        }
        catch (Exception exception)
        {
            await new ConfirmWindow("Could not change Recently deleted", exception.Message, "Close", showCancel: false).ShowDialog<bool>(this);
        }
    }

    private void OnDismissStatusClicked(object? sender, RoutedEventArgs e)
    {
        _ = ViewModel.ForgetWindowsMoveNoticeAsync();
        ViewModel.DismissStatusMessage();
        TaskStatusRow.IsVisible = false;
        UpdateStatusOverlay();
        e.Handled = true;
    }

    private static bool IsInteractiveElement(object? source)
    {
        if (source is Button or CheckBox or ComboBox or TextBox or CalendarDatePicker)
        {
            return true;
        }

        return source is Visual visual && visual.GetVisualAncestors().Any(ancestor =>
            ancestor is Button or CheckBox or ComboBox or TextBox or CalendarDatePicker);
    }

    private async Task<bool> SelectTaskAfterSavingAsync(TaskListItemViewModel task)
    {
        await _taskSelectionGate.WaitAsync();
        try
        {
            if (string.Equals(ViewModel.SelectedTask?.Task.Id, task.Task.Id, StringComparison.Ordinal))
            {
                ShowSelectedTaskDetails();
                return true;
            }

            var previousId = ViewModel.SelectedTask?.Task.Id;
            if (!await ViewModel.SaveSelectedAsync())
            {
                _changingTaskSelection = true;
                TaskList.SelectedItem = TaskEntriesItem(previousId);
                _changingTaskSelection = false;
                return false;
            }

            await ViewModel.SelectTaskAsync(task);
            ShowSelectedTaskDetails();
            return true;
        }
        finally
        {
            _taskSelectionGate.Release();
        }
    }

    private void ShowSelectedTaskDetails()
    {
        if (!_showProjectJumpList)
            return;

        _showProjectJumpList = false;
        UpdateWorkbenchLayout();
    }

    // Another list opens at its top, or at the task that is open in it once the refresh has chosen it.
    // That task's row is highlighted again, as it was before the list was left. A refresh of the list
    // on screen does not come here, so it keeps its place.
    private void ShowNewListFromTop()
    {
        if (TaskList.Scroll is ScrollViewer scroll && scroll.Offset.Y != 0)
            scroll.Offset = new Vector(scroll.Offset.X, 0);
        Dispatcher.UIThread.Post(() =>
        {
            if (ViewModel.SelectedTask is not { } selected || TaskEntriesItem(selected.Task.Id) is not { } entry) return;
            if (TaskList.SelectedTaskCount == 0)
            {
                _changingTaskSelection = true;
                try { TaskList.SelectedItem = entry; }
                finally { _changingTaskSelection = false; }
            }
            TaskList.ScrollIntoView(entry);
        }, DispatcherPriority.Loaded);
    }

    private TaskListEntryViewModel? TaskEntriesItem(string? taskId) =>
        taskId is null ? null : ViewModel.TaskEntries.FirstOrDefault(entry =>
            string.Equals(entry.Task?.Task.Id, taskId, StringComparison.Ordinal));

    async void ITaskEditorHost.OnCloseDetailsClicked(object? sender, RoutedEventArgs e)
    {
        if (!await ViewModel.SaveSelectedAsync())
        {
            return;
        }

        TaskList.SelectedItem = null;
        ViewModel.CloseTaskDetails();
        UpdateWorkbenchLayout();
    }

    async void ITaskEditorHost.OnSubtaskCompletionClicked(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_taskCompletionInProgress || sender is not CheckBox { DataContext: TaskListItemViewModel item } checkbox)
        {
            return;
        }

        _taskCompletionInProgress = true;
        checkbox.IsEnabled = false;
        try
        {
            await ViewModel.ToggleSubtaskCompletionAsync(item);
        }
        finally
        {
            checkbox.IsChecked = ViewModel.VisibleSubtasks.FirstOrDefault(subtask =>
                string.Equals(subtask.Task.Id, item.Task.Id, StringComparison.Ordinal))?.IsCompleted ?? item.IsCompleted;
            checkbox.IsEnabled = true;
            _taskCompletionInProgress = false;
        }
    }

    async void ITaskEditorHost.OnDetailProjectPickerClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedTask is null)
        {
            return;
        }

        var options = ViewModel.GetProjectOptionsForSpace(ViewModel.SelectedTask.Task.SpaceId)
            .Select(option => new PickerOption(option.ProjectId ?? string.Empty, option.Title))
            .ToList();
        var dialog = new ProjectPickerWindow(options, ViewModel.DetailProject?.ProjectId);
        var result = await dialog.ShowDialog<ProjectPickerResult?>(this);
        if (!string.IsNullOrWhiteSpace(result?.NewProjectName))
        {
            await ViewModel.CreateProjectForSelectedTaskAsync(result.NewProjectName);
            return;
        }

        if (result is null)
        {
            return;
        }

        ViewModel.DetailProject = ViewModel.ProjectOptions.FirstOrDefault(option =>
            string.Equals(option.ProjectId ?? string.Empty, result.ProjectId ?? string.Empty, StringComparison.Ordinal));
        await ViewModel.SaveSelectedAsync();
    }

    async void ITaskEditorHost.OnToggleCompletionClicked(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_taskCompletionInProgress || sender is not Button control)
        {
            return;
        }

        _taskCompletionInProgress = true;
        control.IsEnabled = false;
        try
        {
            // Save the open task's edits before its ring completes it.
            if (await ViewModel.SaveSelectedAsync()) await ViewModel.ToggleSelectedCompletionAsync();
        }
        finally
        {
            if (control is CheckBox checkbox)
            {
                checkbox.IsChecked = ViewModel.SelectedTask?.Task.IsCompleted;
            }
            control.IsEnabled = true;
            _taskCompletionInProgress = false;
        }
    }

    private async void OnSaveTaskClicked(object? sender, RoutedEventArgs e)
    {
        await ViewModel.SaveSelectedAsync();
    }

    void ITaskEditorHost.OnDetailEditorLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_calendarTodayCompletionPointerPending)
        {
            _calendarTodayCompletionAutosavePending = true;
            return;
        }

        if (_initialized && ViewModel.HasSelectedTask && !ViewModel.IsUpdatingDetails)
        {
            var taskId = ViewModel.SelectedTask!.Task.Id;
            // Let the current pointer/key event select its destination before a save
            // rebuilds the rows. Navigation performs its own save before switching.
            Dispatcher.UIThread.Post(async () =>
            {
                if (_initialized && !ViewModel.IsUpdatingDetails &&
                    ViewModel.SelectedTask?.Task.Id == taskId)
                {
                    await ViewModel.SaveSelectedAsync();
                }
            }, DispatcherPriority.Background);
        }
    }

    private void OnPointerPressed(object? sender, PointerEventArgs e)
    {
        if (!IsCalendarTodayCompletionTarget(e.Source))
        {
            return;
        }

        _calendarTodayCompletionPointerPending = true;
        _calendarTodayCompletionAutosavePending = false;
        _calendarTodayCompletionPointerId = e.Pointer.Id;
        _calendarTodayCompletionPointerGeneration++;
    }

    private void OnPointerReleased(object? sender, PointerEventArgs e) => QueueCalendarTodayCompletionPointerCleanup(e.Pointer.Id);

    private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => QueueCalendarTodayCompletionPointerCleanup(e.Pointer.Id);

    private void QueueCalendarTodayCompletionPointerCleanup(int pointerId)
    {
        if (!_calendarTodayCompletionPointerPending || _calendarTodayCompletionPointerId != pointerId)
        {
            return;
        }

        var generation = _calendarTodayCompletionPointerGeneration;
        Dispatcher.UIThread.Post(async () =>
        {
            if (!_calendarTodayCompletionPointerPending || generation != _calendarTodayCompletionPointerGeneration)
            {
                return;
            }

            var saveDeferredEdit = _calendarTodayCompletionAutosavePending;
            ClearCalendarTodayCompletionPointerState();
            if (saveDeferredEdit && _initialized && ViewModel.HasSelectedTask && !ViewModel.IsUpdatingDetails)
            {
                await ViewModel.SaveSelectedAsync();
            }
        }, DispatcherPriority.Background);
    }

    private void ClearCalendarTodayCompletionPointerState()
    {
        _calendarTodayCompletionPointerPending = false;
        _calendarTodayCompletionAutosavePending = false;
        _calendarTodayCompletionPointerId = null;
        _calendarTodayCompletionPointerGeneration++;
    }

    private static bool IsCalendarTodayCompletionTarget(object? source)
    {
        var checkBox = source as CheckBox ?? (source as Visual)?.GetVisualAncestors().OfType<CheckBox>().FirstOrDefault();
        return checkBox is not TaskSelectionCheckBox &&
            checkBox?.GetVisualAncestors().OfType<CalendarDayView>().Any() == true;
    }

    async void ITaskEditorHost.OnDeleteTaskClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedTask?.Task is not { } task)
        {
            return;
        }

        await ConfirmAndDeleteTaskAsync(task, () => ViewModel.DeleteSelectedAsync(task));
    }

    async void ITaskEditorHost.OnTurnIntoProjectClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedTask?.Task is null) return;
        try
        {
            var plan = await ViewModel.PreviewTurnSelectedTaskIntoProjectAsync();
            if (!await new ConfirmWindow("Turn into project?", TurnIntoProjectText.Describe(plan), "Turn into project", showCancel: true)
                    .ShowDialog<bool>(this))
                return;
            await ViewModel.TurnSelectedTaskIntoProjectAsync();
            UpdateWorkbenchLayout();
        }
        catch (Exception exception)
        {
            await new ConfirmWindow("Could not turn into project", exception.Message, "Close", showCancel: false).ShowDialog<bool>(this);
        }
    }

    // The date each picker held when its calendar opened, so Escape can put it back as the picker itself does.
    private static readonly ConditionalWeakTable<CalendarDatePicker, StrongBox<DateTime?>> DateWhenCalendarOpened = new();

    static MainWindow()
    {
        CalendarDatePicker.IsDropDownOpenProperty.Changed.AddClassHandler<CalendarDatePicker>((picker, change) =>
        {
            if (change.NewValue is true) DateWhenCalendarOpened.AddOrUpdate(picker, new StrongBox<DateTime?>(picker.SelectedDate));
        });
    }

    // Escape in a date box with its calendar open closes only the calendar and cancels any date picked with
    // the arrow keys. The calendar's drop-down routes its keys through the window, so without this the same
    // press would also close the open task; handling it here also skips the picker's own cancel, so do that too.
    private void OnWindowKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) return;
        // The first time a calendar opens its pop-up is still being built, so the picker cannot move the focus
        // into it and the key comes from wherever the focus was; any open calendar in this window counts then.
        if ((OpenDatePickerOf(e.Source) ?? this.GetVisualDescendants().OfType<CalendarDatePicker>()
                .FirstOrDefault(item => item.IsDropDownOpen)) is not { } picker) return;
        picker.Focus();
        picker.IsDropDownOpen = false;
        if (DateWhenCalendarOpened.TryGetValue(picker, out var opened)) picker.SelectedDate = opened.Value;
        e.Handled = true;
    }

    internal static CalendarDatePicker? OpenDatePickerOf(object? source)
    {
        // The calendar sits in the picker's drop-down, outside the window's visual tree, so walk the
        // logical parents and templated parents instead.
        for (var element = source as StyledElement; element is not null;
             element = element.Parent ?? element.TemplatedParent as StyledElement)
        {
            if (element is CalendarDatePicker { IsDropDownOpen: true } picker) return picker;
        }
        return null;
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_calendarTodayCompletionPointerPending && _calendarTodayCompletionPointerId is { } pointerId)
        {
            QueueCalendarTodayCompletionPointerCleanup(pointerId);
        }

        // Only the exact keys count: Ctrl+Shift+K is not Ctrl+K, and Ctrl+Alt (AltGr on many
        // Windows keyboards) types a character. See Commands/ShortcutCatalog.cs.
        if (MatchShortcut(e) is not { } command)
        {
            return;
        }

        switch (command.Id)
        {
            case ShortcutCatalog.StepBack:
                e.Handled = true;
                await StepBackAsync();
                return;
            case ShortcutCatalog.SearchEverything:
                e.Handled = true;
                await OpenGlobalSearchAsync();
                return;
            case ShortcutCatalog.AddTask:
                e.Handled = true;
                if (!TaskWorkspace.IsVisible)
                {
                    ShowTaskWorkspace();
                    var inbox = ViewModel.NavigationItems.First(item => item.Kind == Openza.Tasks.Core.Data.TaskListKind.Inbox);
                    await ViewModel.SelectNavigationAsync(inbox);
                }
                OnAddTaskClicked(this, new RoutedEventArgs());
                return;
            case ShortcutCatalog.FindInList:
                e.Handled = true;
                if (TaskWorkspace.IsVisible)
                {
                    OpenListSearch();
                }
                return;
            case ShortcutCatalog.SaveTask:
                // Ctrl+S only saves. Syncing has its own keys, F5 and Ctrl+R (#218).
                e.Handled = true;
                if (TaskWorkspace.IsVisible && ViewModel.HasSelectedTask)
                {
                    await ViewModel.SaveSelectedAsync();
                }
                return;
            default:
                await RunShortcutAsync(command, e);
                return;
        }
    }

    private void ShowTaskWorkspace()
    {
        TaskWorkspace.IsVisible = true;
        SyncWorkspace.IsVisible = false;
        SettingsWorkspace.IsVisible = false;
        _oneDriveCheckTimer.Stop();
        UpdateWorkspaceNavigation();
        UpdateWorkbenchLayout();
        _ = UpdateWhatsNewBannerAsync();
    }

    private void UpdateWorkspaceNavigation()
    {
        NavigationList.Classes.Set("navigation-inactive", !TaskWorkspace.IsVisible);
        SettingsNavigationButton.Classes.Set("active", SettingsWorkspace.IsVisible);
        SyncNavigationButton.Classes.Set("active", SyncWorkspace.IsVisible);
    }

    private async void OnSearchCommandClicked(object? sender, RoutedEventArgs e) => await OpenGlobalSearchAsync();

    private async Task OpenGlobalSearchAsync()
    {
        if (!await ViewModel.SaveSelectedAsync())
        {
            return;
        }

        var dialog = new GlobalSearchWindow(ViewModel.SearchGloballyAsync, RunTaskBulkActionAsync, UndoTaskBulkActionAsync);
        GlobalSearchResult? result;
        _globalSearchOpen = true;
        UpdateStatusOverlay();
        try { result = await dialog.ShowDialog<GlobalSearchResult?>(this); }
        finally
        {
            _globalSearchOpen = false;
            UpdateStatusOverlay();
        }
        if (result is null)
        {
            return;
        }

        ShowTaskWorkspace();
        await ViewModel.OpenGlobalSearchResultAsync(result);
        UpdateConnectedPaneForCurrentView(autoOpen: false);
        UpdateWorkbenchLayout();
    }

    private void OnFilterClicked(object? sender, RoutedEventArgs e)
    {
        // The compact command matches WinUI; detailed filters remain keyboard-accessible
        // through the existing persisted list options while the flyout is implemented.
        OpenListSearch();
    }

    private void OnCloseConnectedTasksClicked(object? sender, RoutedEventArgs e)
    {
        _connectedPaneOpen = false;
        UpdateWorkbenchLayout();
    }

    private void OnConnectedSearchChanged(object? sender, TextChangedEventArgs e) =>
        ViewModel.FilterConnectedTasks(ConnectedSearchBox.Text ?? string.Empty);

    private void OnConnectedFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initialized)
        {
            ViewModel.ApplyConnectedFilters();
        }
    }

    private void OnShowSkippedChanged(object? sender, RoutedEventArgs e)
    {
        if (_initialized && sender is ToggleSwitch toggle)
        {
            ViewModel.ShowSkippedConnectedTasks = toggle.IsChecked == true;
            ViewModel.ApplyConnectedFilters();
        }
    }

    private async void OnConnectedPrimaryClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ConnectedTaskViewModel item })
        {
            if (item.Source.IsSkipped)
            {
                await ViewModel.UnskipConnectedTaskAsync(item);
            }
            else
            {
                await ViewModel.AdoptConnectedTaskAsync(item);
            }
        }
    }

    private async void OnConnectedSkipClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ConnectedTaskViewModel item })
        {
            await ViewModel.SkipConnectedTaskAsync(item);
        }
    }

    private async void OnAddAllConnectedClicked(object? sender, RoutedEventArgs e)
    {
        await ViewModel.AdoptAllConnectedTasksAsync();
    }

    private void OnStopConnectedAdoptionClicked(object? sender, RoutedEventArgs e) =>
        ViewModel.ConnectedAdoptionProgress.Stop();

    private async void OnSyncNowClicked(object? sender, RoutedEventArgs e) => await ViewModel.RunTodoistSyncAsync();

    private async void OnOpenDataFolderFromShellClicked(object? sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(DesktopDataPaths.DataDirectory);
        await Launcher.LaunchUriAsync(new Uri(DesktopDataPaths.DataDirectory));
    }

    private async void OnShellThemeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || Avalonia.Application.Current is null)
        {
            return;
        }

        var theme = ShellThemePicker.SelectedIndex switch
        {
            1 => "Light",
            2 => "Dark",
            _ => "System",
        };
        if (Avalonia.Application.Current is App app) app.SetThemePreference(theme);
        await _preferencesStore.UpdateAsync(preferences => preferences with { Theme = theme });
    }

    private async void OnExportDatabaseFromShellClicked(object? sender, RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Openza Tasks backup",
            SuggestedFileName = $"openza-tasks-backup-{DateTime.Now:yyyy-MM-dd}.db",
            DefaultExtension = "db",
            FileTypeChoices = [new FilePickerFileType("SQLite database") { Patterns = ["*.db"] }],
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            await ViewModel.ExportDatabaseAsync(path);
        }
    }

    private async void OnRestoreDatabaseFromShellClicked(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Restore Openza Tasks backup",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("SQLite database") { Patterns = ["*.db"] }],
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (await ConfirmRestoreAsync(() => ViewModel.DescribeRestoreAsync(file: path)))
            await RestoreLocalBackupAsync(path);
    }

    private async void OnRestoreSelectedPointFromShellClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedRestoreBackup is not { IsBackup: true } selected
            || !await ConfirmRestoreAsync(() => ViewModel.DescribeRestoreAsync(selected.Local, selected.Cloud)))
            return;
        if (selected.Local is { } point)
            await RestoreLocalBackupAsync(point.Path);
        else if (selected.Cloud is { } backup)
            await RestoreOneDriveBackupAsync(backup);
    }

    private Task RestoreLocalBackupAsync(string path) => ShowRestoreProgressAsync(fromOneDrive: false,
        (_, progress, _) => ViewModel.RestoreDatabaseAsync(path, progress));

    private async Task ShowRestoreProgressAsync(bool fromOneDrive,
        Func<RestoreProgressWindow, IProgress<RestoreStage>, CancellationToken, Task<bool>> restore)
    {
        using var cancellation = new CancellationTokenSource();
        var window = new RestoreProgressWindow(fromOneDrive, cancellation);
        var progress = new Progress<RestoreStage>(window.ReportStage);
        var closed = window.ShowDialog(this);
        var restored = false;
        try { restored = await restore(window, progress, cancellation.Token); }
        finally { window.Finish(restored, ViewModel.LastRestore); }
        await closed;
    }

    private async Task<bool> ConfirmRestoreAsync(Func<Task<string>> describe)
    {
        if (_confirmingRestore) return false;
        _confirmingRestore = true;
        string description;
        try { description = await describe(); }
        finally { _confirmingRestore = false; }
        return await new ConfirmWindow("Restore backup?", description, "Restore", showCancel: true).ShowDialog<bool>(this);
    }

    private async void OnDeleteSelectedPointFromShellClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedRestoreBackup?.Local is not { } point)
        {
            return;
        }
        var dialog = new ConfirmWindow(
            "Delete restore point?",
            "This restore point and its metadata will be permanently removed.");
        if (await dialog.ShowDialog<bool>(this))
        {
            await ViewModel.DeleteRestorePointAsync(point);
        }
    }

    private async void OnConnectTodoistFromShellClicked(object? sender, RoutedEventArgs e) =>
        await ViewModel.ConnectTodoistAsync();

    private async void OnDisconnectTodoistFromShellClicked(object? sender, RoutedEventArgs e)
    {
        var dialog = new ConfirmWindow(
            "Disconnect Todoist?",
            "The secure token will be removed from this device. Existing local tasks remain available.", "Disconnect", showCancel: true);
        if (await dialog.ShowDialog<bool>(this))
        {
            await ViewModel.DisconnectTodoistAsync();
        }
    }

    private async void OnAddTodoistRuleClicked(object? sender, RoutedEventArgs e) =>
        await ShowTodoistRuleDialogAsync(null);

    private async void OnEditTodoistRuleClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TodoistRoutingRuleViewModel rule })
        {
            await ShowTodoistRuleDialogAsync(rule);
        }
    }

    private async Task ShowTodoistRuleDialogAsync(TodoistRoutingRuleViewModel? existing)
    {
        if (ViewModel.TodoistRoutingSpaceChoices.Count == 0)
            await ViewModel.RefreshTodoistRoutingRulesAsync();
        var dialog = new TodoistRoutingRuleWindow(
            existing,
            ViewModel.TodoistRoutingLabelChoices,
            ViewModel.TodoistRoutingSpaceChoices,
            ViewModel.TodoistRoutingProjectChoices);
        var draft = await dialog.ShowDialog<Openza.Tasks.Core.Sync.TodoistRoutingRuleDraft?>(this);
        if (draft is not null)
        {
            await ViewModel.SaveTodoistRoutingRuleAsync(draft);
        }
    }

    private async void OnDeleteTodoistRuleClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TodoistRoutingRuleViewModel rule })
        {
            return;
        }

        var dialog = new ConfirmWindow(
            "Delete Todoist rule?",
            $"{rule.LabelText} will no longer route new Todoist tasks to {rule.SpaceName}.");
        if (await dialog.ShowDialog<bool>(this))
        {
            await ViewModel.DeleteTodoistRoutingRuleAsync(rule.Id);
        }
    }

    private async void OnConnectGitHubFromShellClicked(object? sender, RoutedEventArgs e) =>
        await ViewModel.ConnectGitHubAsync();

    private async void OnDisconnectGitHubFromShellClicked(object? sender, RoutedEventArgs e)
    {
        var dialog = new ConfirmWindow(
            "Disconnect GitHub?",
            "The secure token will be removed from this device. Existing task-to-issue links remain.", "Disconnect", showCancel: true);
        if (await dialog.ShowDialog<bool>(this))
        {
            await ViewModel.DisconnectGitHubAsync();
        }
    }

    private async void OnSaveGitHubRepositoryFromShellClicked(object? sender, RoutedEventArgs e) =>
        await ViewModel.SaveGitHubDefaultRepositoryAsync();

    private async void OnAddSpaceFromShellClicked(object? sender, RoutedEventArgs e)
    {
        await ViewModel.CreateSpaceAsync(ShellNewSpaceBox.Text ?? string.Empty);
        ShellNewSpaceBox.Clear();
        await RefreshLabelsAsync();
    }

    private async void OnRenameSpaceFromShellClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SpaceNavigationItemViewModel item })
        {
            return;
        }

        var prompt = new TextPromptWindow("Rename space", item.Title);
        var name = await prompt.ShowDialog<string?>(this);
        if (!string.IsNullOrWhiteSpace(name))
        {
            await ViewModel.RenameSpaceAsync(item, name);
            await RefreshLabelsAsync();
        }
    }

    private async void OnArchiveSpaceFromShellClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SpaceNavigationItemViewModel item })
        {
            return;
        }

        var dialog = new ConfirmWindow(
            "Archive space?",
            $"{item.Title} will be hidden from normal navigation. Its tasks and projects remain in the database.", "Archive", showCancel: true);
        if (await dialog.ShowDialog<bool>(this))
        {
            await ViewModel.ArchiveSpaceAsync(item);
            await RefreshLabelsAsync();
        }
    }

    private async Task RefreshLabelsAsync()
    {
        var labels = await ViewModel.GetSettingsLabelsAsync();
        var spaces = await ViewModel.GetLabelSpacesAsync();
        LabelScopeList.Children.Clear();
        if (labels.Count == 0)
            LabelScopeList.Children.Add(new TextBlock { Text = "No labels yet." });
        foreach (var label in labels)
        {
            var picker = new ComboBox { MinWidth = 150 };
            AutomationProperties.SetName(picker, $"Space for {label.Name}");
            picker.Items.Add(new ComboBoxItem { Content = "All spaces" });
            foreach (var space in spaces)
                picker.Items.Add(new ComboBoxItem { Content = space.Name, Tag = space.Id });
            picker.SelectedItem = picker.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string?)item.Tag == label.SpaceId);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
            row.Children.Add(new TextBlock { Text = label.Name, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
            Grid.SetColumn(picker, 1);
            row.Children.Add(picker);
            var save = new Button { Content = "Apply" };
            AutomationProperties.SetName(save, $"Apply space for {label.Name}");
            Grid.SetColumn(save, 2);
            row.Children.Add(save);
            save.Click += async (_, _) =>
            {
                if (picker.SelectedItem is not ComboBoxItem item) return;
                LabelScopeList.IsEnabled = false;
                LabelScopeNotice.Text = "";
                try
                {
                    var target = (string?)item.Tag;
                    var (current, removals) = await ViewModel.ChangeLabelScopeAsync(label.Id, target, false);
                    if (removals.Count != 0)
                    {
                        var dialog = new ConfirmWindow("Change label space?",
                            TaskApplicationService.DescribeLabelScopeRemovals(current, removals), "Change space", showCancel: true);
                        if (!await dialog.ShowDialog<bool>(this)) return;
                        await ViewModel.ChangeLabelScopeAsync(label.Id, target, true);
                    }
                    await RefreshLabelsAsync();
                }
                catch (Exception error)
                {
                    LabelScopeNotice.Text = error.Message;
                }
                finally
                {
                    LabelScopeList.IsEnabled = true;
                }
            };
            LabelScopeList.Children.Add(row);
        }
    }

}
