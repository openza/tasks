using System.Collections.ObjectModel;
using System.Diagnostics;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Application.Sync;
using Openza.Tasks.Application.Runtime;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Services;
using Openza.Tasks.Core.Sync;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.ViewModels.Editing;
using Openza.Tasks.Desktop.ViewModels.Navigation;
using Openza.Tasks.Desktop.Services.Continuity;
using FluentIcons.Common;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private const string TodoistTokenKey = "todoist-token";
    private const string ManualSyncBusyStatusMessage = "Another sync is already running.";
    private readonly ITaskStore _store;
    private readonly TaskApplicationService _taskService;
    private readonly ICredentialStore _credentials;
    private readonly HttpClient _httpClient = new();
    private readonly ConnectedSyncApplicationService _connectedSync;
    private readonly IDesktopMicrosoftAuthService _microsoftAuth;
    private readonly Func<string, ISyncProvider> _microsoftSyncProviderFactory;
    private readonly CloudBackupService? _cloudService;
    private readonly Func<string, ISyncProvider> _todoistSyncProviderFactory;
    private readonly Func<string, string, ITaskProjectMoveProvider> _todoistMoveProviderFactory;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private bool _isSyncing;
    private long _detailEditVersion;
    private int _detailUpdateDepth;
    private string? _sourceDateMismatchAcknowledgementKey;
    private readonly GitHubIssueService _gitHubIssueService;
    private readonly DesktopPreferencesStore _preferencesStore;
    private readonly IPersonalCloudSetupService? _personalCloudSetup;
    private readonly Openza.Tasks.Desktop.Services.Continuity.WindowsContinuitySession? _continuitySession;
    public string? SessionCloudNotice => _continuitySession?.CloudAccessInhibited == true
        ? Openza.Tasks.Desktop.Services.Continuity.WindowsContinuitySession.CloudAccessNotice : null;
    private bool AllowSessionCloudAccess()
    {
        if (SessionCloudNotice is not { } notice) return true;
        ReportError(notice);
        return false;
    }
    private readonly Lazy<BackupService?> _backupService;
    private readonly List<ProjectItem> _projects = [];
    private readonly List<LabelItem> _labels = [];
    private readonly Dictionary<string, int> _projectCounts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedTaskGroups = new(StringComparer.Ordinal);
    private string _defaultSpaceId = SpaceIds.Default;
    private string? _currentSpaceId;
    private SpaceNavigationItemViewModel? _selectedSpace;
    private NavigationItemViewModel? _selectedNavigation;
    private ProjectNavigationItemViewModel? _selectedProject;
    private TaskListItemViewModel? _selectedTask;
    private string _quickAddTitle = string.Empty;
    private string _searchText = string.Empty;
    private string _projectSearchText = string.Empty;
    private int _projectFilterIndex;
    private string _pageTitle = "Inbox";
    private string _pageSubtitle = SubtitleFor(TaskListKind.Inbox);
    private string _calendarListSubtitle = SubtitleFor(TaskListKind.Calendar);
    private string _statusMessage = "Ready";
    private bool _isStatusMessagePersistent;
    private bool _canUndoTaskDeletion;
    private string? _deletedChecklistItemParentId;
    private bool _isBusy;
    private string _detailTitle = string.Empty;
    private string _detailNotes = string.Empty;
    private int _detailStatusIndex;
    private bool _detailWorkflowDraftPreservesCompletion;
    private string _detailSaveText = string.Empty;
    private string? _keptOpenRowId;
    private TaskQuery? _lastShownQuery;
    private int _detailPriorityIndex = 1;
    private DateTimeOffset? _detailDate;
    private DateTimeOffset? _detailDeadline;
    private DateTimeOffset? _detailReminder;
    private DateTime? _detailReminderDate;
    private TimeSpan? _detailReminderTime;
    private string? _detailReminderValidationError;
    private DateTimeOffset? _detailScheduledStart;
    private DateTimeOffset? _detailScheduledEnd;
    private DateTime? _detailScheduleDate;
    private TimeSpan? _detailScheduleTime;
    private decimal? _detailScheduleDurationMinutes;
    private bool _hasDetailScheduleEdit;
    private string? _detailScheduleValidationError;
    private readonly TimeZoneInfo _reminderTimeZone;
    private string _detailLabels = string.Empty;
    private ProjectOptionViewModel? _detailProject;
    private string _newProjectName = string.Empty;
    private int _sortIndex;
    private int _sortDirectionIndex;
    private readonly List<ConnectedTaskViewModel> _allConnectedTasks = [];
    private string _todoistToken = string.Empty;
    private string _todoistConnectionText = "Not connected.";
    private bool _isTodoistConnected;
    private int _priorityFilterIndex;
    private int _repeatFilterIndex;
    private int _groupIndex;
    private int _connectedSourceFilterIndex;
    private int _connectedProjectFilterIndex;
    private bool _showSkippedConnectedTasks;
    private string _connectedSearchText = string.Empty;
    private LabelOptionViewModel? _selectedLabelFilter;
    private string? _restoredLabelFilterId;
    private string? _activeTaskViewSettingsKey;
    private bool _suppressTaskViewPreferenceSave;
    internal bool IsTaskViewPreferenceSaveSuppressed => _suppressTaskViewPreferenceSave;
    private RestorePointViewModel? _selectedRestorePoint;
    private string _gitHubToken = string.Empty;
    private string _gitHubConnectionText = "Not connected.";
    private string _gitHubDefaultRepository = string.Empty;
    private string _gitHubActionText = "Create GitHub issue";
    private TaskExternalLinkInfo? _selectedGitHubLink;
    private bool _automaticSyncEnabled;
    private string _personalCloudStatusText = "Not connected";
    private string _personalCloudSummaryText = "Keep every Openza task available through your own Cloudflare account.";
    private string _personalCloudActionText = "Set up Personal Cloud";
    private bool _isConnectingPersonalCloud;

    public MainWindowViewModel(ITaskStore store)
        : this(store, DesktopCredentialStore.Create(DesktopDataPaths.Runtime))
    {
    }

    public MainWindowViewModel(
        ITaskStore store,
        ICredentialStore credentials,
        Func<string, string, ITaskProjectMoveProvider>? todoistMoveProviderFactory = null,
        DesktopPreferencesStore? preferencesStore = null,
        Func<string, ISyncProvider>? todoistSyncProviderFactory = null,
        IDesktopMicrosoftAuthService? microsoftAuth = null,
        Func<string, ISyncProvider>? microsoftSyncProviderFactory = null,
        CloudBackupService? cloudService = null,
        BackupService? backupService = null,
        GitHubIssueService? gitHubIssueService = null,
        IPersonalCloudSetupService? personalCloudSetup = null,
        Openza.Tasks.Desktop.Services.Continuity.WindowsContinuitySession? continuitySession = null,
        TimeZoneInfo? reminderTimeZone = null,
        OpenzaRuntimeContext? syncRuntimeOverride = null)
    {
        _store = store;
        _reminderTimeZone = reminderTimeZone ?? TimeZoneInfo.Local;
        CalendarDay.PropertyChanged += OnCalendarDayViewModelPropertyChanged;
        _continuitySession = continuitySession ?? Openza.Tasks.Desktop.Services.Continuity.WindowsContinuityHost.Session;
        _personalCloudSetup = personalCloudSetup is not null && _continuitySession is not null ? _continuitySession.GuardCloudService(personalCloudSetup) : personalCloudSetup;
        if (_personalCloudSetup is IPersonalCloudInitialSyncProgressService progressService)
            progressService.InitialSyncProgressChanged += ApplyInitialSyncProgress;
        _taskService = new TaskApplicationService(store, () => _personalCloudSetup?.CurrentConnection);
        if (store is SqliteTaskStore sqlite) sqlite.PersonalCloudConnection = () => _personalCloudSetup?.CurrentConnection;
        _credentials = _continuitySession?.AppCredentials ?? credentials;
        _microsoftAuth = microsoftAuth ?? new DesktopMicrosoftAuthService(_credentials);
        _microsoftSyncProviderFactory = microsoftSyncProviderFactory ?? (token => new MicrosoftToDoProvider(_httpClient, token));
        _cloudService = cloudService;
        _gitHubIssueService = gitHubIssueService ?? new GitHubIssueService(_httpClient);
        if (SessionCloudNotice is { } sessionCloudNotice)
        {
            _personalCloudStatusText = "Paused";
            _personalCloudSummaryText = sessionCloudNotice;
        }
        else if (_personalCloudSetup?.CurrentConnection is { } personalCloud)
        {
            _personalCloudStatusText = "Connected";
            _personalCloudSummaryText = $"This computer is connected with {personalCloud.ServiceOrigin.Host}.";
        }
        if (_personalCloudSetup?.CurrentConnection is not null)
        {
            _personalCloudActionText = "Manage Personal Cloud";
        }
        _preferencesStore = preferencesStore ?? CreatePreferencesStore(store);
        _todoistSyncProviderFactory = todoistSyncProviderFactory ?? (token => new TodoistProvider(_httpClient, token));
        _todoistMoveProviderFactory = todoistMoveProviderFactory ??
            ((token, connectionId) => new TodoistProvider(_httpClient, token, connectionId));
        _connectedSync = new ConnectedSyncApplicationService(store,
            new DesktopSyncProviderResolver(_credentials, _preferencesStore, _microsoftAuth,
                _todoistSyncProviderFactory, _microsoftSyncProviderFactory),
            syncRuntimeOverride ?? DesktopDataPaths.Runtime, _personalCloudSetup);
        _backupService = new Lazy<BackupService?>(() => backupService ?? (store is SqliteTaskStore sqliteStore
            ? new BackupService(
                sqliteStore.DatabasePath,
                Path.GetFullPath(sqliteStore.DatabasePath) == Path.GetFullPath(DesktopDataPaths.DatabasePath)
                    ? DesktopDataPaths.RestorePointDirectory
                    : Path.Combine(Path.GetDirectoryName(sqliteStore.DatabasePath)!, "restore-points"),
                context: new BackupContext(
                    "Openza.Tasks.Desktop",
                    DesktopDataPaths.Runtime.Channel.ToString().ToLowerInvariant(),
                    CurrentAppVersion),
                databaseReplacementLeaseFactory: Path.GetFullPath(sqliteStore.DatabasePath) == Path.GetFullPath(DesktopDataPaths.DatabasePath)
                    ? () => Openza.Tasks.Application.Runtime.ChannelRuntimeLease.AcquireDatabaseReplacement(DesktopDataPaths.Runtime)
                    : null,
                personalCloudConnected: () => _taskService.IsPersonalCloudConnected)
            : null));
    }

    private static string CurrentAppVersion =>
        typeof(MainWindowViewModel).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), inherit: false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion.Split('+')[0]
        ?? typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString(3)
        ?? "unknown";

    public string AppVersion => CurrentAppVersion;
    public string ReleaseNotesUrl => ProjectLinks.ReleaseNotesFor(AppVersion, DesktopDataPaths.Runtime.Channel);
    public string PackageVersionText => InstalledPackageVersion.GetMsixVersion() is { } version
        ? $"MSIX package version: {version}"
        : "MSIX package: Not packaged";

    internal DesktopPreferencesStore PreferencesStore => _preferencesStore;

    private static DesktopPreferencesStore CreatePreferencesStore(ITaskStore store)
    {
        if (store is SqliteTaskStore sqliteStore &&
            Path.GetDirectoryName(sqliteStore.DatabasePath) is { } dataDirectory)
        {
            return new DesktopPreferencesStore(Path.GetFullPath(sqliteStore.DatabasePath) == Path.GetFullPath(DesktopDataPaths.Runtime.DatabasePath)
                ? DesktopDataPaths.SettingsPath : Path.Combine(dataDirectory, "settings.json"));
        }

        return new DesktopPreferencesStore();
    }

    public ObservableCollection<NavigationItemViewModel> NavigationItems { get; } =
    [
        new("Inbox", TaskListKind.Inbox, Icon.MailInbox),
        new("Next Actions", TaskListKind.NextActions, Icon.StarArrowRight),
        new("Waiting For", TaskListKind.Waiting, Icon.ClockPause),
        new("Someday", TaskListKind.Someday, Icon.ClockAlarm),
        new("Today", TaskListKind.Today, Icon.WeatherSunny),
        new("Calendar", TaskListKind.Calendar, Icon.CalendarMonth),
        new("Overdue", TaskListKind.Overdue, Icon.CalendarError),
        new("Projects", TaskListKind.Open, Icon.Folder),
        new("Completed", TaskListKind.Completed, Icon.CheckboxChecked),
        new("Recently deleted", TaskListKind.Deleted, Icon.Delete),
    ];

    public ObservableCollection<ProjectNavigationItemViewModel> ProjectItems { get; } = [];
    private readonly NavigationItemViewModel _noProjectNavigation = new("No project", TaskListKind.NoProject, Icon.Folder);
    private readonly ObservableCollection<ProjectPaneRow> _projectPaneRows = [new("All tasks"), new NoProjectPaneRow()];
    private IReadOnlyDictionary<string, OpenWorkflowCounts> _projectStatusCounts = new Dictionary<string, OpenWorkflowCounts>();
    private ProjectPaneRow AllTasksRow => _projectPaneRows[0];
    private NoProjectPaneRow NoProjectRow => (NoProjectPaneRow)_projectPaneRows[1];
    public IReadOnlyList<ProjectPaneRow> ProjectPaneRows => _projectPaneRows;
    public ProjectPaneRow? SelectedProjectPaneRow => _asked is { Project: { } askedProject }
        ? ProjectItems.FirstOrDefault(item => item.Project.Id == askedProject.Project.Id) ?? askedProject
        : (_asked is null ? SelectedProject : null) ??
            ((_asked?.Navigation ?? SelectedNavigation)?.Kind switch
            {
                TaskListKind.Open => AllTasksRow,
                TaskListKind.NoProject => (ProjectPaneRow)NoProjectRow,
                _ => null,
            });
    public bool IsNoProjectView => SelectedNavigation?.Kind == TaskListKind.NoProject;
    public NavigationItemViewModel? SelectedSidebarNavigation =>
        (_asked?.Navigation ?? SelectedNavigation) is { Kind: TaskListKind.NoProject }
            ? OpenNavigation
            : _asked?.Navigation ?? SelectedNavigation;
    public ObservableCollection<ProjectOptionViewModel> ProjectOptions { get; } = [];
    public ObservableCollection<SpaceNavigationItemViewModel> SpaceItems { get; } = [];
    public ObservableCollection<SpaceNavigationItemViewModel> EditableSpaceItems { get; } = [];

    /// <summary>With one space there is nothing to switch, so the sidebar hides the space picker.</summary>
    public bool HasSeveralSpaces => SpaceItems.Count(item => item.Space is not null) > 1;

    /// <summary>The name of the space whose list is shown, for beside the list title.</summary>
    public string ShownSpaceName => SpaceItems.FirstOrDefault(item => item.SpaceId == _currentSpaceId)?.Title ?? string.Empty;

    public bool ShowsSpaceName => HasSeveralSpaces && ShownSpaceName.Length > 0;
    private readonly RowCollection<TaskListItemViewModel> _taskRows = [];
    private readonly RowCollection<TaskListEntryViewModel> _entryRows = [];
    public ObservableCollection<TaskListItemViewModel> Tasks => _taskRows;
    public ObservableCollection<TaskListEntryViewModel> TaskEntries => _entryRows;
    public CalendarDayViewModel CalendarDay { get; } = new();
    public ObservableCollection<LabelOptionViewModel> LabelFilterOptions { get; } = [];
    public ObservableCollection<string> LabelSuggestions { get; } = [];
    public ObservableCollection<ConnectedTaskViewModel> FilteredConnectedTasks { get; } = [];
    public ObservableCollection<string> ConnectedSourceOptions { get; } = ["All sources"];
    public ObservableCollection<string> ConnectedProjectOptions { get; } = ["All lists"];
    public ObservableCollection<TaskListItemViewModel> Subtasks { get; } = [];
    public ObservableCollection<TaskListItemViewModel> VisibleSubtasks { get; } = [];
    public ObservableCollection<string> DetailLabelItems { get; } = [];
    public ObservableCollection<RestorePointViewModel> RestorePoints { get; } = [];
    public ObservableCollection<TodoistRoutingRuleViewModel> TodoistRoutingRules { get; } = [];
    public ObservableCollection<TodoistRoutingChoiceViewModel> TodoistRoutingLabelChoices { get; } = [];
    public ObservableCollection<TodoistRoutingChoiceViewModel> TodoistRoutingSpaceChoices { get; } = [];
    public ObservableCollection<TodoistRoutingChoiceViewModel> TodoistRoutingProjectChoices { get; } = [];

    public SpaceNavigationItemViewModel? SelectedSpace
    {
        get => _selectedSpace;
        set
        {
            // The picker follows the space asked for; the list changes when its rows are ready.
            SetProperty(ref _selectedSpace, value);
        }
    }

    public NavigationItemViewModel? SelectedNavigation
    {
        get => _selectedNavigation;
        set
        {
            var contextChanged = _selectedNavigation?.Kind != value?.Kind;
            if (SetProperty(ref _selectedNavigation, value))
            {
                OnPropertyChanged(nameof(PageDateText));
                if (contextChanged)
                {
                    ClearProjectJump();
                    _collapsedTaskGroups.Clear();
                }
                OnPropertyChanged(nameof(EmptyStateTitle));
                OnPropertyChanged(nameof(IsGetStartedVisible));
                OnPropertyChanged(nameof(EmptyStateMessage));
                OnPropertyChanged(nameof(IsCalendarView));
                OnPropertyChanged(nameof(IsCalendarDayView));
                OnPropertyChanged(nameof(IsCalendarWeekView));
                OnPropertyChanged(nameof(IsCalendarTimelineView));
                OnPropertyChanged(nameof(IsCalendarListView));
                OnPropertyChanged(nameof(SelectedProjectPaneRow));
                OnPropertyChanged(nameof(IsNoProjectView));
                OnPropertyChanged(nameof(IsRecentlyDeletedView));
                OnPropertyChanged(nameof(SelectedSidebarNavigation));
            }
        }
    }

    public bool IsCalendarView => SelectedNavigation?.Kind == TaskListKind.Calendar;
    public bool IsCalendarDayView => IsCalendarView && CalendarDay.IsDayView;
    public bool IsCalendarWeekView => IsCalendarView && CalendarDay.IsWeekView;
    public bool IsCalendarTimelineView => IsCalendarView && CalendarDay.IsTimelineView;
    public bool IsCalendarListView => IsCalendarView && !CalendarDay.IsTimelineView;

    public ProjectNavigationItemViewModel? SelectedProject
    {
        get => _selectedProject;
        set
        {
            if (IsRebuildingProjects && value is null) return;
            var contextChanged = !string.Equals(_selectedProject?.Project.Id, value?.Project.Id, StringComparison.Ordinal);
            if (SetProperty(ref _selectedProject, value))
            {
                if (contextChanged)
                {
                    ClearProjectJump();
                    _collapsedTaskGroups.Clear();
                }
                OnPropertyChanged(nameof(HasSelectedProject));
                OnPropertyChanged(nameof(PageDateText));
                OnPropertyChanged(nameof(CanGoToSelectedTaskProject));
                OnPropertyChanged(nameof(IsGetStartedVisible));
                OnPropertyChanged(nameof(SelectedProjectPaneRow));
            }
        }
    }

    public bool HasSelectedProject => SelectedProject is not null;

    public TaskListItemViewModel? SelectedTask
    {
        get => _selectedTask;
        set
        {
            _taskSelectionState.RememberDisplayed(value?.Task.Id);
            var taskChanged = _selectedTask?.Task.Id != value?.Task.Id;
            if (SetProperty(ref _selectedTask, value))
            {
                using var detailUpdate = BeginDetailUpdate();
                if (taskChanged)
                {
                    if (_keptOpenRowId is not null && _keptOpenRowId != value?.Task.Id)
                    {
                        // The kept row goes where it belongs once its task is no longer open.
                        _keptOpenRowId = null;
                        Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = RefreshAsync());
                    }
                    DetailSaveText = string.Empty;
                    Subtasks.Clear();
                    RefreshVisibleSubtasks();
                    SetSelectedGitHubLink(null);
                }
                LoadDetails(value?.Task);
                OnPropertyChanged(nameof(DetailWorkflowStatus));
                OnPropertyChanged(nameof(HasSelectedTask));
                OnPropertyChanged(nameof(HasNoSelectedTask));
                OnPropertyChanged(nameof(CanGoToSelectedTaskProject));
                OnPropertyChanged(nameof(CompletionActionText));
                NotifyTaskMetadataChanged();
            }
        }
    }

    public bool HasSelectedTask => SelectedTask is not null;
    public bool IsDetailTitleReadOnly => SelectedTask?.Task is { } task && !TaskFieldCapabilities.CanEdit(task, "title");
    public bool CanEditDetailDate => SelectedTask?.CanEditDate == true;
    public bool CanEditDetailDeadline => SelectedTask?.Task is { } task && TaskFieldCapabilities.CanEdit(task, "deadlineOn");
    public bool HasNoSelectedTask => !HasSelectedTask;
    public string CompletionActionText => SelectedTask?.Task.IsCompleted == true ? "Reopen" : "Complete";
    public bool HasNoTasks => Tasks.Count == 0;
    // Never says a list is empty before it has been read.
    public bool ShowEmptyState => HasNoTasks && _hasReadList;
    public string EmptyStateTitle => HasActiveListFilters ? "No matching tasks" : SelectedNavigation?.Kind switch
    {
        TaskListKind.Inbox => "Inbox is clear",
        TaskListKind.Today => "Nothing for today",
        TaskListKind.Calendar => "No dated tasks",
        TaskListKind.Overdue => "Nothing overdue",
        TaskListKind.Waiting => "Nothing waiting",
        TaskListKind.Someday => "No someday tasks",
        TaskListKind.NoProject => "No open tasks without a project",
        TaskListKind.Completed => "No completed tasks yet",
        TaskListKind.Deleted => "No recently deleted tasks",
        _ => "Nothing here",
    };
    public string EmptyStateMessage => HasActiveListFilters
        ? "Change or clear your search and filters to see more tasks."
        : SelectedNavigation?.Kind switch
    {
        TaskListKind.Inbox when HasConnectedTasks => "Clarify captured tasks here, or review tasks waiting from connected apps.",
        TaskListKind.Inbox => "Capture anything on your mind here. Clarify it later when you are ready.",
        TaskListKind.NextActions => "Clarified next actions will appear here.",
        TaskListKind.Today => "Tasks dated, scheduled, or repeating today will appear here.",
        TaskListKind.Calendar => "Dated work will appear here.",
        TaskListKind.Overdue => "Nothing needs recovery right now.",
        TaskListKind.Waiting => "Delegated or blocked tasks you are waiting on will appear here.",
        TaskListKind.Someday => "Ideas you may want later will appear here.",
        TaskListKind.NoProject => "Open tasks without a project will appear here.",
        TaskListKind.Completed => "Completed tasks will appear here.",
        TaskListKind.Deleted => "Deleted tasks can be restored for 30 days.",
        _ => "Create a task to start filling this list.",
    };
    public string EmptyStateActionText => HasActiveListFilters ? "Clear filters" : "Add task";
    /// <summary>Where reminders are read from; null when the data store has none.</summary>
    internal SqliteTaskStore? ReminderStore => _store as SqliteTaskStore;

    /// <summary>Shows a task in the All tasks or Completed list of its Space and opens it.</summary>
    /// <summary>Shows one task, such as a reminded one, even when the list's saved filters would hide it.</summary>
    public async Task<bool> OpenTaskByIdAsync(string taskId)
    {
        await RunBusyAsync(async () =>
        {
            if (await _store.GetTaskAsync(taskId) is not { } task) return;
            var spaceId = SpaceItems.FirstOrDefault(item => item.SpaceId == task.SpaceId && item.Space is not null)?.SpaceId ?? _currentSpaceId;
            var navigation = NavigationItems.First(item => item.Kind == (task.IsCompleted ? TaskListKind.Completed : TaskListKind.Open));
            var changesSpace = spaceId != _currentSpaceId;
            // Bound selection events must not queue a save of these temporary filters.
            _suppressTaskViewPreferenceSave = true;
            try
            {
                if (!await ShowListAsync(new ListTarget(spaceId, navigation, null)
                    {
                        Adjust = view => view with { Priority = 0, Repeat = 0, LabelId = null, Search = string.Empty },
                    }, task.Id)) return;
            }
            finally
            {
                _suppressTaskViewPreferenceSave = false;
            }
            if (changesSpace)
                await SaveListPreferenceAsync(preferences => preferences with { SelectedSpaceId = spaceId, HasSelectedSpace = true });
        });
        return SelectedTask?.Task.Id == taskId;
    }

    public string DatabasePath => (_store as SqliteTaskStore)?.DatabasePath ?? "Custom data store";
    public bool HasNoConnectedTasks => FilteredConnectedTasks.Count == 0;
    public int ConnectedTaskCount => _allConnectedTasks.Count;
    public int WaitingConnectedTaskCount => _allConnectedTasks.Count(item => !item.Source.IsSkipped);
    public int SkippedConnectedTaskCount => _allConnectedTasks.Count(item => item.Source.IsSkipped);
    public bool HasConnectedTasks => ConnectedTaskCount > 0;
    public bool CanAddAllConnectedTasks => WaitingConnectedTaskCount > 0 && !ConnectedAdoptionProgress.IsRunning;
    public bool ShowAddAllConnectedTasks => WaitingConnectedTaskCount > 0 || ConnectedAdoptionProgress.IsRunning;
    public string AddAllConnectedTasksText => $"Add all {(ConnectedAdoptionProgress.IsRunning ? ConnectedAdoptionProgress.Total : WaitingConnectedTaskCount)} to Inbox";
    public string ConnectedTasksSummary => SkippedConnectedTaskCount == 0
        ? WaitingConnectedTaskCount == 1
            ? "1 task is waiting. Add it to Inbox first, then clarify it like any other task."
            : $"{WaitingConnectedTaskCount} tasks are waiting. Add them to Inbox first, then clarify them like any other task."
        : $"{WaitingConnectedTaskCount} waiting, {SkippedConnectedTaskCount} skipped. Skipped tasks stay recoverable here.";
    public bool HasSubtasks => Subtasks.Count > 0;
    public string SubtasksProgressText => $"{Subtasks.Count(subtask => subtask.Task.IsCompleted)}/{Subtasks.Count}";
    public bool HasSourceTask => SelectedTask?.Task is { } task && (task.IsProviderTask || task.HasProviderSource);
    // Not shown a second time while the task's notes are still the copy made from To Do.
    public bool HasSourceDescription => SelectedTask?.Task is { } task && !string.IsNullOrWhiteSpace(task.SourceDescription) &&
        !(task.SourceIntegrationId == IntegrationIds.MicrosoftToDo &&
            task.SourceDescription.ReplaceLineEndings("\n").Trim() == task.Notes?.ReplaceLineEndings("\n").Trim());
    // Notes too long to copy when the task was added: still readable after To Do stops returning the task.
    public bool HasKeptToDoNotes => SelectedTask?.Task is { LostMicrosoftToDoLink: true, HasProviderSource: false } task &&
        task.SourceDescription?.Trim() is { Length: > 0 } notes &&
        System.Text.Encoding.UTF8.GetByteCount(notes) > 4096;
    public bool HasLocalTaskMetadata => SelectedTask?.Task.IntegrationId == IntegrationIds.Local;
    public string SourceTaskName => IntegrationIds.DisplayName(
        SelectedTask?.Task.SourceIntegrationId ?? SelectedTask?.Task.IntegrationId ?? IntegrationIds.Local);
    public string SourceTaskHeader => $"Source: {SourceTaskName}";
    public string SourceTaskTitle => string.IsNullOrWhiteSpace(SelectedTask?.Task.SourceTitle)
        ? SelectedTask?.Task.Title ?? string.Empty
        : SelectedTask.Task.SourceTitle;
    public string SourceTaskDescription => SelectedTask?.Task.SourceDescription ?? string.Empty;
    public string SourceTaskDescriptionHint => $"From {SourceTaskName}";
    public string SourceTaskProject => string.IsNullOrWhiteSpace(SelectedTask?.Task.SourceProjectName)
        ? "No source project"
        : SelectedTask.Task.SourceProjectName;
    public string SourceTaskDate => FormatTaskDate(SelectedTask?.Task.SourcePlannedMoment);
    public string SourceTaskDeadline => FormatTaskDate(SelectedTask?.Task.SourceDeadlineMoment);
    public string SourceTaskPriority => SelectedTask?.Task.SourcePriority is { } priority
        ? FormatPriority(TaskPriorities.FromSource(SelectedTask.Task.SourceIntegrationId, priority))
        : "No priority";
    public string SourceTaskCreated => SelectedTask?.Task is { } task ? FormatTaskDate(task.CreatedAt) : string.Empty;
    public string SourceTaskRecurrence => RepeatRule.DescribeSource(SelectedTask?.Task.SourceRecurrenceRule) ?? "Not recurring";
    public string LocalTaskCreated => SelectedTask?.Task is { } localTask ? FormatTaskDateTime(localTask.CreatedAt) : string.Empty;
    public string LocalTaskUpdated => SelectedTask?.Task.UpdatedAt is { } updatedAt ? FormatTaskDateTime(updatedAt) : "Not modified";
    public bool HasSourceDateMismatch => BuildSourceDateMismatch() is not null;
    public string SourceDateMismatchTitle => BuildSourceDateMismatch()?.Title ?? string.Empty;
    public string SourceDateMismatchMessage => BuildSourceDateMismatch()?.Message ?? string.Empty;
    public string UseSourceDatesText => BuildSourceDateMismatch()?.UseSourceText ?? string.Empty;
    public bool HasNoTodoistRoutingRules => TodoistRoutingRules.Count == 0;
    public bool IsUpdatingDetails => _detailUpdateDepth > 0;

    public bool AutomaticSyncEnabled
    {
        get => _automaticSyncEnabled;
        private set
        {
            if (SetProperty(ref _automaticSyncEnabled, value)) NotifyCloudBacklogChanged();
        }
    }

    public int ConnectedSourceFilterIndex
    {
        get => _connectedSourceFilterIndex;
        set => SetProperty(ref _connectedSourceFilterIndex, value);
    }

    public int ConnectedProjectFilterIndex
    {
        get => _connectedProjectFilterIndex;
        set => SetProperty(ref _connectedProjectFilterIndex, value);
    }

    public bool ShowSkippedConnectedTasks
    {
        get => _showSkippedConnectedTasks;
        set => SetProperty(ref _showSkippedConnectedTasks, value);
    }

    public RestorePointViewModel? SelectedRestorePoint
    {
        get => _selectedRestorePoint;
        set => SetProperty(ref _selectedRestorePoint, value);
    }

    public string GitHubToken
    {
        get => _gitHubToken;
        set => SetProperty(ref _gitHubToken, value);
    }

    public string GitHubConnectionText
    {
        get => _gitHubConnectionText;
        private set => SetProperty(ref _gitHubConnectionText, value);
    }

    public string GitHubDefaultRepository
    {
        get => _gitHubDefaultRepository;
        set => SetProperty(ref _gitHubDefaultRepository, value);
    }

    public string GitHubActionText
    {
        get => _gitHubActionText;
        private set => SetProperty(ref _gitHubActionText, value);
    }

    public string TodoistToken
    {
        get => _todoistToken;
        set => SetProperty(ref _todoistToken, value);
    }

    public string TodoistConnectionText
    {
        get => _todoistConnectionText;
        private set => SetProperty(ref _todoistConnectionText, value);
    }

    public bool HasConnectedTaskApp => IsPersonalCloudConnected || IsTodoistConnected || _preferencesStore.Load().MicrosoftToDoAccount is not null;

    private bool IsTodoistConnected
    {
        get => _isTodoistConnected;
        set
        {
            if (SetProperty(ref _isTodoistConnected, value))
                OnPropertyChanged(nameof(HasConnectedTaskApp));
        }
    }

    public int PriorityFilterIndex
    {
        get => _priorityFilterIndex;
        set
        {
            if (SetProperty(ref _priorityFilterIndex, value))
            {
                NotifyListFilterStateChanged();
            }
        }
    }

    public int RepeatFilterIndex
    {
        get => _repeatFilterIndex;
        set
        {
            if (SetProperty(ref _repeatFilterIndex, value))
            {
                NotifyListFilterStateChanged();
            }
        }
    }

    public int GroupIndex
    {
        get => _groupIndex;
        set
        {
            if (SetProperty(ref _groupIndex, value))
            {
                _collapsedTaskGroups.Clear();
                OnPropertyChanged(nameof(GroupSummary));
                OnPropertyChanged(nameof(IsGroupedByProject));
                OnPropertyChanged(nameof(IsGroupedByDate));
            }
        }
    }

    /// <summary>Rows grouped under project headings need not name their project again.</summary>
    public bool IsGroupedByProject => GroupIndex == 2;

    /// <summary>Rows under date headings need not repeat their date.</summary>
    public bool IsGroupedByDate => GroupIndex == 1;

    public string GroupSummary => $"Group: {GroupIndex switch
    {
        1 => "Date",
        2 => "Project",
        3 => "Status",
        4 => "Priority",
        5 => "Label",
        6 => "Source",
        7 => "Repeating",
        8 => "Created",
        9 => "Completed",
        _ => "None",
    }}";

    public LabelOptionViewModel? SelectedLabelFilter
    {
        get => _selectedLabelFilter;
        set
        {
            if (SetProperty(ref _selectedLabelFilter, value))
            {
                _restoredLabelFilterId = value?.LabelId;
                NotifyListFilterStateChanged();
            }
        }
    }

    public bool HasPriorityFilter => PriorityFilterIndex > 0;

    public bool HasRepeatFilter => RepeatFilterIndex > 0;

    public bool HasLabelFilter => SelectedLabelFilter?.LabelId is not null;

    public bool HasActiveOptionFilters => ActiveOptionFilterCount > 0;

    public bool HasActiveListFilters => !string.IsNullOrWhiteSpace(SearchText) || HasActiveOptionFilters;

    public string FilterSummary => ActiveOptionFilterCount == 0 ? "Filters" : $"Filters ({ActiveOptionFilterCount})";

    public string FilterAutomationName => ActiveOptionFilterCount == 0
        ? "Filters"
        : $"Filters, {ActiveOptionFilterCount} active";

    public string PriorityFilterChipText => $"Priority: {PriorityFilterIndex switch
    {
        1 => "Urgent",
        2 => "High",
        3 => "Normal",
        4 => "Low",
        _ => "All",
    }}  ×";

    public string RepeatFilterChipText => $"Repeating: {(RepeatFilterIndex == 1 ? "Exclude" : "Only")}  ×";

    public string LabelFilterChipText => $"Label: {SelectedLabelFilter?.Title ?? "Label"}  ×";

    public string FilterNotice
    {
        get
        {
            var parts = new List<string>();
            if (HasLabelFilter) parts.Add($"tasks labelled {SelectedLabelFilter?.Title}");
            if (HasPriorityFilter) parts.Add(PriorityFilterIndex switch { 1 => "Urgent priority", 2 => "High priority", 3 => "Normal priority", _ => "Low priority" });
            if (HasRepeatFilter) parts.Add(RepeatFilterIndex == 1 ? "tasks that don't repeat" : "repeating tasks");
            return "Showing only " + string.Join(", ", parts);
        }
    }

    private int ActiveOptionFilterCount =>
        (HasPriorityFilter ? 1 : 0) +
        (HasRepeatFilter ? 1 : 0) +
        (HasLabelFilter ? 1 : 0);

    private void NotifyListFilterStateChanged()
    {
        OnPropertyChanged(nameof(HasPriorityFilter));
        OnPropertyChanged(nameof(HasRepeatFilter));
        OnPropertyChanged(nameof(HasLabelFilter));
        OnPropertyChanged(nameof(HasActiveOptionFilters));
        OnPropertyChanged(nameof(HasActiveListFilters));
        OnPropertyChanged(nameof(IsGetStartedVisible));
        OnPropertyChanged(nameof(FilterSummary));
        OnPropertyChanged(nameof(FilterAutomationName));
        OnPropertyChanged(nameof(PriorityFilterChipText));
        OnPropertyChanged(nameof(RepeatFilterChipText));
        OnPropertyChanged(nameof(LabelFilterChipText));
        OnPropertyChanged(nameof(FilterNotice));
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(EmptyStateMessage));
        OnPropertyChanged(nameof(EmptyStateActionText));
    }

    public string QuickAddTitle
    {
        get => _quickAddTitle;
        set => SetProperty(ref _quickAddTitle, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                OnPropertyChanged(nameof(HasActiveListFilters));
                OnPropertyChanged(nameof(IsGetStartedVisible));
                OnPropertyChanged(nameof(EmptyStateTitle));
                OnPropertyChanged(nameof(EmptyStateMessage));
                OnPropertyChanged(nameof(EmptyStateActionText));
            }
        }
    }

    public string ProjectSearchText
    {
        get => _projectSearchText;
        set => SetProperty(ref _projectSearchText, value);
    }

    public int ProjectFilterIndex
    {
        get => _projectFilterIndex;
        set => SetProperty(ref _projectFilterIndex, value);
    }

    public string PageTitle
    {
        get => _pageTitle;
        private set
        {
            if (SetProperty(ref _pageTitle, value)) OnPropertyChanged(nameof(PageDateText));
        }
    }

    /// <summary>The day beside the Today title, such as "Fri 25 December"; empty on other lists.</summary>
    public string PageDateText => SelectedProject is null && SelectedNavigation is { Kind: TaskListKind.Today } today &&
        PageTitle == today.PageTitle
        ? DateTime.Today.ToString("ddd d MMMM", System.Globalization.CultureInfo.CurrentCulture)
        : string.Empty;

    public string PageSubtitle
    {
        get => _pageSubtitle;
        private set => SetProperty(ref _pageSubtitle, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            _isSyncError = false;
            _movedProject = null;
            StatusDetail = null;
            CanUndoTaskDeletion = false;
            IsStatusMessagePersistent = false;
            if (value != _taskBulkUndoStatus) DropTaskBulkUndo();
            SetProperty(ref _statusMessage, value);
            OnPropertyChanged(nameof(CanOpenMovedProject));
            NotifyTaskBulkStatus();
        }
    }

    private string? _statusDetail;
    /// <summary>The technical text behind the message, for "Show details".</summary>
    public string? StatusDetail { get => _statusDetail; private set => SetProperty(ref _statusDetail, value); }

    public bool IsStatusMessagePersistent
    {
        get => _isStatusMessagePersistent;
        private set
        {
            if (SetProperty(ref _isStatusMessagePersistent, value)) OnPropertyChanged(nameof(ShowStatusWarning));
        }
    }

    public bool IsBusy
    {
        get => _isBusy || IsSyncing;
        private set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsTaskActionBusy));
            NotifyTaskBulkStatus();
        }
    }

    public bool IsTaskActionBusy => _isBusy;

    public bool IsSyncing
    {
        get => _isSyncing;
        private set
        {
            if (SetProperty(ref _isSyncing, value))
            {
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(CanRetryInitialSync));
                NotifyCloudBacklogChanged();
            }
        }
    }

    public string DetailTitle
    {
        get => _detailTitle;
        set
        {
            if (SetProperty(ref _detailTitle, value))
            {
                MarkDetailEdited();
            }
        }
    }

    public string DetailNotes
    {
        get => _detailNotes;
        set
        {
            if (SetProperty(ref _detailNotes, value))
            {
                MarkDetailEdited();
            }
        }
    }

    public int DetailStatusIndex
    {
        get => _detailStatusIndex;
        set
        {
            if (SetProperty(ref _detailStatusIndex, value))
            {
                if (_detailUpdateDepth == 0) _detailWorkflowDraftPreservesCompletion = false;
                MarkDetailEdited();
                OnPropertyChanged(nameof(DetailWorkflowStatus));
            }
        }
    }

    /// <summary>
    /// The open task's workflow status, as the status row shows it. A completed task keeps
    /// its workflow status, so choosing one here never reopens or completes the task, and
    /// never changes its project.
    /// </summary>
    public TaskWorkflowStatus DetailWorkflowStatus
    {
        get => StatusFromIndex(DetailStatusIndex) is TaskItemStatus.Completed or TaskItemStatus.Cancelled
            ? SelectedTask?.Task.WorkflowStatus ?? TaskWorkflowStatus.Inbox
            : StatusFromIndex(DetailStatusIndex).ToWorkflowStatus();
        set
        {
            if (value == DetailWorkflowStatus) return;
            var keepCompletion = SelectedTask?.Task.IsCompleted == true &&
                (_detailWorkflowDraftPreservesCompletion || StatusFromIndex(DetailStatusIndex) == TaskItemStatus.Completed);
            DetailStatusIndex = StatusIndex(value.ToLegacyStatus(TaskCompletionState.Open));
            if (keepCompletion) _detailWorkflowDraftPreservesCompletion = true;
        }
    }

    /// <summary>"Saving…", "Saved" or "Not saved" for the open task; empty until it is edited.</summary>
    public string DetailSaveText
    {
        get => _detailSaveText;
        private set => SetProperty(ref _detailSaveText, value);
    }

    public int DetailPriorityIndex
    {
        get => _detailPriorityIndex;
        set
        {
            if (SetProperty(ref _detailPriorityIndex, value))
            {
                MarkDetailEdited();
            }
        }
    }

    public DateTimeOffset? DetailDate
    {
        get => _detailDate;
        set
        {
            if (SetProperty(ref _detailDate, value))
            {
                MarkDetailEdited();
                OnPropertyChanged(nameof(DetailCalendarDate));
                NotifySourceDateMismatchChanged();
            }
        }
    }

    public DateTimeOffset? DetailReminder
    {
        get => _detailReminder;
        set
        {
            var changed = SetProperty(ref _detailReminder, value);
            _detailReminderValidationError = null;
            var local = value is { } instant ? TimeZoneInfo.ConvertTime(instant, _reminderTimeZone).DateTime : (DateTime?)null;
            _detailReminderDate = local?.Date;
            _detailReminderTime = local?.TimeOfDay;
            if (changed) MarkDetailEdited();
            OnPropertyChanged(nameof(DetailReminderDate));
            OnPropertyChanged(nameof(DetailReminderTime));
        }
    }

    public DateTime? DetailReminderDate
    {
        get => _detailReminderDate;
        set
        {
            if (!SetProperty(ref _detailReminderDate, value?.Date)) return;
            if (value is null) DetailReminder = null;
            else UpdateReminderFromLocalTime();
        }
    }

    public TimeSpan? DetailReminderTime
    {
        get => _detailReminderTime;
        set
        {
            if (value is not null && SetProperty(ref _detailReminderTime, value)) UpdateReminderFromLocalTime();
        }
    }

    private void UpdateReminderFromLocalTime()
    {
        var date = _detailReminderDate ?? TimeZoneInfo.ConvertTime(DateTimeOffset.Now, _reminderTimeZone).Date;
        var local = DateTime.SpecifyKind(date + (_detailReminderTime ?? TimeSpan.FromHours(9)), DateTimeKind.Unspecified);
        if (_reminderTimeZone.IsInvalidTime(local))
        {
            _detailReminderValidationError = "This reminder time does not exist because clocks move forward. Choose another time.";
            MarkDetailEdited();
            return;
        }
        DetailReminder = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, _reminderTimeZone), TimeSpan.Zero);
    }

    private bool ValidateDetailReminder()
    {
        if (_detailReminderValidationError is null) return true;
        StatusMessage = _detailReminderValidationError;
        return false;
    }

    public DateTimeOffset? DetailScheduledStart => _detailScheduledStart;
    public DateTimeOffset? DetailScheduledEnd => _detailScheduledEnd;
    public bool HasDetailSchedule => _detailScheduledStart is not null;

    public DateTime? DetailScheduleDate
    {
        get => _detailScheduleDate;
        set
        {
            if (!SetProperty(ref _detailScheduleDate, value?.Date)) return;
            if (value is null) ClearDetailSchedule();
            else UpdateScheduleFromLocalInputs();
        }
    }

    public TimeSpan? DetailScheduleTime
    {
        get => _detailScheduleTime;
        set
        {
            if (value is not null && SetProperty(ref _detailScheduleTime, value))
                UpdateScheduleFromLocalInputs();
        }
    }

    public decimal? DetailScheduleDurationMinutes
    {
        get => _detailScheduleDurationMinutes;
        set
        {
            if (!SetProperty(ref _detailScheduleDurationMinutes, value)) return;
            if (_detailScheduleDate is not null || _detailScheduledStart is not null)
                UpdateScheduleFromLocalInputs();
        }
    }

    public void ClearDetailSchedule()
    {
        var hadSchedule = _detailScheduledStart is not null || _detailScheduledEnd is not null || _detailScheduleDate is not null;
        _detailScheduledStart = null;
        _detailScheduledEnd = null;
        _detailScheduleDate = null;
        _detailScheduleTime = null;
        _detailScheduleDurationMinutes = null;
        _detailScheduleValidationError = null;
        if (hadSchedule)
        {
            _hasDetailScheduleEdit = true;
            MarkDetailEdited();
        }
        NotifyDetailScheduleChanged();
    }

    private void LoadDetailSchedule(TaskItem? task)
    {
        _detailScheduledStart = task?.ScheduledStart;
        _detailScheduledEnd = task?.ScheduledEnd;
        _detailScheduleValidationError = null;
        _hasDetailScheduleEdit = false;
        if (task?.ScheduledStart is { } start)
        {
            var local = TimeZoneInfo.ConvertTime(start, _reminderTimeZone).DateTime;
            _detailScheduleDate = local.Date;
            _detailScheduleTime = local.TimeOfDay;
            var end = task.ScheduledEnd ?? start.AddHours(1);
            var duration = task.DurationMinutes ?? (int)Math.Clamp(Math.Round((end - start).TotalMinutes), 1, 525600);
            _detailScheduleDurationMinutes = Math.Clamp(duration, 1, 525600);
        }
        else
        {
            _detailScheduleDate = null;
            _detailScheduleTime = null;
            _detailScheduleDurationMinutes = null;
        }
        NotifyDetailScheduleChanged();
    }

    private void UpdateScheduleFromLocalInputs()
    {
        var date = _detailScheduleDate ?? TimeZoneInfo.ConvertTime(DateTimeOffset.Now, _reminderTimeZone).Date;
        var time = _detailScheduleTime ?? TimeSpan.FromHours(9);
        var durationMinutes = _detailScheduleDurationMinutes is > 0
            ? (int)Math.Clamp(Math.Round((double)_detailScheduleDurationMinutes.Value), 1, 525600)
            : CalendarDayViewModel.DefaultDragDurationMinutes;
        _detailScheduleDate = date;
        _detailScheduleTime = time;
        _detailScheduleDurationMinutes = durationMinutes;

        var local = DateTime.SpecifyKind(date + time, DateTimeKind.Unspecified);
        if (_reminderTimeZone.IsInvalidTime(local))
        {
            _detailScheduleValidationError = "This scheduled time does not exist because clocks move forward. Choose another time.";
            _hasDetailScheduleEdit = true;
            MarkDetailEdited();
            NotifyDetailScheduleChanged();
            return;
        }

        _detailScheduleValidationError = null;
        DateTimeOffset start;
        if (_detailScheduledStart is { } existingStart &&
            TimeZoneInfo.ConvertTime(existingStart, _reminderTimeZone).DateTime == local)
        {
            start = existingStart;
        }
        else
        {
            start = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, _reminderTimeZone), TimeSpan.Zero);
        }
        var end = start.AddMinutes(durationMinutes);
        _detailScheduledStart = start;
        _detailScheduledEnd = end;
        _hasDetailScheduleEdit = true;
        MarkDetailEdited();
        NotifyDetailScheduleChanged();
    }

    private void NotifyDetailScheduleChanged()
    {
        OnPropertyChanged(nameof(DetailScheduledStart));
        OnPropertyChanged(nameof(DetailScheduledEnd));
        OnPropertyChanged(nameof(HasDetailSchedule));
        OnPropertyChanged(nameof(DetailScheduleDate));
        OnPropertyChanged(nameof(DetailScheduleTime));
        OnPropertyChanged(nameof(DetailScheduleDurationMinutes));
    }

    private bool ValidateDetailSchedule()
    {
        if (_detailScheduleValidationError is null) return true;
        StatusMessage = _detailScheduleValidationError;
        return false;
    }

    public DateTimeOffset? DetailDeadline
    {
        get => _detailDeadline;
        set
        {
            if (SetProperty(ref _detailDeadline, value))
            {
                MarkDetailEdited();
                OnPropertyChanged(nameof(DetailCalendarDeadline));
                NotifySourceDateMismatchChanged();
            }
        }
    }

    // CalendarDatePicker uses DateTime? while the application layer deliberately
    // keeps a local offset so date-only values survive time-zone conversion.
    public DateTime? DetailCalendarDate
    {
        get => DetailDate?.LocalDateTime.Date;
        set => DetailDate = ToLocalDateTimeOffset(value);
    }

    public DateTime? DetailCalendarDeadline
    {
        get => DetailDeadline?.LocalDateTime.Date;
        set => DetailDeadline = ToLocalDateTimeOffset(value);
    }

    public string DetailLabels
    {
        get => _detailLabels;
        set
        {
            if (SetProperty(ref _detailLabels, value))
            {
                MarkDetailEdited();
            }
        }
    }

    public bool AddDetailLabels(string? labels)
    {
        var changed = false;
        foreach (var label in (labels ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (DetailLabelItems.Any(selected => string.Equals(selected, label, StringComparison.CurrentCultureIgnoreCase)))
            {
                continue;
            }

            DetailLabelItems.Add(label);
            changed = true;
        }

        if (changed)
        {
            SyncDetailLabels();
        }

        return changed;
    }

    public bool RemoveDetailLabel(string label)
    {
        var selected = DetailLabelItems.FirstOrDefault(item => string.Equals(item, label, StringComparison.CurrentCultureIgnoreCase));
        if (selected is null)
        {
            return false;
        }

        DetailLabelItems.Remove(selected);
        SyncDetailLabels();
        return true;
    }

    public ProjectOptionViewModel? DetailProject
    {
        get => _detailProject;
        set
        {
            if (SetProperty(ref _detailProject, value))
            {
                MarkDetailEdited();
            }
        }
    }

    public string NewProjectName
    {
        get => _newProjectName;
        set => SetProperty(ref _newProjectName, value);
    }

    public int SortIndex
    {
        get => _sortIndex;
        set
        {
            if (SetProperty(ref _sortIndex, value))
            {
                OnPropertyChanged(nameof(SortSummary));
            }
        }
    }

    public int SortDirectionIndex
    {
        get => _sortDirectionIndex;
        set
        {
            if (SetProperty(ref _sortDirectionIndex, value))
            {
                OnPropertyChanged(nameof(SortSummary));
            }
        }
    }

    public string SortSummary => $"Sort: {SortIndex switch
    {
        1 => "Date",
        2 => "Newest",
        3 => "Title",
        4 => "Project",
        _ => "Priority",
    }} {(SortDirectionIndex == 1 ? "Desc" : "Asc")}";

    public async Task<bool> InitializeAsync()
    {
        var timer = Stopwatch.StartNew();
        var initialized = await RunBusyAsync(async () =>
        {
            var (spaces, preferences, preferredSpaceId) = await Task.Run(async () =>
            {
                await _store.InitializeAsync();
                var spaces = await _store.GetSpacesAsync();
                var preferences = _preferencesStore.Load();
                var spaceId = preferences.SelectedSpaceId;
                if (!(spaceId is null && preferences.HasSelectedSpace) && !spaces.Any(space => space.Id == spaceId))
                {
                    var mostOpenTasks = -1;
                    spaceId = spaces.FirstOrDefault()?.Id;
                    if (spaces.Count > 1)
                    {
                        foreach (var space in spaces)
                        {
                            var openTasks = await _store.GetTasksAsync(new TaskQuery
                            {
                                SpaceId = space.Id,
                                Kind = TaskListKind.Open,
                            });
                            if (openTasks.Count <= mostOpenTasks) continue;
                            mostOpenTasks = openTasks.Count;
                            spaceId = space.Id;
                        }
                    }
                }
                return (spaces, preferences, spaceId);
            });
            _defaultSpaceId = spaces.FirstOrDefault()?.Id ?? SpaceIds.Default;
            LoadSpaceCollections(spaces);
            AutomaticSyncEnabled = preferences.AutomaticSyncEnabled;
            var initialSpace = ShownSpaceFor(preferredSpaceId);
            if (preferredSpaceId is null && initialSpace.Space is not null)
            {
                var savedSpaceId = initialSpace.SpaceId;
                await _preferencesStore.UpdateAsync(saved => saved with
                {
                    SelectedSpaceId = savedSpaceId,
                    HasSelectedSpace = true,
                });
            }
            var counts = preferences.ShowGetStarted
                ? await Task.Run(() => _store.GetTaskCountsAsync(initialSpace.SpaceId))
                : null;
            SelectedSpace = initialSpace;
            _currentSpaceId = initialSpace.SpaceId;
            OnPropertyChanged(nameof(ShownSpaceName));
            OnPropertyChanged(nameof(ShowsSpaceName));
            _showFirstRunInbox = counts?.All == 0;
            SelectedNavigation = preferences.LastView == nameof(TaskListKind.NoProject)
                ? _noProjectNavigation
                : NavigationItems.FirstOrDefault(item => item.Kind.ToString() == preferences.LastView) ?? NavigationItems[0];
            if (_showFirstRunInbox) SelectedNavigation = NavigationItems[0];
            PageTitle = SelectedNavigation.PageTitle;
            await RefreshAsyncCore();
            StatusMessage = _continuitySession?.CloudAccessInhibited == true ? Openza.Tasks.Desktop.Services.Continuity.WindowsContinuitySession.CloudAccessNotice
                : $"Local data · {_store.GetType().Name.Replace("TaskStore", string.Empty, StringComparison.Ordinal)}";
            if ((_store as SqliteTaskStore)?.StartupWarning is { } warning)
                SetPersistentStatusMessage(_continuitySession?.CloudAccessInhibited == true ? $"{StatusMessage} {warning}" : warning);
        });
        Trace.TraceInformation("Desktop workspace startup: {0} ms", timer.ElapsedMilliseconds);
        return initialized;
    }

    private bool _isFinishingStartup;
    public bool IsFinishingStartup
    {
        get => _isFinishingStartup;
        private set => SetProperty(ref _isFinishingStartup, value);
    }

    public async Task RunDeferredStartupAsync()
    {
        IsFinishingStartup = true;
        try
        {
            await _syncGate.WaitAsync();
            try
            {
                await Task.Run(EnsureDailyRestorePointAsync);
                await TryCompactPersonalCloudHistoryAsync();
            }
            catch (Exception exception)
            {
                ReportProblem(exception, "Openza couldn't finish tidying up after starting.");
            }
            finally { _syncGate.Release(); }

            await RefreshInitialSyncProgressAsync();
            await RefreshProviderRequestStatusAsync();
            await LoadConnectedTasksCoreAsync();
            await RefreshTodoistConnectionAsync();
        }
        catch (Exception exception)
        {
            ReportProblem(exception, "Openza couldn't finish starting up.");
        }
        finally { IsFinishingStartup = false; }
    }

    public Task SelectNavigationAsync(NavigationItemViewModel item)
    {
        Want(navigation: item, evenIfShown: true);
        return LoadWantedListAsync();
    }

    public void SetCalendarViewMode(CalendarViewMode mode)
    {
        CalendarDay.SetViewMode(mode);
        PageSubtitle = CalendarDay.IsTimelineView ? "Scheduled time blocks" : _calendarListSubtitle;
        OnPropertyChanged(nameof(IsCalendarDayView));
        OnPropertyChanged(nameof(IsCalendarWeekView));
        OnPropertyChanged(nameof(IsCalendarTimelineView));
        OnPropertyChanged(nameof(IsCalendarListView));
    }

    public void SetCalendarDayView(bool isDayView) =>
        SetCalendarViewMode(isDayView ? CalendarViewMode.Day : CalendarViewMode.List);

    private void OnCalendarDayViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CalendarDayViewModel.ViewMode))
        {
            if (IsCalendarView)
                PageSubtitle = CalendarDay.IsTimelineView ? "Scheduled time blocks" : _calendarListSubtitle;
            OnPropertyChanged(nameof(IsCalendarDayView));
            OnPropertyChanged(nameof(IsCalendarWeekView));
            OnPropertyChanged(nameof(IsCalendarTimelineView));
            OnPropertyChanged(nameof(IsCalendarListView));
        }
    }

    public void ToggleCalendarTodayPanel() => CalendarDay.ToggleTodayPanel();

    public void RefreshCalendarTime() => CalendarDay.SetNow(DateTimeOffset.Now);

    /// <summary>After midnight (or waking from sleep on a new day), relative dates are read again.</summary>
    public void RefreshForNewDay()
    {
        OnPropertyChanged(nameof(PageDateText));
        foreach (var entry in TaskEntries) entry.RefreshTask();
    }

    public Task SelectSpaceAsync(SpaceNavigationItemViewModel item)
    {
        Want(space: item, evenIfShown: true);
        return LoadWantedListAsync();
    }

    public Task<IReadOnlyList<GlobalSearchResult>> SearchGloballyAsync(
        string searchText,
        bool includeAllSpaces,
        bool includeCompletedTasks) =>
        _store.SearchAsync(new GlobalSearchQuery
        {
            SearchText = searchText,
            SpaceId = _currentSpaceId,
            IncludeAllSpaces = includeAllSpaces || _currentSpaceId is null,
            IncludeCompletedTasks = includeCompletedTasks,
            Limit = 25,
        });

    // Inside the gate, so that a sync cannot undo it and a failed read is reported.
    public Task OpenGlobalSearchResultAsync(GlobalSearchResult result) => RunBusyAsync(async () =>
    {
        var resultTask = result.Kind == GlobalSearchResultKind.Task
            ? await _store.GetTaskAsync(result.Id)
            : null;
        var space = SpaceItems.FirstOrDefault(item => item.SpaceId == result.SpaceId && item.Space is not null);
        var spaceId = space?.SpaceId ?? _currentSpaceId;
        var navigation = NavigationItems.First(item => item.Kind == (resultTask?.IsCompleted == true
            ? TaskListKind.Completed
            : TaskListKind.Open));
        var changesSpace = spaceId != _currentSpaceId;
        if (!await ShowListAsync(new ListTarget(spaceId, navigation, null),
                result.Kind == GlobalSearchResultKind.Task ? result.Id : null)) return;
        if (changesSpace)
            await SaveListPreferenceAsync(preferences => preferences with
            {
                SelectedSpaceId = spaceId,
                HasSelectedSpace = true,
            });

        if (result.Kind == GlobalSearchResultKind.Project &&
            ProjectItems.FirstOrDefault(item => item.Project.Id == result.Id) is { } project)
            await ShowListAsync(new ListTarget(_currentSpaceId, navigation, project));
    });

    public async Task CreateSpaceAsync(string name)
    {
        name = name.Trim();
        if (name.Length == 0)
        {
            StatusMessage = "Enter a space name.";
            return;
        }

        await RunBusyAsync(async () =>
        {
            try
            {
                await _taskService.CreateSpaceAsync(name);
            }
            catch (ArgumentException exception)
            {
                StatusMessage = exception.Message;
                return;
            }
            await ReloadSpacesAsync();
            await RefreshCloudBacklogAsync();
            StatusMessage = "Space created";
        });
    }

    public async Task ArchiveSpaceAsync(SpaceNavigationItemViewModel item)
    {
        var space = item.Space;
        if (space is null)
        {
            return;
        }
        var spaceId = space.Id;

        if (!await SaveSelectedAsync()) return;

        await RunBusyAsync(async () =>
        {
            try
            {
                await _taskService.ArchiveSpaceAsync(spaceId);
            }
            catch (ArgumentException exception)
            {
                StatusMessage = exception.Message;
                return;
            }
            var activeSpaces = await _store.GetSpacesAsync();
            var wasCurrent = _currentSpaceId == spaceId;
            var nextSpaceId = wasCurrent ? activeSpaces.First(space => space.Id != spaceId).Id : _currentSpaceId;
            if (wasCurrent) SelectedTask = null;
            await ReloadSpacesAsync(nextSpaceId);
            StatusMessage = "Space archived";
            // Down to one space, "All spaces" gives way to that space, as the picker is hidden.
            var shownSpaceId = ShownSpaceFor(nextSpaceId).SpaceId;
            if (wasCurrent || shownSpaceId != _currentSpaceId)
                await ShowListAsync(new ListTarget(shownSpaceId, SelectedNavigation ?? OpenNavigation, null));
            else
                await RefreshAsyncCore(SelectedTask?.Task.Id);
            // After the rows, so counting what waits to upload does not hold them back.
            await RefreshCloudBacklogAsync();
        });
    }

    public async Task RenameSpaceAsync(SpaceNavigationItemViewModel item, string name)
    {
        if (item.Space is null || string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        await RunBusyAsync(async () =>
        {
            await _taskService.RenameSpaceAsync(item.Space.Id, name);
            await ReloadSpacesAsync();
            await RefreshCloudBacklogAsync();
            StatusMessage = "Space renamed";
        });
    }

    public Task SelectProjectPaneRowAsync(ProjectPaneRow item)
    {
        Want(item);
        return LoadWantedListAsync();
    }

    public Task SelectProjectAsync(ProjectNavigationItemViewModel? item)
    {
        Want(navigation: OpenNavigation, project: item, evenIfShown: true);
        return LoadWantedListAsync();
    }

    public async Task ApplySearchAsync()
    {
        if (await SaveSelectedAsync()) await RefreshAsync();
    }

    public async Task ApplyListOptionsAsync()
    {
        if (!await SaveSelectedAsync()) return;
        await SaveTaskViewPreferencesAsync();
        await RefreshAsync();
    }

    public void ToggleTaskGroup(string groupKey)
    {
        if (string.IsNullOrWhiteSpace(groupKey))
        {
            return;
        }

        if (!_collapsedTaskGroups.Add(groupKey))
        {
            _collapsedTaskGroups.Remove(groupKey);
        }

        BuildTaskEntries(_projects);
    }

    public async Task ApplyProjectFilterAsync()
    {
        var wasProjectSelected = SelectedProject is not null;
        RebuildProjectItems();
        if (wasProjectSelected && SelectedProject is null)
            await RunBusyAsync(() => RefreshAsyncCore(SelectedTask?.Task.Id, preserveEditor: true));
    }

    public async Task ImportMarkdownAsync(string path)
    {
        await RunBusyAsync(async () =>
        {
            var markdown = await File.ReadAllTextAsync(path);
            var parsedTasks = MarkdownTaskParser.Parse(markdown);
            if (parsedTasks.Count == 0)
            {
                StatusMessage = "No Markdown checkbox tasks were found.";
                return;
            }

            if (_backupService.Value is { } backupService)
            {
                await backupService.CreateBackupAsync(BackupReasons.PreImport);
            }

            await MarkdownTaskImporter.ImportAsync(_store, parsedTasks, _currentSpaceId ?? _defaultSpaceId, _personalCloudSetup?.CurrentConnection);

            StatusMessage = $"Imported {parsedTasks.Count} task{(parsedTasks.Count == 1 ? string.Empty : "s")}";
            await RefreshAsyncCore();
        });
    }

    public async Task ExportMarkdownAsync(string path)
    {
        await RunBusyAsync(async () =>
        {
            var tasks = await _store.GetTasksAsync(TaskQuery.ForMarkdownExport(_currentSpaceId));
            var projects = await _store.GetProjectsAsync(_currentSpaceId, includeArchived: true);
            var labels = await GetVisibleLabelsAsync(_currentSpaceId ?? _defaultSpaceId);
            await File.WriteAllTextAsync(path, MarkdownExporter.Export(tasks, projects, labels));
            StatusMessage = $"Exported {tasks.Count} tasks";
        });
    }

    public async Task CreateRestorePointAsync()
    {
        if (_backupService.Value is not { } backupService)
        {
            StatusMessage = "Restore points are unavailable for this data store.";
            return;
        }

        await RunBusyAsync(async () =>
        {
            var path = await backupService.CreateBackupAsync();
            StatusMessage = $"Restore point created · {Path.GetFileName(path)}";
            LoadRestorePointsCore();
        });
    }

    public void LoadRestorePoints()
    {
        LoadRestorePointsCore();
    }

    public Task DeleteSelectedRestorePointAsync() => SelectedRestorePoint is { } selected
        ? DeleteRestorePointAsync(selected.Backup) : Task.CompletedTask;

    public async Task DeleteRestorePointAsync(BackupInfo point)
    {
        if (_backupService.Value is not { } backupService)
        {
            return;
        }

        await RunBusyAsync(async () =>
        {
            await backupService.DeleteBackupAsync(point.Path);
            StatusMessage = "Restore point deleted";
            LoadRestorePointsCore();
        });
    }

    public async Task ExportDatabaseAsync(string path)
    {
        if (_backupService.Value is not { } backupService)
        {
            StatusMessage = "Database export is unavailable for this data store.";
            return;
        }

        await RunBusyAsync(async () =>
        {
            await backupService.ExportDatabaseAsync(path);
            StatusMessage = "Backup file exported";
        });
    }

    public async Task<bool> RestoreDatabaseAsync(string path, IProgress<RestoreStage>? progress = null)
    {
        if (IsSyncing) { ReportError("Wait for sync to finish before restoring a database."); return false; }
        if (_backupService.Value is not { } backupService)
        {
            StatusMessage = "Database restore is unavailable for this data store.";
            return false;
        }

        return await RunBusyAsync(async () =>
        {
            LastRestore = null;
            LastRestore = await Task.Run(() => backupService.RestoreBackupAsync(path, progress: progress));
            await _store.InitializeAsync();
            var spaces = await _store.GetSpacesAsync();
            _defaultSpaceId = spaces.FirstOrDefault()?.Id ?? SpaceIds.Default;
            LoadSpaceCollections(spaces);
            var preferredSpaceId = _preferencesStore.Load().SelectedSpaceId;
            var restoredSpace = SpaceItems.FirstOrDefault(item =>
                    item.Space is not null && item.SpaceId == preferredSpaceId)
                ?? SpaceItems.FirstOrDefault(item => item.Space is not null)
                ?? SpaceItems[0];
            if (_asked is { SpaceId: { } wantedId } && SpaceItems.All(item => item.SpaceId != wantedId)) CancelAskedList();
            LeaveMissingSpace(restoredSpace.SpaceId);
            SelectedProject = null;
            SelectedTask = null;
            StatusMessage = (LastRestore.SafetyPointCreated ? "Database restored; a safety restore point was created" : "Database restored")
                + (LastRestore.Notice is { } notice ? $". {notice}" : "");
            // The notice says what to reconnect, so it stays until the user closes it.
            IsStatusMessagePersistent = LastRestore.Notice is not null;
            await ShowListAsync(new ListTarget(restoredSpace.SpaceId, NavigationItems[0], null));
            LoadRestorePointsCore();
        });
    }

    public async Task LoadConnectedTasksAsync()
    {
        await RunBusyAsync(async () =>
        {
            await LoadConnectedTasksCoreAsync();
            StatusMessage = WaitingConnectedTaskCount == 1
                ? "1 connected task waiting"
                : $"{WaitingConnectedTaskCount} connected tasks waiting";
        });
    }

    public async Task RefreshTodoistConnectionAsync()
    {
        try
        {
            var token = await Task.Run(() => _credentials.GetAsync(TodoistTokenKey));
            IsTodoistConnected = !string.IsNullOrWhiteSpace(token);
            _todoistConnectionLoaded = true;
            TodoistConnectionText = IsTodoistConnected
                ? "Connected."
                : "Not connected.";
        }
        catch (Exception exception)
        {
            IsTodoistConnected = false;
            TodoistConnectionText = PlainError.From(exception, "Couldn't check the Todoist connection.").Text;
        }
    }

    public async Task RefreshTodoistRoutingRulesAsync() =>
        await RunBusyAsync(LoadTodoistRoutingRulesCoreAsync);

    public async Task SaveTodoistRoutingRuleAsync(TodoistRoutingRuleDraft draft)
    {
        var normalizedLabel = TodoistRoutingRuleCodec.NormalizeLabel(draft.Label);
        if (!draft.MatchNoLabels && string.IsNullOrWhiteSpace(normalizedLabel))
        {
            StatusMessage = "Choose the Todoist label this rule should match.";
            return;
        }

        await RunBusyAsync(async () =>
        {
            var spaces = await _store.GetSpacesAsync();
            if (spaces.All(space => !string.Equals(space.Id, draft.SpaceId, StringComparison.Ordinal)))
            {
                StatusMessage = "Choose where matching Todoist tasks should go.";
                return;
            }

            var routes = await _store.GetSyncRoutesAsync();
            var existingRoute = routes.FirstOrDefault(route =>
                string.Equals(route.Id, TodoistRoutingRuleCodec.RouteId, StringComparison.Ordinal));
            var settings = TodoistRoutingRuleCodec.Read(existingRoute?.SettingsJson);
            var postImport = string.IsNullOrWhiteSpace(draft.MoveToProjectId)
                ? null
                : new TodoistRoutingPostImport(draft.MoveToProjectId);
            var labelRoutes = settings.LabelRoutes;
            var unlabeledRoute = settings.UnlabeledRoute;

            if (draft.MatchNoLabels)
            {
                labelRoutes = labelRoutes
                    .Where(rule => !string.Equals(rule.Id, draft.Id, StringComparison.Ordinal))
                    .ToList();
                unlabeledRoute = new TodoistRoutingRule(
                    TodoistRoutingRuleCodec.UnlabeledRuleId,
                    string.Empty,
                    draft.SpaceId,
                    postImport);
            }
            else
            {
                var id = string.IsNullOrWhiteSpace(draft.Id)
                    ? $"todoist_rule_{Guid.NewGuid():N}"
                    : draft.Id;
                if (string.Equals(id, TodoistRoutingRuleCodec.UnlabeledRuleId, StringComparison.Ordinal))
                {
                    id = $"todoist_rule_{Guid.NewGuid():N}";
                    unlabeledRoute = null;
                }

                var nextRule = new TodoistRoutingRule(id, normalizedLabel, draft.SpaceId, postImport);
                labelRoutes = labelRoutes
                    .Where(rule => !string.Equals(rule.Id, id, StringComparison.Ordinal) &&
                        !string.Equals(rule.Label, normalizedLabel, StringComparison.OrdinalIgnoreCase))
                    .Append(nextRule)
                    .OrderBy(rule => rule.Label, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
            }

            var nextSettings = new TodoistRoutingRuleSettings(labelRoutes, unlabeledRoute);
            var now = DateTimeOffset.UtcNow;
            await _store.UpsertSyncRouteAsync(new SyncRouteInfo
            {
                Id = TodoistRoutingRuleCodec.RouteId,
                Name = "Todoist label rules",
                SourceConnectionId = "todoist_default",
                Mode = "one_way",
                Visibility = "optional",
                IsEnabled = nextSettings.LabelRoutes.Count > 0 || nextSettings.UnlabeledRoute is not null,
                SettingsJson = TodoistRoutingRuleCodec.Write(nextSettings),
                CreatedAt = existingRoute?.CreatedAt ?? now,
                UpdatedAt = now,
            });
            await LoadTodoistRoutingRulesCoreAsync();
            StatusMessage = draft.MatchNoLabels
                ? "Todoist rule saved · tasks with no labels will use the selected Space"
                : $"Todoist rule saved · @{normalizedLabel} will use the selected Space";
        });
    }

    public async Task DeleteTodoistRoutingRuleAsync(string id)
    {
        await RunBusyAsync(async () =>
        {
            var routes = await _store.GetSyncRoutesAsync();
            var existingRoute = routes.FirstOrDefault(route =>
                string.Equals(route.Id, TodoistRoutingRuleCodec.RouteId, StringComparison.Ordinal));
            var settings = TodoistRoutingRuleCodec.Read(existingRoute?.SettingsJson);
            var labelRoutes = settings.LabelRoutes
                .Where(rule => !string.Equals(rule.Id, id, StringComparison.Ordinal))
                .ToList();
            var unlabeledRoute = string.Equals(settings.UnlabeledRoute?.Id, id, StringComparison.Ordinal)
                ? null
                : settings.UnlabeledRoute;
            var nextSettings = new TodoistRoutingRuleSettings(labelRoutes, unlabeledRoute);
            var now = DateTimeOffset.UtcNow;
            await _store.UpsertSyncRouteAsync(new SyncRouteInfo
            {
                Id = TodoistRoutingRuleCodec.RouteId,
                Name = "Todoist label rules",
                SourceConnectionId = "todoist_default",
                Mode = "one_way",
                Visibility = "optional",
                IsEnabled = nextSettings.LabelRoutes.Count > 0 || nextSettings.UnlabeledRoute is not null,
                SettingsJson = TodoistRoutingRuleCodec.Write(nextSettings),
                CreatedAt = existingRoute?.CreatedAt ?? now,
                UpdatedAt = now,
            });
            await LoadTodoistRoutingRulesCoreAsync();
            StatusMessage = "Todoist rule deleted";
        });
    }

    private async Task LoadTodoistRoutingRulesCoreAsync()
    {
        var (routes, spaces, providerProjects, providerLabels) = await Task.Run(async () =>
            (await _store.GetSyncRoutesAsync(), await _store.GetSpacesAsync(),
                await _store.GetProviderProjectsAsync(IntegrationIds.Todoist),
                await _store.GetProviderLabelsAsync(IntegrationIds.Todoist)));
        var route = routes.FirstOrDefault(item =>
            string.Equals(item.Id, TodoistRoutingRuleCodec.RouteId, StringComparison.Ordinal));
        var settings = TodoistRoutingRuleCodec.Read(route?.SettingsJson);
        _todoistRulesLoaded = true;

        ReplaceItems(
            TodoistRoutingLabelChoices,
            providerLabels
                .OrderBy(label => label.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(label => new TodoistRoutingChoiceViewModel(label.Name, $"@{label.Name}")));
        ReplaceItems(
            TodoistRoutingSpaceChoices,
            spaces
                .OrderBy(space => space.SortOrder)
                .ThenBy(space => space.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(space => new TodoistRoutingChoiceViewModel(space.Id, space.Name)));
        ReplaceItems(
            TodoistRoutingProjectChoices,
            providerProjects
                .Where(project => !string.IsNullOrWhiteSpace(project.ExternalId))
                .OrderBy(project => project.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(project => new TodoistRoutingChoiceViewModel(project.ExternalId!, project.Name)));

        var spaceNames = TodoistRoutingSpaceChoices.ToDictionary(item => item.Id, item => item.Name, StringComparer.Ordinal);
        var projectNames = TodoistRoutingProjectChoices.ToDictionary(item => item.Id, item => item.Name, StringComparer.Ordinal);
        var items = settings.LabelRoutes
            .Select(rule => BuildTodoistRoutingRuleViewModel(rule, false, spaceNames, projectNames))
            .ToList();
        if (settings.UnlabeledRoute is { } unlabeledRoute)
        {
            items.Insert(0, BuildTodoistRoutingRuleViewModel(unlabeledRoute, true, spaceNames, projectNames));
        }

        ReplaceItems(TodoistRoutingRules, items);
        OnPropertyChanged(nameof(HasNoTodoistRoutingRules));
    }

    private static TodoistRoutingRuleViewModel BuildTodoistRoutingRuleViewModel(
        TodoistRoutingRule rule,
        bool matchNoLabels,
        IReadOnlyDictionary<string, string> spaceNames,
        IReadOnlyDictionary<string, string> projectNames) => new()
    {
        Id = rule.Id,
        Label = rule.Label,
        SpaceId = rule.SpaceId,
        SpaceName = spaceNames.GetValueOrDefault(rule.SpaceId, "Unknown Space"),
        MoveToProjectId = rule.PostImport?.MoveToProjectId,
        MoveToProjectName = rule.PostImport?.MoveToProjectId is { } projectId
            ? projectNames.GetValueOrDefault(projectId, "Todoist project")
            : null,
        MatchNoLabels = matchNoLabels,
    };

    private static void ReplaceItems<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    public async Task RefreshGitHubConnectionAsync()
    {
        try
        {
            var token = await _credentials.GetAsync(GitHubIssueService.TokenKey);
            var connections = await _store.GetProviderConnectionsAsync();
            var connection = connections.FirstOrDefault(item => item.IntegrationId == IntegrationIds.GitHub);
            var settings = GitHubIssueService.ReadSettings(connection?.SettingsJson);
            GitHubDefaultRepository = settings.DefaultRepositoryFullName;
            _isGitHubConnected = !string.IsNullOrWhiteSpace(token);
            _gitHubConnectionLoaded = true;
            GitHubConnectionText = string.IsNullOrWhiteSpace(token)
                ? "Not connected. Existing issue links remain available."
                : string.IsNullOrWhiteSpace(settings.Username)
                    ? "Connected."
                    : $"Connected as {settings.Username}.";
        }
        catch (Exception exception)
        {
            GitHubConnectionText = PlainError.From(exception, "Couldn't check the GitHub connection.").Text;
        }
    }

    public async Task ConnectGitHubAsync()
    {
        if (!AllowSessionCloudAccess()) return;
        var token = GitHubToken.Trim();
        if (token.Length == 0)
        {
            ReportError("Paste a GitHub token first.");
            return;
        }

        await RunBusyAsync(() => SaveGitHubTokenAsync(token, CancellationToken.None));
    }

    private async Task SaveGitHubTokenAsync(string token, CancellationToken cancellationToken)
    {
        _continuitySession?.EnsureCloudAccess();
        var validation = await _gitHubIssueService.ValidateTokenAsync(token, cancellationToken);
        if (!validation.Success) throw new InvalidOperationException(validation.Error ?? "GitHub rejected the token.");
        await _credentials.SaveAsync(GitHubIssueService.TokenKey, token);
        var settings = new GitHubConnectionSettings
        {
            Username = validation.Username ?? string.Empty, DefaultRepositoryFullName = GitHubDefaultRepository.Trim(),
            ConnectedAt = DateTimeOffset.UtcNow, LastStatus = "Connected",
        };
        await _store.UpsertProviderConnectionAsync(new ProviderConnectionInfo
        {
            Id = GitHubIssueService.DefaultConnectionId, IntegrationId = IntegrationIds.GitHub, DisplayName = "GitHub",
            AccountKey = validation.Username, Status = "connected", SettingsJson = GitHubIssueService.WriteSettings(settings),
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await _store.SetIntegrationConfiguredAsync(IntegrationIds.GitHub, true);
        GitHubToken = string.Empty;
        _isGitHubConnected = true;
        GitHubConnectionText = string.IsNullOrWhiteSpace(validation.Username) ? "GitHub connected." : $"Connected as {validation.Username}.";
        StatusMessage = "GitHub connected";
    }

    public async Task DisconnectGitHubAsync()
    {
        if (!AllowSessionCloudAccess()) return;
        await RunBusyAsync(async () =>
        {
            await _credentials.RemoveAsync(GitHubIssueService.TokenKey);
            await _store.UpsertProviderConnectionAsync(new ProviderConnectionInfo
            {
                Id = GitHubIssueService.DefaultConnectionId,
                IntegrationId = IntegrationIds.GitHub,
                DisplayName = "GitHub",
                Status = "disconnected",
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await _store.SetIntegrationConfiguredAsync(IntegrationIds.GitHub, false);
            _isGitHubConnected = false;
            GitHubConnectionText = "Not connected.";
            StatusMessage = "GitHub disconnected; existing issue links remain";
        });
    }

    public async Task<bool> SaveGitHubDefaultRepositoryAsync()
    {
        var value = GitHubDefaultRepository.Trim();
        if (!TryParseRepository(value, out _, out _))
        {
            ReportError("Use the GitHub repository format owner/name.");
            return false;
        }

        return await RunBusyAsync(async () =>
        {
            var connections = await _store.GetProviderConnectionsAsync();
            var connection = connections.FirstOrDefault(item => item.IntegrationId == IntegrationIds.GitHub);
            var settings = GitHubIssueService.ReadSettings(connection?.SettingsJson) with
            {
                DefaultRepositoryFullName = value,
            };
            await _store.UpsertProviderConnectionAsync((connection ?? new ProviderConnectionInfo
            {
                Id = GitHubIssueService.DefaultConnectionId,
                IntegrationId = IntegrationIds.GitHub,
                DisplayName = "GitHub",
            }) with
            {
                SettingsJson = GitHubIssueService.WriteSettings(settings),
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            StatusMessage = "Default GitHub repository saved";
        });
    }

    public async Task ConnectTodoistAsync()
    {
        if (!AllowSessionCloudAccess()) return;
        if (IsSyncing) { StatusMessage = "Wait for the current sync before changing the Todoist connection."; return; }
        var token = TodoistToken.Trim();
        if (token.Length == 0)
        {
            ReportError("Paste a Todoist API token first.");
            return;
        }

        await RunBusyAsync(async () =>
        {
            try
            {
                await new TodoistProvider(_httpClient, token).ValidateAccessAsync();
            }
            catch (HttpRequestException exception)
            {
                StatusMessage = exception.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                    ? "Todoist rejected that token. Check it and try again."
                    : "Couldn't check that token with Todoist. Check your internet connection and try again.";
                return;
            }

            await _credentials.SaveAsync(TodoistTokenKey, token);
            await _store.SetIntegrationConfiguredAsync(IntegrationIds.Todoist, true);
            await _store.SetIntegrationActiveAsync(IntegrationIds.Todoist, true);
            TodoistToken = string.Empty;
            IsTodoistConnected = true;
            TodoistConnectionText = "Connected.";
            StatusMessage = "Todoist connected";
        });
    }

    public async Task DisconnectTodoistAsync()
    {
        if (!AllowSessionCloudAccess()) return;
        if (IsSyncing) { StatusMessage = "Wait for Todoist sync to finish before disconnecting."; return; }
        await RunBusyAsync(async () =>
        {
            await _credentials.RemoveAsync(TodoistTokenKey);
            await _store.SetIntegrationConfiguredAsync(IntegrationIds.Todoist, false);
            await _store.SetIntegrationActiveAsync(IntegrationIds.Todoist, false);
            IsTodoistConnected = false;
            TodoistConnectionText = "Not connected.";
            StatusMessage = "Todoist disconnected; imported tasks remain local";
            ClearProviderProblem(IntegrationIds.Todoist);
        });
    }

    public async Task RunTodoistSyncAsync()
    {
        await RunTodoistSyncAsync(showMissingConnection: true);
    }

    public async Task RunAutomaticTodoistSyncAsync()
    {
        if (!AutomaticSyncEnabled)
        {
            return;
        }

        await RunTodoistSyncAsync(showMissingConnection: false);
    }

    public void SetAutomaticSyncEnabled(bool enabled) => AutomaticSyncEnabled = enabled;

    private sealed class SyncProgressReporter(MainWindowViewModel owner) : IProgress<PersonalCloudInitialSyncProgress>
    {
        public void Report(PersonalCloudInitialSyncProgress value) => owner.ApplyInitialSyncProgress(value);
    }

    private async Task RunTodoistSyncAsync(bool showMissingConnection)
    {
        if (_continuitySession is not null)
        {
            try { _continuitySession.EnsureCloudAccess(); }
            catch (InvalidOperationException exception) { ReportError(exception.Message); return; }
        }
        // After a refusal while the app was running, pressing Sync tries again. A sign-in that could not be read at
        // startup stays paused until the next start or a new pairing.
        if (_preferencesStore.Load().WindowsCloudRecoveryRequired && !(showMissingConnection && _signInRefused))
        {
            // Say so when the person asked to sync; the timer must not bring the note back every few minutes.
            if (showMissingConnection) ReportError(Openza.Tasks.Desktop.Services.Continuity.WindowsContinuityCoordinator.CloudRecoveryNotice);
            return;
        }
        // Network work has its own gate and cannot queue navigation behind a provider.
        if (!await _syncGate.WaitAsync(0)) return;
        var previousLastSyncResult = LastSyncResult;
        IsSyncing = true;
        try
        {
            if (!await SaveSelectedAsync()) return;
            // Every sync that runs counts, the Sync button's too, so its unsent changes don't start another one.
            EditSync.SyncStarting(await GetNewestPendingPersonalCloudChangeAsync(), DateTimeOffset.UtcNow);
            var previousPhases = SyncPhases.ToArray();
            SyncPhases.Clear();
            var result = await _connectedSync.RunAsync(new SyncProgressReporter(this), tasksApplied: RefreshExternalTaskChangesAsync,
                phaseChanged: ApplySyncPhase);
            if (result.Providers.FirstOrDefault(summary => summary.Provider == IntegrationIds.MicrosoftToDo) is { Success: true } microsoft)
                _currentMicrosoftToDoLists = microsoft.MicrosoftToDoListIds.ToHashSet(StringComparer.Ordinal);
            await RefreshFailedProviderWritesAsync();
            var summaries = result.Providers;
            var personalCloud = result.PersonalCloud;
            var bridgeResult = result.ProviderBridge;
            var personalCloudError = result.PersonalCloudError;
            var syncBusy = summaries.Any(summary => summary.ErrorCode == "sync_busy") ||
                result.PersonalCloudErrorCode == "sync_busy" || personalCloud?.BlockedCode == "sync_busy";
            summaries = summaries.Where(summary => summary.ErrorCode != "sync_busy").ToArray();
            if (result.PersonalCloudErrorCode == "sync_busy") personalCloudError = null;
            if (personalCloud?.BlockedCode == "sync_busy") personalCloud = null;
            if (syncBusy && summaries.Count == 0 && personalCloud is null && personalCloudError is null && bridgeResult is null)
            {
                LastSyncResult = previousLastSyncResult;
                SyncPhases.Clear();
                foreach (var phase in previousPhases) SyncPhases.Add(phase);
                SyncNotice = showMissingConnection ? ManualSyncBusyStatusMessage : string.Empty;
                return;
            }
            if (result.CloudAttempted)
            {
                await RefreshPersonalCloudSyncResultAsync(personalCloud);
                if (personalCloudError is not null)
                {
                    await MarkWindowsCloudRecoveryAsync(result.PersonalCloudErrorCode);
                }
                else
                {
                    try { await RefreshProviderRequestStatusAsync(); }
                    catch (Exception exception)
                    {
                        await RefreshInitialSyncProgressAsync();
                        await MarkWindowsCloudRecoveryAsync((exception as PersonalCloudK0ContractException)?.Code);
                        personalCloudError = exception.Message;
                    }
                }
            }
            if (_signInRefused && result.CloudAttempted && personalCloud is not null && personalCloudError is null)
            {
                await _preferencesStore.UpdateAsync(value => value with { WindowsCloudRecoveryRequired = false });
                _signInRefused = false;
            }
            if (summaries.Count == 0 && personalCloud is null && personalCloudError is null)
            {
                LastSyncResult = "No connected sync provider.";
                SyncNotice = result.Phases.Any(phase => phase.Outcome == ConnectedSyncPhaseOutcome.TimedOut)
                    ? "Sync timed out" : showMissingConnection ? "Connect an app in Settings before syncing." : string.Empty;
                if (SyncNotice == "Sync timed out") PublishSyncErrors(result);
                return;
            }
            await RunBusyAsync(async () =>
            {
                await ReloadSpacesAsync();
                await LoadConnectedTasksCoreAsync();
                await RefreshAsyncCore(SelectedTask?.Task.Id, preserveEditor: true);
                await LoadTodoistRoutingRulesCoreAsync();
                await RefreshMissingProviderTasksAsync();
                await RefreshSyncChangeNoticesAsync();
            });
            var resultMessages = summaries.Select(summary => summary.Success
                ? $"{IntegrationIds.DisplayName(summary.Provider)} synced · {summary.TasksAdded} new, {summary.TasksUpdated} checked, {summary.CompletionsSynced} completions, {summary.DateUpdatesSynced} date changes, {summary.TitleUpdatesSynced} title changes" + MissingTasksText(summary)
                : $"{IntegrationIds.DisplayName(summary.Provider)} didn't finish syncing.").ToList();
            if (personalCloud is not null)
                resultMessages.Add(CloudSyncSummary(personalCloud, $"Personal Cloud synced · {personalCloud.PushedMutations} uploaded, {personalCloud.PulledChanges} downloaded"));
            if (personalCloudError is not null)
                resultMessages.Add(_cloudDispatchStatus is { IsPaused: true } pause ? DescribePause(pause) : "Personal Cloud didn't finish syncing.");
            if (bridgeResult is not null) resultMessages.Add(bridgeResult.Summary);
            if (SyncChangeNotices.Count > 0)
                resultMessages.Add(SyncChangeNotices.Count == 1 ? "1 label change is waiting for your review on the Sync page"
                    : $"{SyncChangeNotices.Count} label changes are waiting for your review on the Sync page");
            LastSyncResult = $"{DateTimeOffset.Now:g} · " + string.Join("; ", resultMessages);
            var timedOut = result.Phases.Any(phase => phase.Outcome == ConnectedSyncPhaseOutcome.TimedOut);
            var failed = result.Phases.Any(phase => phase.Outcome == ConnectedSyncPhaseOutcome.Failed) || personalCloudError is not null;
            await RefreshCloudBacklogAsync();
            var decisions = IsPersonalCloudConnected ? PersonalCloudTaskConflicts.Count : 0;
            var outcome = timedOut ? "Sync timed out" : failed ? "Sync finished with errors" : CloudChangesWaiting > 0 || decisions > 0 ? "Sync finished" : "Sync complete";
            if (CloudChangesWaiting > 0) outcome += $" · {ChangeCount(CloudChangesWaiting)} still waiting to upload";
            if (decisions > 0) outcome += decisions == 1 ? " · 1 task needs a decision" : $" · {decisions:N0} tasks need a decision";
            SyncNotice = outcome;
            PublishSyncErrors(result, personalCloudError, clearPrevious: !syncBusy && !timedOut && !failed);
        }
        catch (Exception exception)
        {
            var error = PlainError.From(exception, "Sync didn't finish.");
            LastSyncResult = error.Text;
            SyncNotice = "Sync failed";
            SetSyncRunProblems([new SyncProblem("Sync didn't finish.", "Your changes are kept and go with the next sync.", false) { Technical = exception.Message }]);
        }
        finally { IsSyncing = false; OnPropertyChanged(nameof(CanRetryInitialSync)); _syncGate.Release(); }
    }

    private static string MissingTasksText(SyncSummary summary) => summary.MissingTasks == 0 ? string.Empty
        : $" · {summary.MissingTasks} {(summary.MissingTasks == 1 ? "task is" : "tasks are")} no longer in {IntegrationIds.DisplayName(summary.Provider)}. Review on the Sync page";

    private bool _signInRefused;

    private async Task MarkWindowsCloudRecoveryAsync(string? errorCode)
    {
        if (_continuitySession is not null && errorCode == "unauthorized")
        {
            // Pause, but keep the person's choice: clearing the pause must bring automatic sync back.
            await _preferencesStore.UpdateAsync(value => value with { WindowsCloudRecoveryRequired = true });
            _signInRefused = true;
        }
    }

    public void FilterConnectedTasks(string searchText)
    {
        _connectedSearchText = searchText.Trim();
        var showSkipped = ShowSkippedConnectedTasks || WaitingConnectedTaskCount == 0;
        var source = ConnectedSourceFilterIndex > 0 && ConnectedSourceFilterIndex < ConnectedSourceOptions.Count
            ? ConnectedSourceOptions[ConnectedSourceFilterIndex]
            : null;
        var project = ConnectedProjectFilterIndex > 0 && ConnectedProjectFilterIndex < ConnectedProjectOptions.Count
            ? ConnectedProjectOptions[ConnectedProjectFilterIndex]
            : null;
        FilteredConnectedTasks.Clear();
        foreach (var item in _allConnectedTasks.Where(item =>
                     (showSkipped || !item.Source.IsSkipped) &&
                     (source is null || string.Equals(item.Source.SourceName, source, StringComparison.CurrentCultureIgnoreCase)) &&
                     (project is null || string.Equals(item.Source.SourceProjectName, project, StringComparison.CurrentCultureIgnoreCase)) &&
                     (_connectedSearchText.Length == 0 ||
                      item.Title.Contains(_connectedSearchText, StringComparison.CurrentCultureIgnoreCase) ||
                      item.SourceText.Contains(_connectedSearchText, StringComparison.CurrentCultureIgnoreCase))))
        {
            FilteredConnectedTasks.Add(item);
        }
        OnPropertyChanged(nameof(HasNoConnectedTasks));
    }

    public void ApplyConnectedFilters() => FilterConnectedTasks(_connectedSearchText);

    public IReadOnlyList<ProjectOptionViewModel> GetProjectOptionsForSpace(string spaceId) =>
        ProjectOptions
            .Where(option => option.Project is null || string.Equals(option.Project.SpaceId, spaceId, StringComparison.Ordinal))
            .ToArray();

    public async Task AdoptConnectedTaskAsync(ConnectedTaskViewModel item)
    {
        // The space on screen when Add was pressed, not one that loads while this waits its turn.
        var spaceId = _currentSpaceId;
        var defaultSpaceId = _defaultSpaceId;
        await RunBusyAsync(async () =>
        {
            var targetSpaceId = spaceId ?? item.Source.SuggestedSpaceId ?? defaultSpaceId;
            var destination = await GetMicrosoftToDoDestinationAsync(item.Source);
            var task = destination is null
                ? await _store.AdoptProviderSourceItemAsync(item.Source.Id, targetSpaceId)
                : (await _store.AdoptProviderSourceItemsAsync([new ProviderSourceAdoptionRequest(item.Source.Id, targetSpaceId, destination)]))[0];
            if (task is null)
            {
                StatusMessage = (await _store.GetProviderSourceItemIdsAlreadyInPersonalCloudAsync()).Contains(item.Source.Id)
                    ? "That task is already here from Personal Cloud, so it was not added again."
                    : destination is null ? "That connected task is no longer available."
                    : "Could not add to the linked project. Check the task and destination in Microsoft To Do settings.";
            }
            else
            {
                var filing = await TryApplyTodoistPostImportFilingAsync(item.Source);
                if (filing.Error.Length > 0)
                {
                    SetPersistentStatusMessage($"Task added to Openza, but Todoist filing failed: {filing.Error}");
                }
                else
                {
                    StatusMessage = filing.Applied
                        ? "Task added to Openza and filed in Todoist"
                        : "Task added to Openza";
                }
            }
            await LoadConnectedTasksCoreAsync();
            await RefreshAsyncCore(task?.Id);
        });
    }

    public void DismissStatusMessage()
    {
        IsStatusMessagePersistent = false;
        StatusMessage = string.Empty;
    }

    private async Task<TodoistFilingResult> TryApplyTodoistPostImportFilingAsync(
        ProviderSourceItem source,
        IReadOnlyList<SyncRouteInfo>? routes = null,
        Lazy<Task<string?>>? credential = null,
        TodoistFilingThrottle? throttle = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(source.IntegrationId, IntegrationIds.Todoist, StringComparison.Ordinal))
        {
            return TodoistFilingResult.NotApplicable;
        }

        routes ??= await _store.GetSyncRoutesAsync(cancellationToken);
        var routingPolicy = ProviderSourceRoutingPolicy.FromRoutes(
            routes,
            source.ProviderConnectionId,
            source.IntegrationId);
        var action = routingPolicy.Match(source).PostImportAction;
        if (action is null || string.IsNullOrWhiteSpace(action.MoveToProjectId))
        {
            return TodoistFilingResult.NotApplicable;
        }

        try
        {
            var token = await (credential?.Value ?? _credentials.GetAsync(TodoistTokenKey, cancellationToken));
            if (string.IsNullOrWhiteSpace(token))
            {
                return new TodoistFilingResult(false, "Reconnect Todoist in Settings and try again.");
            }

            var provider = _todoistMoveProviderFactory(token, source.ProviderConnectionId);
            if (throttle is null)
            {
                await provider.MoveTaskAsync(source.ProviderTaskId, action.MoveToProjectId, cancellationToken);
            }
            else
            {
                await throttle.MoveAsync(provider, source.ProviderTaskId, action.MoveToProjectId, cancellationToken);
            }
            return new TodoistFilingResult(true, string.Empty);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new TodoistFilingResult(false, exception.Message);
        }
    }

    private sealed record TodoistFilingResult(bool Applied, string Error)
    {
        public static TodoistFilingResult NotApplicable { get; } = new(false, string.Empty);
    }

    public async Task SkipConnectedTaskAsync(ConnectedTaskViewModel item)
    {
        await RunBusyAsync(async () =>
        {
            await _store.SkipProviderSourceItemAsync(item.Source.Id);
            StatusMessage = "Connected task skipped";
            await LoadConnectedTasksCoreAsync();
        });
    }

    public async Task UnskipConnectedTaskAsync(ConnectedTaskViewModel item)
    {
        await RunBusyAsync(async () =>
        {
            await _store.UnskipProviderSourceItemAsync(item.Source.Id);
            StatusMessage = "Connected task returned to intake";
            await LoadConnectedTasksCoreAsync();
        });
    }

    public async Task CreateProjectAsync()
    {
        var name = NewProjectName.Trim();
        if (name.Length == 0)
        {
            StatusMessage = "Enter a project name.";
            return;
        }

        if (_currentSpaceId is null)
        {
            StatusMessage = "Choose a specific space before creating a project.";
            return;
        }

        await RunBusyAsync(async () =>
        {
            var project = await _taskService.CreateProjectAsync(_currentSpaceId, name);
            NewProjectName = string.Empty;
            StatusMessage = "Project created";
            await RefreshAsyncCore();
            var created = ProjectItems.FirstOrDefault(item => item.Project.Id == project.Id);
            if (created is not null)
                await ShowListAsync(new ListTarget(_currentSpaceId, OpenNavigation, created));
        });
    }

    public async Task<bool> CreateProjectForSelectedTaskAsync(string name)
    {
        var trimmedName = name.Trim();
        if (SelectedTask is null || trimmedName.Length == 0)
        {
            return false;
        }

        var existing = FindProjectOption(SelectedTask.Task.SpaceId, trimmedName);
        if (existing is not null)
        {
            DetailProject = existing;
            return await SaveSelectedAsync();
        }

        ProjectItem? project = null;
        if (!await RunBusyAsync(async () =>
        {
            project = await _taskService.CreateProjectAsync(SelectedTask.Task.SpaceId, trimmedName);
        }))
        {
            return false;
        }

        var option = new ProjectOptionViewModel(project!);
        ProjectOptions.Add(option);
        DetailProject = option;
        return await SaveSelectedAsync();
    }

    public async Task<bool> CreateProjectForTaskFromRowAsync(TaskListItemViewModel item, string name)
    {
        var trimmedName = name.Trim();
        if (trimmedName.Length == 0)
        {
            return false;
        }

        var existing = FindProjectOption(item.Task.SpaceId, trimmedName);
        if (existing is not null)
        {
            await SetTaskProjectFromRowAsync(item, existing.ProjectId);
            return true;
        }

        ProjectItem? project = null;
        if (!await RunBusyAsync(async () =>
        {
            project = await _taskService.CreateProjectAsync(item.Task.SpaceId, trimmedName);
        }))
        {
            return false;
        }

        await SetTaskProjectFromRowAsync(item, project!.Id);
        return true;
    }

    private ProjectOptionViewModel? FindProjectOption(string spaceId, string name) =>
        ProjectOptions.FirstOrDefault(option =>
            option.Project is not null &&
            string.Equals(option.Project.SpaceId, spaceId, StringComparison.Ordinal) &&
            string.Equals(option.Title, name, StringComparison.CurrentCultureIgnoreCase));

    public async Task RenameSelectedProjectAsync(string name)
    {
        if (SelectedProject is null || string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var project = SelectedProject.Project;
        await RunBusyAsync(async () =>
        {
            await _taskService.RenameProjectAsync(project.Id, name);
            StatusMessage = "Project renamed";
            await RefreshAsyncCore();
            SelectedProject = ProjectItems.FirstOrDefault(item => item.Project.Id == project.Id);
        });
    }

    public Task UpdateSelectedProjectAsync(string name, string projectStatus, bool isFavorite) =>
        SelectedProject is { } item
            ? UpdateProjectAsync(item.Project.Id, name, projectStatus, isFavorite)
            : Task.CompletedTask;

    public Task<bool> SaveProjectNotesAsync(ProjectItem original, string? notes)
    {
        if (original.IntegrationId != IntegrationIds.Local || NullIfEmpty(notes) == NullIfEmpty(original.Description))
            return Task.FromResult(true);

        return RunBusyAsync(async () =>
        {
            try
            {
                await _taskService.UpdateProjectAsync(new UpdateProjectRequest
                {
                    ProjectId = original.Id,
                    Description = OptionalValue<string?>.Set(notes),
                });
            }
            catch (KeyNotFoundException)
            {
                return;
            }
            StatusMessage = "Project notes saved";
            await RefreshAsyncCore(SelectedTask?.Task.Id, preserveEditor: true);
        });
    }

    public async Task UpdateProjectAsync(string projectId, string name, string projectStatus, bool isFavorite, string? color = null,
        OptionalValue<string?> description = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var status = ProjectLifecycleStates.Normalize(projectStatus);
        await RunBusyAsync(async () =>
        {
            var project = (await _store.GetProjectsAsync(_currentSpaceId, includeArchived: true))
                .FirstOrDefault(item => item.Id == projectId);
            if (project is null || project.IntegrationId != IntegrationIds.Local) return;
            var isSelected = SelectedProject?.Project.Id == projectId;
            await _taskService.UpdateProjectAsync(new UpdateProjectRequest
            {
                ProjectId = projectId,
                Name = OptionalValue<string?>.Set(name.Trim()),
                Status = OptionalValue<string?>.Set(status),
                Color = color is null ? default : OptionalValue<string?>.Set(color),
                Description = description,
                IsFavorite = OptionalValue<bool>.Set(isFavorite),
            });
            StatusMessage = "Project updated";
            await RefreshAsyncCore(SelectedTask?.Task.Id, preserveEditor: true);
            if (isSelected && SelectedProject is null)
                await RefreshAsyncCore(SelectedTask?.Task.Id, preserveEditor: true);
        });
    }

    public Task DeleteSelectedProjectAsync() => SelectedProject is { } item
        ? DeleteProjectAsync(item.Project.Id)
        : Task.CompletedTask;

    public async Task DeleteProjectAsync(string projectId)
    {
        await RunBusyAsync(async () =>
        {
            var project = (await _store.GetProjectsAsync(_currentSpaceId, includeArchived: true))
                .FirstOrDefault(item => item.Id == projectId);
            if (project is null || project.IntegrationId != IntegrationIds.Local) return;
            var isSelected = SelectedProject?.Project.Id == projectId;
            await _taskService.DeleteProjectAsync(projectId);
            StatusMessage = "Project deleted; its tasks were moved to Inbox";
            if (isSelected)
                await ShowListAsync(new ListTarget(_currentSpaceId, NavigationItems[0], null), SelectedTask?.Task.Id);
            else
                await RefreshAsyncCore(SelectedTask?.Task.Id, preserveEditor: true);
        });
    }

    public async Task AddTaskAsync()
    {
        var title = QuickAddTitle.Trim();
        if (title.Length == 0)
        {
            StatusMessage = "Type a task before adding it.";
            return;
        }

        await CreateTaskAsync(new AddTaskDraft(
            title,
            string.Empty,
            ProjectOptions.FirstOrDefault(option => option.ProjectId == SelectedProject?.Project.Id),
            StatusIndex(DefaultStatus()),
            2,
            SelectedNavigation?.Kind == TaskListKind.Today ? DateTimeOffset.Now : null,
            string.Empty,
            true));
        QuickAddTitle = string.Empty;
    }

    public async Task CreateTaskAsync(AddTaskDraft draft)
    {
        var title = draft.Title.Trim();
        if (title.Length == 0)
        {
            StatusMessage = "Type a task before adding it.";
            return;
        }

        await RunBusyAsync(async () =>
        {
            var status = StatusFromIndex(draft.StatusIndex);
            var task = await _taskService.CreateTaskAsync(new CreateTaskRequest
            {
                Title = title,
                Notes = draft.Notes,
                Space = _currentSpaceId ?? _defaultSpaceId,
                Project = draft.Project?.ProjectId ?? SelectedProject?.Project.Id,
                Status = status.ToWorkflowStatus(),
                Completed = status == TaskItemStatus.Completed,
                Priority = Math.Clamp(draft.PriorityIndex + 1, 1, 4),
                PlannedOn = draft.PlannedDate is { } plannedDate ? DateOnly.FromDateTime(plannedDate.LocalDateTime) : null,
                Labels = SplitLabelNames(draft.LabelsText),
            });
            StatusMessage = "Task added";
            await RefreshAsyncCore(draft.OpenAfterCreate ? task.Id : null);
            if (draft.OpenAfterCreate && SelectedTask?.Task.Id != task.Id)
            {
                // Creation may choose a status/date outside the current smart list.
                // Open the accepted task in its full list instead of silently losing it.
                // Bound selection events must not queue a save of these temporary filters.
                _suppressTaskViewPreferenceSave = true;
                try
                {
                    var navigation = NavigationItems.Single(item => item.Kind ==
                        (task.IsCompleted ? TaskListKind.Completed : TaskListKind.Open));
                    // Remember navigation without replacing the target view's saved filters.
                    await SaveListPreferenceAsync(preferences => preferences with { LastView = navigation.Kind.ToString() });
                    await ShowListAsync(new ListTarget(_currentSpaceId, navigation, null)
                    {
                        Adjust = view => view with { Priority = 0, Repeat = 0, LabelId = null, Search = string.Empty },
                    }, task.Id);
                }
                finally
                {
                    _suppressTaskViewPreferenceSave = false;
                }
            }
        });
    }

    public async Task<bool> ToggleSelectedCompletionAsync(TaskItem? snapshot = null)
    {
        if ((snapshot ?? SelectedTask?.Task) is not { } task) return false;
        var applied = false;
        var succeeded = await RunBusyAsync(async () =>
        {
            if (SelectedTask?.Task.Id != task.Id) return;
            var after = await _taskService.SetCompletedFromSnapshotAsync(task, !task.IsCompleted);
            applied = true;
            if (after.IsCompleted) OfferCompletionUndo(after);
            StatusMessage = task.IsCompleted ? "Task reopened" : "Task completed";

            using var folded = after.IsCompleted ? await FoldFinishedRowsAsync([after.Id]) : null;
            await RefreshAsyncCore();
        });
        return succeeded && applied;
    }

    /// <summary>
    /// Completes or reopens a task from its ring without opening it. Another open task
    /// stays open; save its edits first.
    /// </summary>
    public async Task<bool> ToggleTaskCompletionAsync(TaskItem task)
    {
        if (string.Equals(SelectedTask?.Task.Id, task.Id, StringComparison.Ordinal))
            return await ToggleSelectedCompletionAsync(task);
        var applied = false;
        var succeeded = await RunBusyAsync(async () =>
        {
            var after = await _taskService.SetCompletedFromSnapshotAsync(task, !task.IsCompleted);
            applied = true;
            if (after.IsCompleted) OfferCompletionUndo(after);
            StatusMessage = task.IsCompleted ? "Task reopened" : "Task completed";
            // A finished row keeps its tick for about a second before the list closes up (Ring decision E).
            // The completion is already saved; only the row's leaving waits.
            if (after.IsCompleted && CompletionLingerDelay > TimeSpan.Zero)
            {
                // The row shows the saved task while it lingers, so pressing its ring again reopens it.
                if (TaskEntries.FirstOrDefault(entry => entry.Task?.Task.Id == after.Id) is { Task: { } row } lingering)
                    lingering.UpdateFrom(TaskListEntryViewModel.Item(
                        new TaskListItemViewModel(after, row.ProjectName, row.ViewKind, row.IsProjectView, row.SubtaskProgressText, row.MatchingSubtaskText), lingering.GroupKey));
                ScheduleLingeringRefresh();
            }
            else
                await RefreshAsyncCore(SelectedTask?.Task.Id, preserveEditor: SelectedTask is not null);
        });
        return succeeded && applied;
    }

    internal static TimeSpan CompletionLingerDelay { get; set; } = TimeSpan.FromSeconds(1);
    private CancellationTokenSource? _lingeringRefresh;

    // Completing several tasks quickly restarts the wait, so the list closes up once, after the last one.
    private void ScheduleLingeringRefresh()
    {
        _lingeringRefresh?.Cancel();
        var cancel = _lingeringRefresh = new CancellationTokenSource();
        _lingeringRefreshPending = true;
        _ = RefreshAfterLingerAsync(cancel.Token);
    }

    private bool _lingeringRefreshPending;

    // The window closes these rows up, and restores them when the result is disposed.
    internal Func<IReadOnlyCollection<string>, Task<IDisposable?>>? FoldRows { get; set; }

    private Task<IDisposable?> FoldFinishedRowsAsync(IReadOnlyCollection<string> taskIds) =>
        // All tasks keeps a finished task in the list, so there is nothing to close up.
        FoldRows is null || (SelectedProject is null && SelectedNavigation?.Kind == TaskListKind.All)
            ? Task.FromResult<IDisposable?>(null)
            : FoldRows(taskIds);

    private async Task RefreshAfterLingerAsync(CancellationToken cancel)
    {
        try { await Task.Delay(CompletionLingerDelay, cancel); }
        catch (OperationCanceledException) { return; }
        try
        {
            var folded = await FoldFinishedRowsAsync(TaskEntries
                .Where(entry => entry.Task?.Task.IsCompleted == true).Select(entry => entry.Task!.Task.Id).ToArray());
            // Another task was finished meanwhile: these stay closed and leave with it.
            if (cancel.IsCancellationRequested) return;
            using (folded)
                await RunBusyAsync(() => RefreshAsyncCore(SelectedTask?.Task.Id, preserveEditor: SelectedTask is not null), showBusy: false);
        }
        finally
        {
            if (!cancel.IsCancellationRequested) _lingeringRefreshPending = false;
        }
    }

    public Task SetTaskDateFromRowAsync(TaskListItemViewModel item, DateOnly? plannedOn) =>
        SetTaskDateFromRowAsync(TaskListEntryViewModel.Item(item), plannedOn);

    internal Task SetTaskDateFromRowAsync(TaskListEntryViewModel entry, DateOnly? plannedOn) =>
        UpdateTaskFromRowAsync(
            () => entry.Task!.Task,
            new UpdateTaskRequest
            {
                TaskId = entry.Task!.Task.Id,
                PlannedOn = OptionalValue<DateOnly?>.Set(plannedOn),
            },
            plannedOn is null ? "Task date cleared" : "Task date changed",
            current => entry.UpdateFrom(TaskListEntryViewModel.Item(new TaskListItemViewModel(current, entry.Task!.ProjectName))));

    public async Task SetCalendarTaskScheduleAsync(TaskListItemViewModel item, DateTimeOffset? start, DateTimeOffset? end)
    {
        if (!await SaveSelectedAsync()) return;

        // A dated task given time on another day moves to that day, so it never reads as dated one day and
        // scheduled on the next. An undated task stays undated, and a date Openza can't edit stays as it is.
        var day = start is { } at ? DateOnly.FromDateTime(CalendarDay.LocalDateTimeFor(at)) : (DateOnly?)null;
        var moveDate = day is not null && item.Task.PlannedOn is { } planned && day != planned
            && TaskFieldCapabilities.CanEdit(item.Task, "plannedOn");
        await UpdateTaskFromRowAsync(
            item,
            new UpdateTaskRequest
            {
                TaskId = item.Task.Id,
                ScheduledStart = OptionalValue<DateTimeOffset?>.Set(start),
                ScheduledEnd = OptionalValue<DateTimeOffset?>.Set(end),
                PlannedOn = moveDate ? OptionalValue<DateOnly?>.Set(day) : default,
            },
            start is null ? "Task unscheduled" : "Scheduled time saved");
    }

    public Task SetTaskStatusFromRowAsync(TaskListItemViewModel item, TaskItemStatus status) =>
        item.Task.IsCompleted
            ? Task.CompletedTask
            : UpdateTaskFromRowAsync(
            item,
            new UpdateTaskRequest
            {
                TaskId = item.Task.Id,
                Status = OptionalValue<TaskWorkflowStatus>.Set(status.ToWorkflowStatus()),
            },
            "Task status changed");

    public Task SetTaskPriorityFromRowAsync(TaskListItemViewModel item, int priority) =>
        UpdateTaskFromRowAsync(
            item,
            new UpdateTaskRequest
            {
                TaskId = item.Task.Id,
                Priority = OptionalValue<int>.Set(Math.Clamp(priority, 1, 4)),
            },
            "Task priority changed");

    public Task SetTaskProjectFromRowAsync(TaskListItemViewModel item, string? projectId) =>
        UpdateTaskFromRowAsync(
            item,
            new UpdateTaskRequest
            {
                TaskId = item.Task.Id,
                Project = OptionalValue<string?>.Set(string.IsNullOrWhiteSpace(projectId) ? null : projectId),
            },
            "Task project changed");

    public Task SetTaskLabelsFromRowAsync(TaskListItemViewModel item, string labelsText) =>
        UpdateTaskFromRowAsync(
            item,
            new UpdateTaskRequest
            {
                TaskId = item.Task.Id,
                Labels = OptionalValue<IReadOnlyList<string>>.Set(labelsText
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.CurrentCultureIgnoreCase)
                    .ToArray()),
            },
            "Task labels changed");

    public async Task MoveTaskFromRowAsync(TaskListItemViewModel item, string spaceId)
    {
        if (string.Equals(item.Task.SpaceId, spaceId, StringComparison.Ordinal))
        {
            StatusMessage = "Task is already in that space";
            return;
        }

        var selectedId = SelectedTask?.Task.Id;
        await RunBusyAsync(async () =>
        {
            await MoveTaskWithLabelNoticeAsync(item.Task, spaceId);
            await RefreshAsyncCore(string.Equals(selectedId, item.Task.Id, StringComparison.Ordinal) ? null : selectedId);
        });
    }

    public async Task DeleteTaskFromRowAsync(TaskListItemViewModel item)
    {
        var selectedId = SelectedTask?.Task.Id;
        await RunBusyAsync(async () =>
        {
            await _taskService.DeleteTaskFromSnapshotAsync(item.Task);
            ShowTaskDeletionUndo(item.Task);
            await RefreshAsyncCore(string.Equals(selectedId, item.Task.Id, StringComparison.Ordinal) ? null : selectedId);
        }, rethrow: true, reportError: false);
    }

    public bool IsRecentlyDeletedView => SelectedNavigation?.Kind == TaskListKind.Deleted && SelectedProject is null;
    public string? TaskDeletionUndoId { get; private set; }

    /// <summary>True only while the current status message reports the deletion that Undo reverses.</summary>
    public bool CanUndoTaskDeletion
    {
        get => _canUndoTaskDeletion;
        private set => SetProperty(ref _canUndoTaskDeletion, value);
    }

    // The app a deleted task was linked to, while its Undo is offered.
    private string? _deletedFromConnectedApp;

    private void ShowTaskDeletionUndo(TaskItem task)
    {
        var app = task.SourceIntegrationId is { } source ? IntegrationIds.DisplayName(source) : null;
        ShowTaskDeletionUndo(task.Id, app is null ? "Task deleted" : $"Removed from Openza. It stays in {app}.");
        _deletedFromConnectedApp = app;
    }

    private void ShowTaskDeletionUndo(string taskId, string message = "Task deleted", string? checklistParentId = null)
    {
        TaskDeletionUndoId = taskId;
        _deletedFromConnectedApp = null;
        _deletedChecklistItemParentId = checklistParentId;
        StatusMessage = message;
        CanUndoTaskDeletion = true;
    }

    public Task<TaskDeletionPreview> PreviewTaskDeletionAsync(TaskItem task) =>
        _taskService.GetTaskDeletionPreviewAsync(task.Id, task.Revision);

    public Task ChangeRecentlyDeletedAsync(string? taskId, bool permanently, IReadOnlyList<string>? visibleIds = null) => RunBusyAsync(async () =>
    {
        string? destinationNotice = null;
        var kept = new List<string>();
        var count = 0;
        try
        {
            if (!permanently && taskId is not null)
                (count, destinationNotice) = await _taskService.RestoreRecentlyDeletedTaskAsync(taskId);
            else
                count = await _taskService.ChangeRecentlyDeletedAsync(taskId, permanently, visibleIds: visibleIds, keptIds: kept);
        }
        catch (KeyNotFoundException) when (taskId is not null && taskId == TaskDeletionUndoId)
        {
            TaskDeletionUndoId = null;
            CanUndoTaskDeletion = false;
            throw;
        }
        // Undo of a checklist item keeps its task open, where the item comes back.
        var itemParentId = taskId is not null && taskId == TaskDeletionUndoId ? _deletedChecklistItemParentId : null;
        var unlinkedFrom = taskId is not null && taskId == TaskDeletionUndoId ? _deletedFromConnectedApp : null;
        TaskDeletionUndoId = null;
        _deletedChecklistItemParentId = null;
        const string keptReason = "with unsynced changes or a sync conflict.";
        StatusMessage = !permanently && unlinkedFrom is not null ? $"Restored. It is no longer linked to {unlinkedFrom}."
            : !permanently && itemParentId is not null ? "Item restored"
            : !permanently ? destinationNotice ?? "Task restored"
            : (count, kept.Count) switch
            {
                (0, 0) => "Nothing was deleted",
                (_, 0) => "Permanently deleted",
                (0, var skipped) => $"Nothing was deleted. Kept {skipped} {(skipped == 1 ? "task" : "tasks")} {keptReason}",
                var (removed, skipped) => $"Permanently deleted {removed} {(removed == 1 ? "task" : "tasks")}. Kept {skipped} {keptReason}",
            };
        if (itemParentId is not null) await RefreshAsyncCore(itemParentId, preserveEditor: true);
        else await RefreshAsyncCore();
    }, rethrow: true, reportError: false);

    private Task UpdateTaskFromRowAsync(TaskListItemViewModel item, UpdateTaskRequest request, string statusMessage) =>
        UpdateTaskFromRowAsync(() => item.Task, request, statusMessage);

    private async Task UpdateTaskFromRowAsync(Func<TaskItem> snapshot, UpdateTaskRequest request, string statusMessage,
        Action<TaskItem>? updateSnapshot = null)
    {
        var selectedId = SelectedTask?.Task.Id;
        await RunBusyAsync(async () =>
        {
            TaskItem updated;
            try
            {
                updated = await _taskService.UpdateTaskFromSnapshotAsync(request, snapshot());
            }
            catch (TaskConflictException) when (updateSnapshot is not null)
            {
                if (await _store.GetTaskAsync(request.TaskId) is { } current) updateSnapshot(current);
                throw;
            }
            updateSnapshot?.Invoke(updated);
            StatusMessage = statusMessage;
            await RefreshAsyncCore(selectedId);
        });
    }

    public async Task<bool> SaveSelectedAsync()
    {
        if (SelectedTask is null)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(DetailTitle))
        {
            StatusMessage = "A task title is required.";
            return false;
        }

        if (!ValidateDetailReminder() || !ValidateDetailSchedule()) return false;
        var taskId = SelectedTask.Task.Id;
        var valid = true;
        var anySaved = false;
        var saveTextBefore = DetailSaveText;
        DetailSaveText = "Saving…";
        var succeeded = await RunBusyAsync(async () =>
        {
            if (SelectedTask?.Task is not { } baseline || baseline.Id != taskId) return;
            var draft = CaptureDetailSaveDraft(taskId);
            var savedChanges = false;
            while (SelectedTask is not null && string.Equals(SelectedTask.Task.Id, draft.TaskId, StringComparison.Ordinal))
            {
                var request = TaskDetailEditPlanner.CreateRequest(baseline, baseline, draft);
                if (request is not null)
                {
                    await _taskService.UpdateTaskFromSnapshotAsync(request, baseline);
                    savedChanges = true;
                    anySaved = true;
                }

                if (draft.Version == _detailEditVersion && savedChanges)
                {
                    StatusMessage = "Changes saved";
                    var selectedId = SelectedTask?.Task.Id;
                    await RefreshAsyncCore(selectedId, preserveEditor: true,
                        editorBaseline: TaskDetailEditPlanner.Rebase(baseline, draft));
                }

                if (draft.Version != _detailEditVersion)
                {
                    if (!ValidateDetailReminder() || !ValidateDetailSchedule())
                    {
                        valid = false;
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(DetailTitle))
                    {
                        StatusMessage = "A task title is required.";
                        valid = false;
                        return;
                    }

                    // The next edit is relative to the editor values just saved,
                    // not to provider fields that may have changed meanwhile.
                    baseline = TaskDetailEditPlanner.Rebase(baseline, draft);
                    draft = CaptureDetailSaveDraft(draft.TaskId);
                    continue;
                }

                return;
            }
        });
        // Say "Saved" only when something was saved, so opening a task does not claim it.
        if (SelectedTask?.Task.Id == taskId)
            DetailSaveText = !(succeeded && valid) ? "Not saved" : anySaved ? "Saved" : saveTextBefore;
        return succeeded && valid;
    }

    private TaskDetailDraft CaptureDetailSaveDraft(string taskId)
    {
        var selectedTask = SelectedTask?.Task;
        var title = selectedTask is not null && string.Equals(selectedTask.Id, taskId, StringComparison.Ordinal) &&
                    TaskFieldCapabilities.IsProviderLinked(selectedTask)
            ? DetailTitle
            : DetailTitle.Trim();
        var labelNames = DetailLabels == string.Join(", ", DetailLabelItems)
            ? (IEnumerable<string>)DetailLabelItems
            : SplitLabelNames(DetailLabels);
        return new TaskDetailDraft(
            taskId,
            title,
            DetailNotes,
            StatusFromIndex(DetailStatusIndex),
            Math.Clamp(DetailPriorityIndex + 1, 1, 4),
            DetailProject?.ProjectId,
            DetailDate is null ? null : DateOnly.FromDateTime(DetailDate.Value.LocalDateTime),
            DetailDeadline is null ? null : DateOnly.FromDateTime(DetailDeadline.Value.LocalDateTime),
            ResolveLabels(labelNames, selectedTask?.SpaceId ?? _defaultSpaceId, selectedTask?.Labels),
            _sourceDateMismatchAcknowledgementKey,
            _detailEditVersion,
            DetailReminder,
            _hasDetailScheduleEdit,
            _detailScheduledStart,
            _detailScheduledEnd,
            _detailWorkflowDraftPreservesCompletion);
    }

    public async Task DeleteSelectedAsync(TaskItem? snapshot = null)
    {
        if ((snapshot ?? SelectedTask?.Task) is not { } task) return;
        await RunBusyAsync(async () =>
        {
            await _taskService.DeleteTaskFromSnapshotAsync(task);
            ShowTaskDeletionUndo(task);
            var selectedId = SelectedTask?.Task.Id;
            await RefreshAsyncCore(selectedId == task.Id ? null : selectedId);
        }, rethrow: true, reportError: false);
    }

    public async Task MoveSelectedTaskToSpaceAsync(SpaceNavigationItemViewModel targetSpace)
    {
        if (SelectedTask is null || targetSpace.Space is null)
        {
            return;
        }

        if (string.Equals(SelectedTask.Task.SpaceId, targetSpace.SpaceId, StringComparison.Ordinal))
        {
            StatusMessage = $"Task is already in {targetSpace.Title}.";
            return;
        }

        var task = SelectedTask.Task;
        await RunBusyAsync(async () =>
        {
            await MoveTaskWithLabelNoticeAsync(task, targetSpace.SpaceId!);
            await RefreshAsyncCore();
        });
    }

    private async Task MoveTaskWithLabelNoticeAsync(TaskItem task, string targetSpaceId)
    {
        var spaces = await _store.GetSpacesAsync(includeArchived: true);
        var current = await _store.GetTaskAsync(task.Id) ?? task;
        var removed = current.Labels.Count(label => !label.IsVisibleIn(targetSpaceId));
        await _taskService.MoveTaskToSpaceAsync(task.Id, targetSpaceId);
        var target = spaces.FirstOrDefault(space => space.Id == targetSpaceId)?.Name ?? targetSpaceId;
        var source = spaces.FirstOrDefault(space => space.Id == current.SpaceId)?.Name ?? current.SpaceId;
        StatusMessage = removed == 0 ? $"Moved to {target}" :
            $"Moved to {target} · removed {removed} {source} {(removed == 1 ? "label" : "labels")}";
    }

    private (string ProjectId, string SpaceId)? _movedProject;
    public bool CanOpenMovedProject => _movedProject is not null && !string.IsNullOrEmpty(StatusMessage);

    internal Task<ProjectMovePreview> PreviewProjectMoveAsync(string projectId, string spaceId, string? name) =>
        _taskService.PreviewProjectMoveAsync(projectId, spaceId, name);

    internal Task MoveProjectAsync(string projectId, string spaceId, string? name) => RunBusyAsync(async () =>
    {
        var backup = _backupService.Value ?? throw new InvalidOperationException("Restore points are unavailable.");
        var moved = await _taskService.MoveProjectAsync(projectId, spaceId, name, backup);
        if (SelectedProject is { } project && project.Project.SpaceId != spaceId &&
            (await _store.GetProjectAsync(project.Project.Id))?.SpaceId == spaceId)
            await ShowListAsync(new ListTarget(_currentSpaceId, OpenNavigation, null));
        else
            await RefreshAsyncCore();
        LoadRestorePointsCore();
        StatusMessage = $"Moved to {moved.TargetSpaceName}";
        _movedProject = (projectId, moved.TargetSpaceId);
        OnPropertyChanged(nameof(CanOpenMovedProject));
    });

    internal async Task OpenMovedProjectAsync()
    {
        if (_movedProject is not { } moved || SpaceItems.FirstOrDefault(item => item.SpaceId == moved.SpaceId) is not { } target) return;
        StatusMessage = string.Empty;
        await SelectSpaceAsync(target);
        if (ProjectItems.FirstOrDefault(item => item.Project.Id == moved.ProjectId) is { } project)
            await SelectProjectAsync(project);
    }

    internal async Task<IReadOnlyList<LabelItem>> GetVisibleLabelsAsync(string spaceId) =>
        (await _store.GetLabelsAsync()).Where(label => label.IsVisibleIn(spaceId)).ToArray();

    internal Task<IReadOnlyList<SpaceItem>> GetLabelSpacesAsync() => _store.GetSpacesAsync();
    internal Task<IReadOnlyList<LabelItem>> GetSettingsLabelsAsync() => _store.GetLabelsAsync();

    internal async Task<(LabelItem Label, IReadOnlyList<LabelScopeRemoval> Removals)> ChangeLabelScopeAsync(
        string labelId, string? spaceId, bool force)
    {
        var result = await _taskService.ChangeLabelScopeAsync(labelId, spaceId, force);
        if (force || result.Removals.Count == 0)
        {
            await RefreshAsyncCore();
            await RefreshCloudBacklogAsync();
        }
        return result;
    }

    public async Task SelectTaskAsync(TaskListItemViewModel task)
    {
        SelectedTask = task;
        await LoadSubtasksAsync();
        await LoadSelectedGitHubLinkAsync();
    }

    public async Task UseSourceDatesAsync()
    {
        if (SelectedTask?.Task is not { } task || !HasSourceDateMismatch)
        {
            return;
        }

        using (BeginDetailUpdate())
        {
            DetailDate = TaskDateValues.PreferredMoment(task.SourcePlannedOn, task.SourcePlannedAt);
            DetailDeadline = TaskDateValues.PreferredMoment(task.SourceDeadlineOn, task.SourceDeadlineAt);
            _sourceDateMismatchAcknowledgementKey = null;
        }
        MarkDetailEdited();
        NotifySourceDateMismatchChanged();
        await SaveSelectedAsync();
    }

    public async Task KeepOpenzaDatesAsync()
    {
        if (BuildSourceDateMismatch(ignoreAcknowledgement: true) is null)
        {
            return;
        }

        var previousAcknowledgementKey = _sourceDateMismatchAcknowledgementKey;
        _sourceDateMismatchAcknowledgementKey = BuildSourceDateMismatchKey();
        MarkDetailEdited();
        NotifySourceDateMismatchChanged();
        if (!await SaveSelectedAsync())
        {
            _sourceDateMismatchAcknowledgementKey = previousAcknowledgementKey;
            NotifySourceDateMismatchChanged();
        }
    }

    public async Task ToggleSubtaskCompletionAsync(TaskListItemViewModel subtask)
    {
        var parentId = SelectedTask?.Task.Id;
        await RunBusyAsync(async () =>
        {
            await _taskService.SetCompletedFromSnapshotAsync(subtask.Task, !subtask.Task.IsCompleted);
            StatusMessage = subtask.Task.IsCompleted ? "Item unticked" : "Item ticked";
            await RefreshAsyncCore(parentId);
        });
    }

    // While a finished row lingers, the refresh due after it reads every change anyway, including the
    // write that finished the row, so the list doesn't close up early.
    public Task RefreshExternalTaskChangesAsync() => _lingeringRefreshPending ? Task.CompletedTask : RunBusyAsync(
        () => RefreshAsyncCore(SelectedTask?.Task.Id, preserveEditor: true), showBusy: false);

    private async Task RefreshAsync()
    {
        await RunBusyAsync(() => RefreshAsyncCore(SelectedTask?.Task.Id));
    }

    private async Task<bool> RefreshAsyncCore(string? selectTaskId = null, bool preserveEditor = false, TaskItem? editorBaseline = null,
        bool selectFromSpace = false, string? discardEditorTaskId = null, ListTarget? target = null, Task? beforeShowing = null)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            if (!await RefreshTaskListAsync(selectTaskId, preserveEditor, editorBaseline, selectFromSpace, discardEditorTaskId,
                target, beforeShowing)) return false;
            await LoadSubtasksAsync();
            await LoadSelectedGitHubLinkAsync();
            OnPropertyChanged(nameof(HasNoSelectedTask));
            return true;
        }
        finally { Trace.TraceInformation("Desktop task list refresh: {0} ms", timer.ElapsedMilliseconds); }
    }

    private async Task<bool> RefreshTaskListAsync(string? selectTaskId, bool preserveEditor, TaskItem? editorBaseline,
        bool selectFromSpace, string? discardEditorTaskId, ListTarget? target, Task? beforeShowing)
    {
        var shownBefore = CurrentTaskViewContext;
        var list = target ?? ShownTarget();
        var context = list.Context;
        bool IsStale() => CurrentTaskViewContext != shownBefore || (target is not null && !ReferenceEquals(_asked, target));
        var selectionBeforeReads = SelectedTask;
        var editVersionBeforeReads = _detailEditVersion;
        var view = ReadViewState(context);
        if (target?.Adjust is { } adjust) view = adjust(view);
        var allLabels = await Task.Run(() => _store.GetLabelsAsync());
        var labels = allLabels.Where(label => list.SpaceId is null || label.IsVisibleIn(list.SpaceId)).ToArray();
        if (IsStale()) return false;
        if (view.LabelId is not null && labels.All(label => label.Id != view.LabelId))
        {
            // The label no longer exists in this space, so the saved filter goes too.
            view = view with { LabelId = null };
            await _preferencesStore.UpdateAsync(preferences =>
            {
                if (preferences.TaskViewSettings.GetValueOrDefault(context.PreferencesKey) is { } stored)
                    preferences.TaskViewSettings[context.PreferencesKey] = stored with { LabelFilterId = null };
                return preferences;
            });
            if (IsStale()) return false;
        }
        var isProjectView = list.Project is not null;
        var isDeletedView = list.Navigation.Kind == TaskListKind.Deleted && !isProjectView;
        var query = new TaskQuery
        {
            SpaceId = list.SpaceId,
            ProjectId = list.Project?.Project.Id,
            Kind = isProjectView ? TaskListKind.Open : list.Navigation.Kind,
            SearchText = NullIfEmpty(view.Search ?? SearchText),
            SortMode = SortModeFromIndex(view.Sort),
            SortDirection = view.SortDirection == 1
                ? TaskSortDirection.Descending
                : TaskSortDirection.Ascending,
            Priority = view.Priority == 0 ? null : view.Priority,
            RepeatScope = view.Repeat switch
            {
                1 => TaskRepeatScope.Exclude,
                2 => TaskRepeatScope.Only,
                _ => TaskRepeatScope.Include,
            },
            LabelId = view.LabelId,
            IncludeSubtasks = isDeletedView,
        };
        var projectJumpTaskId = context != shownBefore ? list.Jump?.TaskId : _projectJump?.TaskId;
        // Once connected tasks have been read, a change of space reads and shows them with the rows.
        // Startup reads them later, on its own, so only a list that is asked for reads them first.
        var connected = (_hasReadConnectedTasks ? list.SpaceId != _connectedSpaceId : target is not null)
            ? await Task.Run(() => ReadConnectedTasksAsync(list.SpaceId))
            : null;
        var (snapshot, projects, visibleRows, subtaskProgress, matchingSubtasks) = await Task.Run(async () =>
        {
            var snapshot = await _store.GetTaskListRefreshSnapshotAsync(query);
            var projects = await _store.GetProjectsAsync(query.SpaceId, includeArchived: true);
            var projectNames = projects.ToDictionary(project => project.Id, project => project.Name, StringComparer.Ordinal);
            var subtaskProgress = BuildSubtaskProgress(snapshot.AllSpaceTasks);
            var matchingSubtasks = BuildMatchingSubtaskText(snapshot.VisibleTasks, query.SearchText);
            var visibleRows = snapshot.VisibleTasks.Where(task => query.Kind is TaskListKind.Deleted ||
                    string.IsNullOrWhiteSpace(task.ParentId) || task.Id == projectJumpTaskId)
                .Select(task => new TaskListItemViewModel(
                    task,
                    projectNames.GetValueOrDefault(task.ProjectId ?? string.Empty),
                    query.Kind,
                    isProjectView,
                    subtaskProgress.GetValueOrDefault(task.Id, string.Empty),
                    matchingSubtasks.GetValueOrDefault(task.Id, string.Empty))).ToArray();
            return (snapshot, projects, visibleRows, subtaskProgress, matchingSubtasks);
        });
        if (beforeShowing is not null) await beforeShowing;
        if (IsStale()) return false;
        var selectionAfterReads = SelectedTask;
        TaskItem? taskOutsideSpace = null;
        if (query.SpaceId is not null && (preserveEditor || _detailEditVersion != editVersionBeforeReads) &&
            selectionAfterReads?.Task is { } selectedBeforeLookup &&
            !snapshot.AllSpaceTasks.Any(task => task.Id == selectedBeforeLookup.Id))
        {
            taskOutsideSpace = await Task.Run(() => _store.GetTaskAsync(selectedBeforeLookup.Id));
            if (IsStale() || !ReferenceEquals(selectionAfterReads, SelectedTask)) return false;
        }
        // Capture at publication time, after reads, so edits made during awaits survive.
        if (!ReferenceEquals(selectionBeforeReads, SelectedTask))
            selectTaskId = SelectedTask?.Task.Id;
        var editorTask = preserveEditor || _detailEditVersion != editVersionBeforeReads ? SelectedTask : null;
        var editorDraft = editorTask is null || editorTask.Task.Id == discardEditorTaskId ? null : CaptureDetailSaveDraft(editorTask.Task.Id);
        var before = editorBaseline?.Id == editorTask?.Task.Id ? editorBaseline : editorTask?.Task;
        var editorTitle = DetailTitle;
        using var detailUpdate = BeginDetailUpdate();
        // From here to the notices nothing is awaited, so no frame shows a mix of the two lists.
        var contextChanged = context != shownBefore;
        var listChanged = contextChanged || context.PreferencesKey != _activeTaskViewSettingsKey;
        if (target is not null) ApplyShownList(target, view, contextChanged);
        else
        {
            // Within one list the current values stay: they may have changed during the read.
            if (listChanged)
            {
                SortIndex = view.Sort;
                SortDirectionIndex = view.SortDirection;
                GroupIndex = view.Group;
                PriorityFilterIndex = view.Priority;
                RepeatFilterIndex = view.Repeat;
                SelectedLabelFilter = LabelFilterOptions.FirstOrDefault(option => option.LabelId == view.LabelId)
                    ?? LabelFilterOptions.FirstOrDefault();
                _restoredLabelFilterId = view.LabelId;
                _activeTaskViewSettingsKey = context.PreferencesKey;
            }
            else if (_restoredLabelFilterId is not null && labels.All(label => label.Id != _restoredLabelFilterId))
            {
                SelectedLabelFilter = LabelFilterOptions.FirstOrDefault(option => option.LabelId is null);
                _restoredLabelFilterId = null;
            }
            if (SelectedProject is null && SelectedNavigation is { } shown) PageTitle = shown.PageTitle;
            else if (SelectedProject is { } shownProject &&
                projects.FirstOrDefault(project => project.Id == shownProject.Project.Id) is { } renamed)
                PageTitle = renamed.Name;
        }
        _taskSelectionState.DisplayedContext = context;
        _projects.Clear();
        _projects.AddRange(projects);
        _labels.Clear();
        _labels.AddRange(allLabels);
        var projectNames = projects.ToDictionary(project => project.Id, project => project.Name, StringComparer.Ordinal);

        // Calendar items cost a pass over every task, and nothing but Calendar shows them. Opening
        // Calendar is a refresh of its own, so they are filled before it is on screen.
        if (IsCalendarView)
        {
            CalendarDay.SetDayTasks(snapshot.AllSpaceTasks
                .Where(task => _currentSpaceId is null || task.SpaceId == _currentSpaceId)
                .Select(task => new TaskListItemViewModel(
                    task,
                    projectNames.GetValueOrDefault(task.ProjectId ?? string.Empty),
                    TaskListKind.Calendar)), context);
            CalendarDay.SetTodayTaskSource(snapshot.AllSpaceTasks
                .Where(task => (_currentSpaceId is null || task.SpaceId == _currentSpaceId) && task.IntegrationId == IntegrationIds.Local)
                .Select(task => new TaskListItemViewModel(
                    task,
                    projectNames.GetValueOrDefault(task.ProjectId ?? string.Empty),
                    TaskListKind.Today)), _currentSpaceId);
        }

        ReconcileItems(ProjectOptions, projects.Where(project => !project.IsArchived)
                .Select(project => new ProjectOptionViewModel(project)).Prepend(new ProjectOptionViewModel(null)),
            option => option.ProjectId ?? string.Empty, (existing, updated) => existing.UpdateFrom(updated));

        var viewKind = query.Kind;
        // Another list's rows share nothing worth keeping. Within one list they are matched up, which
        // keeps the selection, keyboard focus and scroll position.
        // The open task keeps its row in this list until the panel closes
        // or another task opens, even if an edit means it no longer belongs here.
        // A new search, filter or sort is the person's own choice, so the list follows it at once.
        var sameQuery = query == _lastShownQuery;
        _lastShownQuery = query;
        _keptOpenRowId = null;
        if (!contextChanged && sameQuery && SelectedTask?.Task.Id is { } openId && visibleRows.All(row => row.Task.Id != openId) &&
            Tasks.FirstOrDefault(row => row.Task.Id == openId) is { } oldRow &&
            snapshot.AllSpaceTasks.FirstOrDefault(task => task.Id == openId) is { IsCompleted: false } kept)
        {
            var names = projects.ToDictionary(project => project.Id, project => project.Name, StringComparer.Ordinal);
            var keptRow = new TaskListItemViewModel(kept, names.GetValueOrDefault(kept.ProjectId ?? string.Empty), query.Kind, isProjectView,
                subtaskProgress.GetValueOrDefault(kept.Id, string.Empty), matchingSubtasks.GetValueOrDefault(kept.Id, string.Empty));
            var rows = visibleRows.ToList();
            rows.Insert(Math.Min(Tasks.IndexOf(oldRow), rows.Count), keptRow);
            visibleRows = rows.ToArray();
            _keptOpenRowId = openId;
        }
        if (contextChanged) ReplaceRows(visibleRows, projects);
        else
        {
            ReconcileItems(Tasks, visibleRows, row => row.Task.Id,
                (existing, updated) => existing.HasSameContent(updated) ? existing : updated);
            BuildTaskEntries(projects);
        }
        _hasReadList = true;
        // Its notices are about the empty list too, so the rows have to be in place.
        if (connected is not null) ShowConnectedTasks(list.SpaceId, connected);
        var taskCountText = $"{Tasks.Count} task{(Tasks.Count == 1 ? string.Empty : "s")}";
        _calendarListSubtitle = viewKind == TaskListKind.Inbox ? $"{taskCountText} · {SubtitleFor(viewKind)}" : taskCountText;
        // Set with the rows, so that no notice below can be read beside the previous list's subtitle.
        var subtitle = CalendarDay.IsTimelineView && viewKind == TaskListKind.Calendar
            ? "Scheduled time blocks"
            : _calendarListSubtitle;
        var subtitleChanged = subtitle != _pageSubtitle;
        _pageSubtitle = subtitle;

        // Raises its own notices, so it comes after the rows.
        RefreshLabelFilterOptions(labels);
        OnPropertyChanged(nameof(HasNoTasks));
        OnPropertyChanged(nameof(ShowEmptyState));
        if (subtitleChanged) OnPropertyChanged(nameof(PageSubtitle));

        UpdateNavigationCounts(snapshot.Counts);
        _spaceTaskCount = snapshot.Counts.All;
        OnPropertyChanged(nameof(IsGetStartedVisible));
        _projectCounts.Clear();
        foreach (var (projectId, count) in snapshot.Counts.ActiveByProject)
        {
            _projectCounts[projectId] = count;
        }
        var projectCounts = snapshot.ProjectCounts;
        _projectStatusCounts = projectCounts.ByProject;
        NoProjectRow.Count = projectCounts.NoProject;
        RebuildProjectItems();
        if (target is not null)
        {
            Drop(target);
            NotifyListShown();
        }

        var selectedTask = selectTaskId is null
            ? null
            : Tasks.FirstOrDefault(item => item.Task.Id == selectTaskId);
        if (selectedTask is null && selectTaskId is not null && IsCalendarTimelineView && CalendarDay.IsTodayPanelOpen)
            selectedTask = CalendarDay.FilteredTodayTasks.Concat(CalendarDay.FilteredNextActionTasks)
                .FirstOrDefault(item => item.Task.Id == selectTaskId);
        if (selectedTask is null &&
            (selectFromSpace || (preserveEditor && editorTask is not null &&
                string.Equals(editorTask.Task.Id, selectTaskId, StringComparison.Ordinal))) &&
            snapshot.AllSpaceTasks.FirstOrDefault(task => task.Id == selectTaskId) is { } refreshedTask)
        {
            selectedTask = new TaskListItemViewModel(
                refreshedTask,
                projectNames.GetValueOrDefault(refreshedTask.ProjectId ?? string.Empty),
                viewKind,
                isProjectView,
                subtaskProgress.GetValueOrDefault(refreshedTask.Id, string.Empty),
                matchingSubtasks.GetValueOrDefault(refreshedTask.Id, string.Empty));
        }
        var currentEditorTask = selectedTask?.Task ?? taskOutsideSpace;
        var draftRequest = before is not null && editorDraft is not null
            ? TaskDetailEditPlanner.CreateRequest(before, currentEditorTask ?? before, editorDraft)
            : null;
        var draftConflicted = draftRequest is not null && before is not null &&
            (currentEditorTask is null
                ? !snapshot.AllSpaceTasks.Any(task => task.Id == before.Id)
                : currentEditorTask.Id == before.Id && draftRequest.OverlapsChanges(before, currentEditorTask));
        if (selectedTask is null && draftRequest is not null && (taskOutsideSpace is not null || !draftConflicted))
            selectedTask = taskOutsideSpace is { } movedTask
                ? new TaskListItemViewModel(movedTask, projectNames.GetValueOrDefault(movedTask.ProjectId ?? string.Empty), viewKind, isProjectView)
                : editorTask;
        SelectedTask = selectedTask;
        if (before is not null && editorDraft is not null && SelectedTask?.Task is { } current && current.Id == before.Id)
        {
            if (draftRequest is not null) RestoreEditedFields(before, current, editorDraft, draftRequest, editorTitle);
            KeepTypedText(current, editorDraft, editorTitle);
        }
        if (draftConflicted)
            StatusMessage = TaskRefreshedMessage;
        return true;
    }

    // A title or notes saved trimmed stays as typed, so a space typed just before the
    // editor reloads is not taken away and the next letter still starts a new word.
    private void KeepTypedText(TaskItem current, TaskDetailDraft draft, string rawTitle)
    {
        if (rawTitle != current.Title && rawTitle.Trim() == current.Title) DetailTitle = rawTitle;
        if (draft.Notes != DetailNotes && TaskDetailEditPlanner.SameNotes(draft.Notes, current.Notes)) DetailNotes = draft.Notes;
    }

    private void RestoreEditedFields(TaskItem before, TaskItem current, TaskDetailDraft draft, UpdateTaskRequest request, string rawTitle)
    {
        if (request.Title.IsSpecified && before.Title == current.Title) DetailTitle = rawTitle;
        if (request.Notes.IsSpecified && before.Notes == current.Notes) DetailNotes = draft.Notes;
        var restoreWorkflow = request.Status.IsSpecified && before.WorkflowStatus == current.WorkflowStatus;
        var restoreCompletion = request.Completed.IsSpecified && before.CompletionState == current.CompletionState;
        if (restoreWorkflow || restoreCompletion)
        {
            var workflow = restoreWorkflow ? draft.Status.ToWorkflowStatus() : current.WorkflowStatus;
            var status = restoreCompletion ? workflow.ToLegacyStatus(draft.Status.ToCompletionState()) : draft.Status;
            _detailWorkflowDraftPreservesCompletion = !restoreCompletion && current.IsCompleted;
            DetailStatusIndex = StatusIndex(status);
        }
        if (request.Priority.IsSpecified && before.Priority == current.Priority) DetailPriorityIndex = draft.Priority - 1;
        if (request.PlannedOn.IsSpecified && (before.PlannedOn, before.PlannedAt) == (current.PlannedOn, current.PlannedAt))
            DetailDate = draft.PlannedOn is { } date ? ToLocalDateTimeOffset(date) : null;
        if (request.DeadlineOn.IsSpecified && (before.DeadlineOn, before.DeadlineAt) == (current.DeadlineOn, current.DeadlineAt))
            DetailDeadline = draft.DeadlineOn is { } deadline ? ToLocalDateTimeOffset(deadline) : null;
        if (request.ReminderAt.IsSpecified && before.ReminderAt == current.ReminderAt) DetailReminder = draft.ReminderAt;
        if (request.ScheduledStart.IsSpecified && (before.ScheduledStart, before.ScheduledEnd, before.DurationMinutes) ==
            (current.ScheduledStart, current.ScheduledEnd, current.DurationMinutes))
        {
            if (draft.ScheduledStart is null) ClearDetailSchedule();
            else
            {
                _detailScheduledStart = draft.ScheduledStart;
                _detailScheduledEnd = draft.ScheduledEnd;
                var local = TimeZoneInfo.ConvertTime(draft.ScheduledStart.Value, _reminderTimeZone).DateTime;
                _detailScheduleDate = local.Date;
                _detailScheduleTime = local.TimeOfDay;
                var end = draft.ScheduledEnd ?? draft.ScheduledStart.Value.AddHours(1);
                _detailScheduleDurationMinutes = (int)Math.Clamp(Math.Round((end - draft.ScheduledStart.Value).TotalMinutes), 1, 525600);
                _hasDetailScheduleEdit = true;
                NotifyDetailScheduleChanged();
            }
        }
        if (request.Project.IsSpecified && before.ProjectId == current.ProjectId)
            DetailProject = ProjectOptions.FirstOrDefault(option => option.ProjectId == draft.ProjectId);
        if (request.Labels.IsSpecified && before.Labels.Select(label => label.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase)
            .SetEquals(current.Labels.Select(label => label.Name)))
        {
            ReconcileItems(DetailLabelItems, draft.Labels.Select(label => label.Name), name => name, (existing, _) => existing);
            SyncDetailLabels();
        }
        if (request.LocalMetadataJson.IsSpecified && before.LocalMetadataJson == current.LocalMetadataJson)
            _sourceDateMismatchAcknowledgementKey = draft.SourceDateMismatchAcknowledgementKey;
    }

    private void RefreshLabelFilterOptions(IReadOnlyList<LabelItem> labels)
    {
        var orderedLabels = labels
            .OrderBy(label => label.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var optionsAreCurrent = LabelFilterOptions.Count == orderedLabels.Length + 1 &&
            LabelFilterOptions[0].LabelId is null &&
            orderedLabels.Select((label, index) => (label, option: LabelFilterOptions[index + 1]))
                .All(pair =>
                    string.Equals(pair.label.Id, pair.option.LabelId, StringComparison.Ordinal) &&
                    string.Equals(pair.label.Name, pair.option.Title, StringComparison.Ordinal));

        if (optionsAreCurrent &&
            SelectedLabelFilter is not null &&
            LabelFilterOptions.Contains(SelectedLabelFilter))
        {
            return;
        }

        var selectedLabelId = _restoredLabelFilterId;
        if (!optionsAreCurrent)
        {
            LabelFilterOptions.Clear();
            LabelFilterOptions.Add(new LabelOptionViewModel(null));
            foreach (var label in orderedLabels)
            {
                LabelFilterOptions.Add(new LabelOptionViewModel(label));
            }
        }

        SelectedLabelFilter = LabelFilterOptions.FirstOrDefault(option => option.LabelId == selectedLabelId)
            ?? LabelFilterOptions[0];
    }

    private async Task SaveTaskViewPreferencesAsync()
    {
        if (_suppressTaskViewPreferenceSave) return;

        var key = TaskViewSettingsKey();
        var viewPreferences = new DesktopTaskViewPreferences
        {
            SortIndex = SortIndex,
            SortDirectionIndex = SortDirectionIndex,
            GroupIndex = GroupIndex,
            PriorityFilterIndex = PriorityFilterIndex,
            RepeatFilterIndex = RepeatFilterIndex,
            LabelFilterId = _restoredLabelFilterId,
        };
        _activeTaskViewSettingsKey = key;
        var sharedTasksKey = IsTasksView() ? SharedTasksSettingsKey() : null;
        (int Priority, int Repeat, string? LabelId)? jumpFilters = _projectJump is null ? null : _lastAppliedProjectJumpFilters;
        if (jumpFilters is not null)
            _lastAppliedProjectJumpFilters = (viewPreferences.PriorityFilterIndex, viewPreferences.RepeatFilterIndex, viewPreferences.LabelFilterId);
        await _preferencesStore.UpdateAsync(preferences =>
        {
            if (jumpFilters is { } previous)
            {
                var stored = preferences.TaskViewSettings.GetValueOrDefault(key) ?? new DesktopTaskViewPreferences();
                preferences.TaskViewSettings[key] = viewPreferences with
                {
                    PriorityFilterIndex = viewPreferences.PriorityFilterIndex == previous.Priority ? stored.PriorityFilterIndex : viewPreferences.PriorityFilterIndex,
                    RepeatFilterIndex = viewPreferences.RepeatFilterIndex == previous.Repeat ? stored.RepeatFilterIndex : viewPreferences.RepeatFilterIndex,
                    LabelFilterId = viewPreferences.LabelFilterId == previous.LabelId ? stored.LabelFilterId : viewPreferences.LabelFilterId,
                };
            }
            else
                preferences.TaskViewSettings[key] = viewPreferences;
            if (sharedTasksKey is not null && sharedTasksKey != key)
            {
                var shared = preferences.TaskViewSettings.GetValueOrDefault(sharedTasksKey) ?? new DesktopTaskViewPreferences();
                preferences.TaskViewSettings[sharedTasksKey] = shared with { GroupIndex = viewPreferences.GroupIndex };
            }
            return preferences;
        });
    }

    private bool IsTasksView() => CurrentTaskViewContext.IsTasksView;

    private string SharedTasksSettingsKey() => CurrentTaskViewContext.SharedTasksSettingsKey;

    private string TaskViewSettingsKey() => CurrentTaskViewContext.PreferencesKey;


    private async Task LoadSubtasksAsync()
    {
        var selected = SelectedTask;
        if (selected is null) return;

        var query = new TaskQuery
        {
            SpaceId = selected.Task.SpaceId,
            ParentId = selected.Task.Id,
            Kind = TaskListKind.All,
            IncludeSubtasks = true,
        };
        var items = ChecklistOrdering.Sort(await Task.Run(() => _store.GetTasksAsync(query)));
        if (!ReferenceEquals(selected, SelectedTask)) return;
        Subtasks.Clear();
        foreach (var task in items)
        {
            var projectName = _projects.FirstOrDefault(project => project.Id == task.ProjectId)?.Name;
            Subtasks.Add(new TaskListItemViewModel(task, projectName));
        }

        RefreshVisibleSubtasks();
    }

    private static Dictionary<string, string> BuildSubtaskProgress(IReadOnlyList<TaskItem> tasks) =>
        tasks
            .Where(task => !string.IsNullOrWhiteSpace(task.ParentId))
            .GroupBy(task => task.ParentId!, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => $"{group.Count(task => task.IsCompleted)}/{group.Count()} subtasks",
                StringComparer.Ordinal);

    private static Dictionary<string, string> BuildMatchingSubtaskText(
        IReadOnlyList<TaskItem> visibleTasks,
        string? searchText)
    {
        if (string.IsNullOrWhiteSpace(searchText))
        {
            return [];
        }

        return visibleTasks
            .Where(task => !string.IsNullOrWhiteSpace(task.ParentId))
            .GroupBy(task => task.ParentId!, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group =>
                {
                    var matches = group
                        .Select(task => task.Title)
                        .Where(title => !string.IsNullOrWhiteSpace(title))
                        .Distinct(StringComparer.CurrentCultureIgnoreCase)
                        .Take(2)
                        .ToList();
                    var remaining = Math.Max(0, group.Count() - matches.Count);
                    var prefix = matches.Count == 1 && remaining == 0
                        ? "Matching subtask"
                        : "Matching subtasks";
                    return $"{prefix}: {string.Join(", ", matches)}{(remaining > 0 ? $" +{remaining}" : string.Empty)}";
                },
                StringComparer.Ordinal);
    }

    private void RefreshVisibleSubtasks()
    {
        VisibleSubtasks.Clear();
        // Every item shows: a long checklist scrolls with the panel.
        foreach (var subtask in Subtasks)
        {
            VisibleSubtasks.Add(subtask);
        }

        OnPropertyChanged(nameof(HasSubtasks));
        OnPropertyChanged(nameof(SubtasksProgressText));
        NotifyChecklistChanged();
    }

    private void LoadRestorePointsCore()
    {
        RestorePoints.Clear();
        if (_backupService.Value is { } backupService)
        {
            foreach (var backup in backupService.ListBackupInfo())
            {
                RestorePoints.Add(new RestorePointViewModel(backup));
            }
        }

        SelectedRestorePoint = RestorePoints.FirstOrDefault();
        RebuildRestoreBackups();
    }

    private async Task EnsureDailyRestorePointAsync()
    {
        if (!_preferencesStore.Load().AutomaticRestorePointsEnabled) return;
        if (_backupService.Value is not { } backupService)
        {
            return;
        }

        var today = DateTime.Today;
        var alreadyCreated = backupService.ListBackupInfo().Any(backup =>
            backup.Reason == BackupReasons.Daily && backup.CreatedAt.Date == today);
        if (!alreadyCreated)
        {
            await backupService.CreateBackupAsync(BackupReasons.Daily);
        }
    }

    internal async Task TryCompactPersonalCloudHistoryAsync()
    {
        if (_store is not SqliteTaskStore store || !_preferencesStore.Load().AutomaticRestorePointsEnabled ||
            !_operationGate.Wait(0)) return;
        try
        {
            if (_backupService.Value is { } backup)
                await Task.Run(() => store.CompactPersonalCloudHistoryAsync(backup));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
            or Microsoft.Data.Sqlite.SqliteException or PersonalCloudK0ContractException)
        {
            System.Diagnostics.Trace.TraceWarning("Personal Cloud database compaction deferred: {0}", exception.GetType().Name);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    internal async Task<bool> LoadSelectedGitHubLinkAsync()
    {
        var selected = SelectedTask;
        if (selected is null) return false;
        var links = await Task.Run(() => _store.GetTaskExternalLinksAsync(selected.Task.Id));
        if (!ReferenceEquals(selected, SelectedTask)) return false;
        SetSelectedGitHubLink(links.FirstOrDefault(link => link.IntegrationId == IntegrationIds.GitHub && link.Kind == TaskExternalLinkKinds.Issue));
        return true;
    }

    private void SetSelectedGitHubLink(TaskExternalLinkInfo? link)
    {
        if (!SetProperty(ref _selectedGitHubLink, link, nameof(SelectedGitHubLink))) return;
        GitHubActionText = link is null ? "Create GitHub issue" : "Open GitHub issue";
    }

    private static bool TryParseRepository(string? value, out string owner, out string repository)
    {
        var parts = value?.Split('/', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        owner = parts.Length == 2 ? parts[0] : string.Empty;
        repository = parts.Length == 2 ? parts[1] : string.Empty;
        return owner.Length > 0 && repository.Length > 0;
    }

    private string? _connectedSpaceId;
    private bool _hasReadConnectedTasks;

    private async Task<IReadOnlyList<ProviderSourceItem>> ReadConnectedTasksAsync(string? spaceId)
    {
        var items = await _store.GetProviderSourceItemsAsync(spaceId: spaceId, includeAdopted: false, includeIgnored: true);
        if (items.Count == 0) return items;
        // Personal Cloud already brought these here from another computer. Adding one again would make it twice.
        var alreadyHere = await _store.GetProviderSourceItemIdsAlreadyInPersonalCloudAsync();
        return alreadyHere.Count == 0 ? items : items.Where(item => !alreadyHere.Contains(item.Id)).ToArray();
    }

    private async Task LoadConnectedTasksCoreAsync()
    {
        while (true)
        {
            var spaceId = _currentSpaceId;
            var items = await Task.Run(() => ReadConnectedTasksAsync(spaceId));
            if (spaceId != _currentSpaceId) continue;
            ShowConnectedTasks(spaceId, items);
            return;
        }
    }

    private void ShowConnectedTasks(string? spaceId, IReadOnlyList<ProviderSourceItem> items)
    {
        _connectedSpaceId = spaceId;
        _hasReadConnectedTasks = true;
        _allConnectedTasks.Clear();
        _allConnectedTasks.AddRange(items.Select(item => new ConnectedTaskViewModel(item)));
        RebuildConnectedFilterOptions();
        FilterConnectedTasks(string.Empty);
        OnPropertyChanged(nameof(ConnectedTaskCount));
        OnPropertyChanged(nameof(IsGetStartedVisible));
        OnPropertyChanged(nameof(WaitingConnectedTaskCount));
        OnPropertyChanged(nameof(SkippedConnectedTaskCount));
        OnPropertyChanged(nameof(HasConnectedTasks));
        OnPropertyChanged(nameof(CanAddAllConnectedTasks));
        OnPropertyChanged(nameof(ShowAddAllConnectedTasks));
        OnPropertyChanged(nameof(AddAllConnectedTasksText));
        OnPropertyChanged(nameof(ConnectedTasksSummary));
        OnPropertyChanged(nameof(EmptyStateMessage));
    }

    private void RebuildConnectedFilterOptions()
    {
        var selectedSource = ConnectedSourceFilterIndex < ConnectedSourceOptions.Count
            ? ConnectedSourceOptions[ConnectedSourceFilterIndex]
            : null;
        var selectedProject = ConnectedProjectFilterIndex < ConnectedProjectOptions.Count
            ? ConnectedProjectOptions[ConnectedProjectFilterIndex]
            : null;

        ConnectedSourceOptions.Clear();
        ConnectedSourceOptions.Add("All sources");
        foreach (var source in _allConnectedTasks.Select(item => item.Source.SourceName).Distinct(StringComparer.CurrentCultureIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase))
        {
            ConnectedSourceOptions.Add(source);
        }

        ConnectedProjectOptions.Clear();
        ConnectedProjectOptions.Add("All lists");
        foreach (var project in _allConnectedTasks.Select(item => item.Source.SourceProjectName).Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!).Distinct(StringComparer.CurrentCultureIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase))
        {
            ConnectedProjectOptions.Add(project);
        }

        ConnectedSourceFilterIndex = Math.Max(0, selectedSource is null ? 0 : ConnectedSourceOptions.IndexOf(selectedSource));
        ConnectedProjectFilterIndex = Math.Max(0, selectedProject is null ? 0 : ConnectedProjectOptions.IndexOf(selectedProject));
    }

    private Task ReloadSpacesAsync() => ReloadSpacesAsync(_currentSpaceId, commit: true);

    // Without commit, the caller shows the chosen space's list itself.
    private async Task ReloadSpacesAsync(string? selectedSpaceId, bool commit = false)
    {
        var spaces = await Task.Run(() => _store.GetSpacesAsync());
        _defaultSpaceId = spaces.FirstOrDefault()?.Id ?? SpaceIds.Default;
        LoadSpaceCollections(spaces);
        var shown = ShownSpaceFor(selectedSpaceId);
        if (commit) _currentSpaceId = shown.SpaceId;
        else LeaveMissingSpace(shown.SpaceId);
        OnPropertyChanged(nameof(ShownSpaceName));
        OnPropertyChanged(nameof(ShowsSpaceName));
        // A space the user has asked for and not yet seen stays in the picker, unless it has gone.
        var wanted = _asked is { } asked ? SpaceItems.FirstOrDefault(item => item.SpaceId == asked.SpaceId) : null;
        if (_asked is not null && wanted is null) CancelAskedList();
        SelectedSpace = wanted ?? shown;
        var savedSpaceId = SelectedSpace.SpaceId;
        await _preferencesStore.UpdateAsync(preferences => preferences with
        {
            SelectedSpaceId = savedSpaceId,
            HasSelectedSpace = true,
        });
    }

    // With one space the picker is hidden, so "All spaces" cannot be left shown with no way out of it:
    // adding a project needs a space. The only space stands in for it.
    private SpaceNavigationItemViewModel ShownSpaceFor(string? spaceId)
    {
        var item = SpaceItems.FirstOrDefault(candidate => candidate.SpaceId == spaceId) ?? SpaceItems[0];
        return item.Space is null && !HasSeveralSpaces &&
            SpaceItems.FirstOrDefault(candidate => candidate.Space is not null) is { } only
            ? only
            : item;
    }

    private void LoadSpaceCollections(IReadOnlyList<SpaceItem> spaces)
    {
        // Keep the selected ComboBox item alive during sync. Resetting the list
        // fires navigation/blur handlers even when its Space has not changed.
        if (SpaceItems.Count == 0) SpaceItems.Add(new SpaceNavigationItemViewModel(null));
        EditableSpaceItems.Clear();
        for (var index = 0; index < spaces.Count; index++)
        {
            var space = spaces[index];
            var item = SpaceItems.FirstOrDefault(candidate => candidate.SpaceId == space.Id);
            if (item is null)
            {
                item = new SpaceNavigationItemViewModel(space);
                SpaceItems.Insert(index + 1, item);
            }
            else
            {
                item.UpdateSpace(space);
                if (SpaceItems.IndexOf(item) != index + 1) SpaceItems.Move(SpaceItems.IndexOf(item), index + 1);
            }
            EditableSpaceItems.Add(item);
        }
        while (SpaceItems.Count > spaces.Count + 1) SpaceItems.RemoveAt(SpaceItems.Count - 1);
        OnPropertyChanged(nameof(HasSeveralSpaces));
        OnPropertyChanged(nameof(ShownSpaceName));
        OnPropertyChanged(nameof(ShowsSpaceName));
    }

    private void RebuildProjectItems()
    {
        ProjectSort = (_preferencesStore.Load().ProjectSortSettings?.GetValueOrDefault(ProjectSortSettings.SpaceKey(_currentSpaceId))
            ?? new ProjectSortSettings()).Normalize();
        OnPropertyChanged(nameof(ProjectSort));
        var selectedProjectId = SelectedProject?.Project.Id;
        var search = ProjectSearchText.Trim();
        var projects = _projects.Where(project => ProjectFilterIndex switch
        {
            1 => true,
            2 => project.IsCompleted,
            3 => project.EffectiveStatus == ProjectLifecycleStates.Archived,
            _ => project.IsActive,
        });
        if (search.Length > 0)
        {
            projects = projects.Where(project => project.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase));
        }
        if (_projectJump is { } jump && _projects.FirstOrDefault(project => project.Id == jump.ProjectId) is { } destination)
        {
            projects = projects.Where(project => project.Id != destination.Id).Append(destination);
        }

        var rows = ProjectSorting.Sort(projects, ProjectSort, _projectCounts)
            .Select(CreateProjectNavigationItem)
            .ToArray();
        if (rows.Length == ProjectItems.Count && rows.Zip(ProjectItems).All(pair =>
            pair.First.Project == pair.Second.Project && pair.First.CountText == pair.Second.CountText &&
            pair.First.StatusCounts == pair.Second.StatusCounts) &&
            (SelectedProject is null || ProjectItems.Contains(SelectedProject)))
            return;

        IsRebuildingProjects = true;
        try
        {
            ReconcileItems(ProjectItems, rows, item => item.Project.Id, (existing, updated) => existing.UpdateFrom(updated));
            ReconcileItems(_projectPaneRows, ProjectItems.Prepend<ProjectPaneRow>(NoProjectRow).Prepend(AllTasksRow), row => row, (existing, _) => existing);
            var selection = selectedProjectId is null ? null : ProjectItems.FirstOrDefault(item => item.Project.Id == selectedProjectId);
            // Suppress collection-induced null selections, but honor filtering out a project.
            if (selection is null)
            {
                if (selectedProjectId is not null)
                {
                    ClearProjectJump();
                    _collapsedTaskGroups.Clear();
                    if (SelectedNavigation?.Kind == TaskListKind.Open)
                        PageTitle = SelectedNavigation.PageTitle;
                }
                _selectedProject = null;
            }
            SelectedProject = selection;
            OnPropertyChanged(nameof(SelectedProjectPaneRow));
            OnPropertyChanged(nameof(SelectedProject));
            OnPropertyChanged(nameof(HasSelectedProject));
            OnPropertyChanged(nameof(IsGetStartedVisible));
        }
        finally { IsRebuildingProjects = false; }
    }

    private ProjectNavigationItemViewModel CreateProjectNavigationItem(ProjectItem project) =>
        new(project, _projectCounts.GetValueOrDefault(project.Id), _projectStatusCounts.GetValueOrDefault(project.Id));

    public bool IsRebuildingProjects { get; private set; }
    public ProjectSortSettings ProjectSort { get; private set; } = new();

    public Task SetProjectSortAsync(ProjectSortSettings settings) => RunBusyAsync(async () =>
    {
        var key = ProjectSortSettings.SpaceKey(_currentSpaceId);
        await _preferencesStore.UpdateAsync(preferences =>
        {
            var sorts = new Dictionary<string, ProjectSortSettings>(preferences.ProjectSortSettings ?? new(), StringComparer.Ordinal)
            { [key] = settings.Normalize() };
            return preferences with { ProjectSortSettings = sorts };
        });
        RebuildProjectItems();
    });

    private void UpdateNavigationCounts(TaskCountSummary counts)
    {
        foreach (var item in NavigationItems)
        {
            item.Count = item.Kind switch
            {
                TaskListKind.Inbox => counts.Inbox,
                TaskListKind.Today => counts.Today,
                TaskListKind.Calendar => counts.Calendar,
                TaskListKind.Overdue => counts.Overdue,
                TaskListKind.NextActions => counts.NextActions,
                TaskListKind.Waiting => counts.Waiting,
                TaskListKind.Someday => counts.Someday,
                TaskListKind.Open => counts.Open,
                TaskListKind.Completed => counts.Completed,
                _ => 0,
            };
        }
    }

    public IReadOnlyList<string> GetAddTaskLabelSuggestions() =>
        GetLabelSuggestions(_currentSpaceId ?? _defaultSpaceId).ToArray();

    private IEnumerable<string> GetLabelSuggestions(string spaceId) => _labels
        .Where(label => label.IsVisibleIn(spaceId))
        .Select(label => label.Name)
        .Where(name => !string.IsNullOrWhiteSpace(name))
        .Distinct(StringComparer.CurrentCultureIgnoreCase)
        .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase);

    private void LoadDetails(TaskItem? task)
    {
        ReconcileItems(LabelSuggestions, GetLabelSuggestions(task?.SpaceId ?? _currentSpaceId ?? _defaultSpaceId),
            name => name, (existing, _) => existing);
        _detailWorkflowDraftPreservesCompletion = false;
        _sourceDateMismatchAcknowledgementKey = TaskSourceDateChoice.ReadAcknowledgement(task?.LocalMetadataJson);
        DetailTitle = task?.Title ?? string.Empty;
        DetailNotes = task?.Notes ?? string.Empty;
        DetailReminder = task?.ReminderAt;
        LoadDetailSchedule(task);
        DetailRepeat.Load(task);
        DetailStatusIndex = StatusIndex(task?.Status ?? TaskItemStatus.Inbox);
        DetailPriorityIndex = Math.Clamp((task?.Priority ?? 2) - 1, 0, 3);
        DetailDate = TaskDetailEditPlanner.DisplayPlannedOn(task) is { } date
            ? ToLocalDateTimeOffset(date)
            : null;
        DetailDeadline = TaskDetailEditPlanner.DisplayDeadlineOn(task) is { } deadline
            ? ToLocalDateTimeOffset(deadline)
            : null;
        ReconcileItems(DetailLabelItems,
            task?.Labels.OrderBy(label => label.Name, StringComparer.CurrentCultureIgnoreCase).Select(label => label.Name) ?? [],
            name => name, (existing, _) => existing);
        SyncDetailLabels();
        // A filtered/archived project must never turn an unrelated edit into reassignment.
        if (task?.ProjectId is { } projectId && !ProjectOptions.Any(option => option.ProjectId == projectId))
        {
            var project = _projects.FirstOrDefault(item => item.Id == projectId)
                ?? new ProjectItem { Id = projectId, Name = projectId };
            ProjectOptions.Add(new ProjectOptionViewModel(project));
        }
        DetailProject = ProjectOptions.FirstOrDefault(option => option.ProjectId == task?.ProjectId)
            ?? ProjectOptions.FirstOrDefault();
        NotifySourceDateMismatchChanged();
    }

    private void SyncDetailLabels() => DetailLabels = string.Join(", ", DetailLabelItems);

    private void NotifyTaskMetadataChanged()
    {
        OnPropertyChanged(nameof(IsDetailTitleReadOnly));
        OnPropertyChanged(nameof(CanEditDetailDate));
        OnPropertyChanged(nameof(CanEditDetailDeadline));
        OnPropertyChanged(nameof(HasSourceTask));
        OnPropertyChanged(nameof(HasSourceDescription));
        OnPropertyChanged(nameof(HasKeptToDoNotes));
        OnPropertyChanged(nameof(HasLocalTaskMetadata));
        OnPropertyChanged(nameof(SourceTaskName));
        OnPropertyChanged(nameof(SourceTaskHeader));
        OnPropertyChanged(nameof(SourceTaskTitle));
        OnPropertyChanged(nameof(SourceTaskDescription));
        OnPropertyChanged(nameof(SourceTaskDescriptionHint));
        OnPropertyChanged(nameof(SourceTaskProject));
        OnPropertyChanged(nameof(SourceTaskDate));
        OnPropertyChanged(nameof(SourceTaskDeadline));
        OnPropertyChanged(nameof(SourceTaskPriority));
        OnPropertyChanged(nameof(SourceTaskCreated));
        OnPropertyChanged(nameof(SourceTaskRecurrence));
        OnPropertyChanged(nameof(LocalTaskCreated));
        OnPropertyChanged(nameof(LocalTaskUpdated));
    }

    private static string FormatPriority(int priority) => priority switch
    {
        1 => "Urgent",
        2 => "High",
        3 => "Normal",
        _ => "Low",
    };

    private static string FormatTaskDate(DateTimeOffset? date)
    {
        if (date is null)
        {
            return "No date";
        }

        var localDate = date.Value.LocalDateTime.Date;
        var today = DateTimeOffset.Now.Date;
        if (localDate == today)
        {
            return "Today";
        }

        if (localDate == today.AddDays(1))
        {
            return "Tomorrow";
        }

        return localDate.ToString("MMM d, yyyy", System.Globalization.CultureInfo.CurrentCulture);
    }

    private static string FormatTaskDateTime(DateTimeOffset date) =>
        date.LocalDateTime.ToString("MMM d, yyyy h:mm tt", System.Globalization.CultureInfo.CurrentCulture);

    private void NotifySourceDateMismatchChanged()
    {
        OnPropertyChanged(nameof(HasSourceDateMismatch));
        OnPropertyChanged(nameof(SourceDateMismatchTitle));
        OnPropertyChanged(nameof(SourceDateMismatchMessage));
        OnPropertyChanged(nameof(UseSourceDatesText));
    }

    private TaskSourceDateChoice.Presentation? BuildSourceDateMismatch(bool ignoreAcknowledgement = false) =>
        TaskSourceDateChoice.Describe(SelectedTask?.Task,
            DetailDate is null ? null : DateOnly.FromDateTime(DetailDate.Value.LocalDateTime),
            DetailDeadline is null ? null : DateOnly.FromDateTime(DetailDeadline.Value.LocalDateTime),
            SourceTaskName, _sourceDateMismatchAcknowledgementKey, ignoreAcknowledgement);

    private string BuildSourceDateMismatchKey()
    {
        var task = SelectedTask?.Task;
        DateOnly? localDate = DetailDate is null ? null : DateOnly.FromDateTime(DetailDate.Value.LocalDateTime);
        DateOnly? localDeadline = DetailDeadline is null ? null : DateOnly.FromDateTime(DetailDeadline.Value.LocalDateTime);
        var sourceDate = TaskDateValues.FromDateTimeOffset(task?.SourcePlannedMoment);
        var sourceDeadline = TaskDateValues.FromDateTimeOffset(task?.SourceDeadlineMoment);
        return TaskSourceDateChoice.CreateKey(task?.Id ?? string.Empty, localDate, sourceDate, localDeadline, sourceDeadline);
    }

    private IDisposable BeginDetailUpdate()
    {
        _detailUpdateDepth++;
        return new DetailUpdateScope(this);
    }

    private void MarkDetailEdited()
    {
        if (_detailUpdateDepth == 0)
        {
            _detailEditVersion++;
        }
    }

    private sealed class DetailUpdateScope(MainWindowViewModel owner) : IDisposable
    {
        private MainWindowViewModel? _owner = owner;

        public void Dispose()
        {
            if (_owner is null)
            {
                return;
            }

            _owner._detailUpdateDepth--;
            _owner = null;
        }
    }

    private TaskItemStatus DefaultStatus() => SelectedNavigation?.Kind switch
    {
        TaskListKind.NextActions => TaskItemStatus.Next,
        TaskListKind.Waiting => TaskItemStatus.Waiting,
        TaskListKind.Someday => TaskItemStatus.Someday,
        _ => TaskItemStatus.Inbox,
    };

    private static int StatusIndex(TaskItemStatus status) => status switch
    {
        TaskItemStatus.Next => 1,
        TaskItemStatus.Waiting => 2,
        TaskItemStatus.Someday => 3,
        TaskItemStatus.Completed => 4,
        TaskItemStatus.None => 5,
        _ => 0,
    };

    private static TaskItemStatus StatusFromIndex(int index) => index switch
    {
        1 => TaskItemStatus.Next,
        2 => TaskItemStatus.Waiting,
        3 => TaskItemStatus.Someday,
        4 => TaskItemStatus.Completed,
        5 => TaskItemStatus.None,
        _ => TaskItemStatus.Inbox,
    };

    private static string SubtitleFor(TaskListKind kind) => kind switch
    {
        TaskListKind.Inbox => "Inbox status, no project",
        TaskListKind.Today => "Everything that needs your attention today.",
        TaskListKind.Calendar => "Open tasks with dates and deadlines.",
        TaskListKind.Overdue => "Open tasks whose dates have passed.",
        TaskListKind.NextActions => "Clear, available next steps.",
        TaskListKind.Waiting => "Things you are waiting on.",
        TaskListKind.Someday => "Ideas and possibilities for later.",
        TaskListKind.Open => "All open tasks in this space.",
        TaskListKind.NoProject => "Open tasks without a project.",
        TaskListKind.Completed => "A record of finished work.",
        TaskListKind.Deleted => "Restore tasks or delete them permanently.",
        _ => "Capture first. Organize when it helps.",
    };

    private static string[] SplitLabelNames(string labelsText) =>
        labelsText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private IReadOnlyList<LabelItem> ResolveLabels(IEnumerable<string> labelNames, string spaceId, IReadOnlyList<LabelItem>? existingLabels)
    {
        return labelNames
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .Select(name => existingLabels?.FirstOrDefault(label =>
                    string.Equals(label.Name, name, StringComparison.CurrentCultureIgnoreCase))
                ?? _labels.FirstOrDefault(label =>
                    label.IsVisibleIn(spaceId) && string.Equals(label.Name, name, StringComparison.CurrentCultureIgnoreCase))
                ?? new LabelItem
                {
                    Id = $"label_{Guid.NewGuid():N}",
                    IntegrationId = IntegrationIds.Local,
                    SpaceId = spaceId,
                    Name = name,
                    CreatedAt = DateTimeOffset.UtcNow,
                })
            .ToList();
    }

    private static TaskSortMode SortModeFromIndex(int index) => index switch
    {
        1 => TaskSortMode.Date,
        2 => TaskSortMode.CreatedNewest,
        3 => TaskSortMode.Title,
        4 => TaskSortMode.Project,
        _ => TaskSortMode.PriorityThenDate,
    };

    // The window wraps row updates so a half-reconciled selection is not acted on.
    internal Action<Action> PublishTaskRows { get; set; } = update => update();

    // The window clears the row selection first: the rows it keeps are about to show other tasks.
    internal Action<Action> ReplaceTaskRows { get; set; } = update => update();

    private void ReplaceRows(IReadOnlyList<TaskListItemViewModel> rows, IReadOnlyList<ProjectItem> projects) => ReplaceTaskRows(() =>
    {
        _taskRows.ReplaceAll(rows);
        _entryRows.Rebind(EnumerateTaskEntries(projects).ToArray(), (row, next) => row.Become(next));
    });

    private void BuildTaskEntries(IReadOnlyList<ProjectItem> projects) => PublishTaskRows(() =>
        ReconcileItems(TaskEntries, EnumerateTaskEntries(projects),
            entry => (entry.GroupKey, entry.Task?.Task.Id), (existing, updated) => existing.UpdateFrom(updated)));

    private IEnumerable<TaskListEntryViewModel> EnumerateTaskEntries(IReadOnlyList<ProjectItem> projects)
    {
        var groupMode = GroupModeFromIndex(GroupIndex);
        if (groupMode == TaskGroupMode.None)
        {
            foreach (var task in Tasks)
            {
                yield return TaskListEntryViewModel.Item(task);
            }
            yield break;
        }

        var projectById = projects.ToDictionary(project => project.Id, StringComparer.Ordinal);
        var groups = new Dictionary<string, (TaskGroupAssignment Assignment, List<TaskListItemViewModel> Tasks)>(StringComparer.Ordinal);
        foreach (var task in Tasks)
        {
            projectById.TryGetValue(task.Task.ProjectId ?? string.Empty, out var project);
            foreach (var assignment in TaskGroupBuilder.GetAssignments(task.Task, project, groupMode))
            {
                if (!groups.TryGetValue(assignment.Key, out var group))
                {
                    group = (assignment, []);
                    groups.Add(assignment.Key, group);
                }
                group.Tasks.Add(task);
            }
        }

        // A project's own list grouped by project would only repeat the page title above its tasks.
        if (groupMode == TaskGroupMode.Project && SelectedProject is not null && groups.Count == 1)
        {
            foreach (var task in groups.Values.First().Tasks)
            {
                yield return TaskListEntryViewModel.Item(task);
            }
            yield break;
        }

        foreach (var group in groups.Values.OrderBy(group => group.Assignment.SortKey, StringComparer.Ordinal).ThenBy(group => group.Assignment.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            var isExpanded = !_collapsedTaskGroups.Contains(group.Assignment.Key);
            yield return TaskListEntryViewModel.Header(group.Assignment.Key, group.Assignment.Title, group.Tasks.Count, isExpanded);
            if (!isExpanded)
            {
                continue;
            }

            foreach (var task in group.Tasks)
            {
                yield return TaskListEntryViewModel.Item(task, group.Assignment.Key);
            }
        }
    }

    internal static void ReconcileItems<T, TKey>(
        ObservableCollection<T> current,
        IEnumerable<T> desired,
        Func<T, TKey> key,
        Func<T, T, T> update)
        where T : class
        where TKey : notnull
    {
        var next = desired.ToArray();
        var keys = next.Select(key).ToHashSet();
        for (var index = current.Count - 1; index >= 0; index--)
        {
            if (!keys.Contains(key(current[index]))) current.RemoveAt(index);
        }

        var existing = current.ToDictionary(key);
        for (var index = 0; index < next.Length; index++)
        {
            var item = next[index];
            if (!existing.TryGetValue(key(item), out var previous))
            {
                current.Insert(index, item);
                continue;
            }

            if (!ReferenceEquals(current[index], previous)) current.Move(current.IndexOf(previous), index);
            var updated = update(previous, item);
            if (!ReferenceEquals(previous, updated)) current[index] = updated;
        }
    }

    private static TaskGroupMode GroupModeFromIndex(int index) => index switch
    {
        1 => TaskGroupMode.Date,
        2 => TaskGroupMode.Project,
        3 => TaskGroupMode.Status,
        4 => TaskGroupMode.Priority,
        5 => TaskGroupMode.Label,
        6 => TaskGroupMode.Source,
        7 => TaskGroupMode.Repeating,
        8 => TaskGroupMode.CreatedDate,
        9 => TaskGroupMode.CompletedDate,
        _ => TaskGroupMode.None,
    };

    private static DateTimeOffset ToLocalDateTimeOffset(DateOnly date)
    {
        var value = date.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(value, TimeZoneInfo.Local.GetUtcOffset(value));
    }

    private static DateTimeOffset? ToLocalDateTimeOffset(DateTime? date)
    {
        if (date is null)
        {
            return null;
        }

        var value = DateTime.SpecifyKind(date.Value.Date, DateTimeKind.Unspecified);
        return new DateTimeOffset(value, TimeZoneInfo.Local.GetUtcOffset(value));
    }

    private const string TaskRefreshedMessage = "This task was updated elsewhere. The view has been refreshed.";

    private async Task<bool> RunBusyAsync(Func<Task> action, bool rethrow = false, bool reportError = true, bool showBusy = true)
    {
        await _operationGate.WaitAsync();
        if (showBusy)
        {
            IsBusy = true;
        }
        try
        {
            await action();
            return true;
        }
        catch (TaskConflictException exception)
        {
            await RefreshAsyncCore(SelectedTask?.Task.Id, preserveEditor: true, discardEditorTaskId: exception.TaskId);
            if (SelectedTask?.Task.Id == exception.TaskId)
            {
                using var detailUpdate = BeginDetailUpdate();
                LoadDetails(SelectedTask.Task);
            }
            StatusMessage = TaskRefreshedMessage;
            return false;
        }
        catch (Exception exception)
        {
            if (reportError)
            {
                ReportProblem(exception, "That didn't work. Try again.");
            }
            if (rethrow)
            {
                throw;
            }
            return false;
        }
        finally
        {
            if (showBusy)
            {
                IsBusy = false;
            }
            _operationGate.Release();
        }
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public void ReportProblem(Exception exception, string fallback)
    {
        var error = PlainError.From(exception, fallback);
        SetPersistentStatusMessage(error.Text);
        StatusDetail = error.Detail;
    }

    private void SetPersistentStatusMessage(string message, bool fromSync = false)
    {
        StatusMessage = message;
        _isSyncError = fromSync;
        IsStatusMessagePersistent = true;
    }
}
