using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.Sync;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

public sealed class DesktopTodoistRoutingRuleTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "openza-tasks-desktop-routing-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Saving_label_rule_populates_settings_and_routes_matching_tasks()
    {
        var store = await CreateStoreAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_work", Name = "Work" });
        await store.UpsertProjectAsync(new ProjectItem
        {
            Id = "todoist_project_processed",
            ExternalId = "processed",
            IntegrationId = IntegrationIds.Todoist,
            Name = "Processed",
        });
        await store.UpsertLabelAsync(new LabelItem
        {
            Id = "todoist_label_work",
            ExternalId = "work",
            IntegrationId = IntegrationIds.Todoist,
            Name = "work",
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());

        await viewModel.RefreshTodoistRoutingRulesAsync();
        await viewModel.SaveTodoistRoutingRuleAsync(new TodoistRoutingRuleDraft(
            null,
            "@work",
            "space_work",
            "processed"));

        var route = Assert.Single(await store.GetSyncRoutesAsync());
        var settings = TodoistRoutingRuleCodec.Read(route.SettingsJson);
        var savedRule = Assert.Single(settings.LabelRoutes);
        var displayedRule = Assert.Single(viewModel.TodoistRoutingRules);
        var routeMatch = ProviderSourceRoutingPolicy
            .FromRoutes([route], "todoist_default", IntegrationIds.Todoist)
            .Match(new TaskItem
            {
                Labels = [new LabelItem { Name = "WORK" }],
            });

        Assert.True(route.IsEnabled);
        Assert.Equal("work", savedRule.Label);
        Assert.Equal("space_work", routeMatch.SpaceId);
        Assert.Equal("processed", routeMatch.PostImportAction?.MoveToProjectId);
        Assert.Equal("@work", displayedRule.LabelText);
        Assert.Equal("Send to Work, then move in Todoist to Processed", displayedRule.SummaryText);
        Assert.Contains(viewModel.TodoistRoutingLabelChoices, choice => choice.Id == "work");
        Assert.Contains(viewModel.TodoistRoutingProjectChoices, choice => choice.Id == "processed");
    }

    [Fact]
    public async Task Unlabeled_rule_can_be_edited_then_deleted_without_leaving_route_enabled()
    {
        var store = await CreateStoreAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_personal", Name = "Personal" });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());

        await viewModel.SaveTodoistRoutingRuleAsync(new TodoistRoutingRuleDraft(
            null,
            string.Empty,
            "space_personal",
            null,
            MatchNoLabels: true));

        var displayedRule = Assert.Single(viewModel.TodoistRoutingRules);
        Assert.Equal("No Todoist labels", displayedRule.LabelText);
        Assert.False(viewModel.HasNoTodoistRoutingRules);

        await viewModel.DeleteTodoistRoutingRuleAsync(displayedRule.Id);

        var route = Assert.Single(await store.GetSyncRoutesAsync());
        var settings = TodoistRoutingRuleCodec.Read(route.SettingsJson);
        Assert.False(route.IsEnabled);
        Assert.Empty(settings.LabelRoutes);
        Assert.Null(settings.UnlabeledRoute);
        Assert.Empty(viewModel.TodoistRoutingRules);
        Assert.True(viewModel.HasNoTodoistRoutingRules);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Adopting_matching_Todoist_task_applies_post_import_filing_immediately(bool repeating)
    {
        var store = await CreateStoreAsync();
        var credentials = new InMemoryCredentialStore();
        await credentials.SaveAsync("todoist-token", "test-token");
        var provider = new RecordingMoveProvider();
        var viewModel = new MainWindowViewModel(store, credentials, (_, _) => provider);
        await viewModel.SaveTodoistRoutingRuleAsync(new TodoistRoutingRuleDraft(
            null,
            string.Empty,
            SpaceIds.Default,
            "processed",
            MatchNoLabels: true));
        var source = CreateTodoistSource();
        await store.UpsertProviderSourceItemAsync(repeating
            ? source with { PlannedOn = new DateOnly(2026, 7, 9), RecurrenceRule = "every day" }
            : source);
        await viewModel.LoadConnectedTasksAsync();

        Assert.Empty(provider.Moves);
        await viewModel.AdoptConnectedTaskAsync(Assert.Single(viewModel.FilteredConnectedTasks));

        Assert.Equal(("todoist-task", "processed"), Assert.Single(provider.Moves));
        Assert.Contains("filed in Todoist", viewModel.StatusMessage);
        Assert.False(viewModel.IsStatusMessagePersistent);
    }

    [Fact]
    public async Task Todoist_post_import_filing_failure_remains_visible_until_dismissed()
    {
        var store = await CreateStoreAsync();
        var credentials = new InMemoryCredentialStore();
        await credentials.SaveAsync("todoist-token", "test-token");
        var viewModel = new MainWindowViewModel(store, credentials, (_, _) => new FailingMoveProvider());
        await viewModel.SaveTodoistRoutingRuleAsync(new TodoistRoutingRuleDraft(
            null,
            string.Empty,
            SpaceIds.Default,
            "processed",
            MatchNoLabels: true));
        await store.UpsertProviderSourceItemAsync(CreateTodoistSource());
        await viewModel.LoadConnectedTasksAsync();

        await viewModel.AdoptConnectedTaskAsync(Assert.Single(viewModel.FilteredConnectedTasks));

        Assert.Contains("Todoist filing failed", viewModel.StatusMessage);
        Assert.True(viewModel.IsStatusMessagePersistent);

        viewModel.DismissStatusMessage();

        Assert.Empty(viewModel.StatusMessage);
        Assert.False(viewModel.IsStatusMessagePersistent);
    }

    [Fact]
    public async Task Connected_task_intake_exposes_waiting_count_and_summary_without_review_click()
    {
        var store = await CreateStoreAsync();
        await store.UpsertProviderSourceItemAsync(CreateTodoistSource());
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());

        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Inbox));
        await viewModel.LoadConnectedTasksAsync();

        Assert.True(viewModel.HasConnectedTasks);
        Assert.Equal(1, viewModel.ConnectedTaskCount);
        Assert.Equal(1, viewModel.WaitingConnectedTaskCount);
        Assert.Equal(0, viewModel.SkippedConnectedTaskCount);
        Assert.Equal("1 task is waiting. Add it to Inbox first, then clarify it like any other task.", viewModel.ConnectedTasksSummary);
        Assert.Equal("Clarify captured tasks here, or review tasks waiting from connected apps.", viewModel.EmptyStateMessage);
        Assert.Single(viewModel.FilteredConnectedTasks);
    }

    [Fact]
    public async Task Connected_task_intake_keeps_skipped_items_recoverable_when_none_are_waiting()
    {
        var store = await CreateStoreAsync();
        await store.UpsertProviderSourceItemAsync(CreateTodoistSource());
        Assert.True(await store.SkipProviderSourceItemAsync("source-todoist-task"));
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Inbox));

        await viewModel.LoadConnectedTasksAsync();

        var skipped = Assert.Single(viewModel.FilteredConnectedTasks);
        Assert.Equal(0, viewModel.WaitingConnectedTaskCount);
        Assert.Equal(1, viewModel.SkippedConnectedTaskCount);
        Assert.False(viewModel.CanAddAllConnectedTasks);
        Assert.Equal("Unskip", skipped.PrimaryActionText);
        Assert.Equal("Skipped", skipped.SecondaryActionText);
        Assert.False(skipped.CanSkip);
    }

    [Fact]
    public async Task Add_all_connected_tasks_ignores_display_filters_and_refreshes_the_intake()
    {
        var store = await CreateStoreAsync();
        await store.UpsertProviderSourceItemAsync(CreateTodoistSource() with { SourceProjectName = "Inbox" });
        await store.UpsertProviderSourceItemAsync(CreateTodoistSource() with
        {
            Id = "source-second",
            ExternalId = "todoist-second",
            ProviderTaskId = "todoist-second",
            Title = "Second Todoist task",
            SourceProjectId = "work",
            SourceProjectName = "Work",
        });
        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.LoadConnectedTasksAsync();
        viewModel.ConnectedProjectFilterIndex = viewModel.ConnectedProjectOptions.IndexOf("Work");
        viewModel.ApplyConnectedFilters();
        Assert.Single(viewModel.FilteredConnectedTasks);
        Assert.Equal("Add all 2 to Inbox", viewModel.AddAllConnectedTasksText);

        await viewModel.AdoptAllConnectedTasksAsync();

        Assert.Equal(2, (await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All })).Count);
        Assert.Equal(0, viewModel.WaitingConnectedTaskCount);
        Assert.Empty(viewModel.FilteredConnectedTasks);
    }

    [Fact]
    public async Task Add_all_adopts_a_repeating_parent_before_its_earlier_listed_child_across_batches()
    {
        var store = await CreateStoreAsync();
        await store.UpsertSpaceAsync(new SpaceItem { Id = "space_work", Name = "Work" });
        var parent = CreateTodoistSource() with
        {
            Title = "Repeating parent",
            PlannedOn = new DateOnly(2026, 7, 9),
            RecurrenceRule = "every day",
            SuggestedSpaceId = "space_work",
            LastSeenAt = DateTimeOffset.UnixEpoch,
        };
        var child = CreateTodoistSource() with
        {
            Id = "source-child",
            ExternalId = "todoist-child",
            ProviderTaskId = "todoist-child",
            Title = "Child",
            ParentExternalId = parent.ExternalId,
            LastSeenAt = parent.LastSeenAt.AddSeconds(1),
        };
        await store.UpsertProviderSourceItemAsync(parent);
        await store.UpsertProviderSourceItemAsync(child);
        for (var index = 0; index < 19; index++)
        {
            await store.UpsertProviderSourceItemAsync(CreateTodoistSource() with
            {
                Id = $"source-filler-{index}",
                ExternalId = $"todoist-filler-{index}",
                ProviderTaskId = $"todoist-filler-{index}",
                LastSeenAt = child.LastSeenAt,
            });
        }

        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore());
        await viewModel.SelectSpaceAsync(new SpaceNavigationItemViewModel(null));
        Assert.Equal(21, viewModel.WaitingConnectedTaskCount);
        Assert.Equal(parent.Id, viewModel.FilteredConnectedTasks.Last().Source.Id);

        await viewModel.AdoptAllConnectedTasksAsync();
        await store.UpsertProviderSourceItemAsync(parent);
        await store.UpsertProviderSourceItemAsync(child);

        var tasks = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All, IncludeSubtasks = true });
        var addedParent = Assert.Single(tasks, task => task.SourceExternalId == parent.ExternalId);
        var addedChild = Assert.Single(tasks, task => task.SourceExternalId == child.ExternalId);
        Assert.Equal(addedParent.Id, addedChild.ParentId);
        Assert.Equal("space_work", addedChild.SpaceId);
        Assert.Equal(0, viewModel.WaitingConnectedTaskCount);
    }

    [Fact]
    public async Task Stopping_bulk_Microsoft_intake_keeps_committed_tasks_and_can_resume()
    {
        var store = await CreateStoreAsync();
        for (var index = 0; index < 45; index++)
        {
            await store.UpsertProviderSourceItemAsync(CreateTodoistSource() with
            {
                Id = $"ms-source-{index}",
                IntegrationId = IntegrationIds.MicrosoftToDo,
                ProviderConnectionId = "mstodo_default",
                ExternalId = $"ms-task-{index}",
                ProviderTaskId = $"ms-task-{index}",
                Title = $"Microsoft task {index}",
            });
        }

        var viewModel = new MainWindowViewModel(store, new InMemoryCredentialStore(), (_, _) =>
            throw new InvalidOperationException("Microsoft tasks must not be filed in Todoist."));
        await viewModel.LoadConnectedTasksAsync();
        var progress = viewModel.ConnectedAdoptionProgress;
        var values = new List<int>();
        void RecordProgress(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(BatchProgressViewModel.Completed))
            {
                values.Add(progress.Completed);
                Assert.False(viewModel.CanAddAllConnectedTasks);
                if (progress.Completed > 0)
                {
                    progress.Stop();
                }
            }
        }
        progress.PropertyChanged += RecordProgress;

        await viewModel.AdoptAllConnectedTasksAsync();

        Assert.Equal(45, progress.Total);
        Assert.Equal(new[] { 0, progress.Completed }, values);
        Assert.InRange(progress.Completed, 1, 44);
        Assert.Equal(progress.Completed, (await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All })).Count);
        Assert.Equal(45 - progress.Completed, viewModel.WaitingConnectedTaskCount);
        Assert.Equal($"Stopped · Added {progress.Completed} tasks", viewModel.ConnectedAdoptionSummary);
        Assert.True(viewModel.CanAddAllConnectedTasks);
        Assert.False(progress.IsRunning);

        progress.PropertyChanged -= RecordProgress;
        await viewModel.AdoptAllConnectedTasksAsync();

        Assert.Equal(progress.Total, progress.Completed);
        Assert.Equal(45, (await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All })).Count);
        Assert.Equal(0, viewModel.WaitingConnectedTaskCount);
        Assert.Empty(viewModel.ConnectedAdoptionFailures);
    }

    [Fact]
    public async Task Bulk_Todoist_filing_is_bounded_and_lists_the_failed_move_without_losing_the_task()
    {
        var threeRequestsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRequests = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var client = new HttpClient(new MoveHandler(async (request, token) =>
        {
            if (Interlocked.Increment(ref calls) == 3)
            {
                threeRequestsStarted.SetResult();
            }

            await releaseRequests.Task.WaitAsync(token);
            return new HttpResponseMessage(request.RequestUri!.AbsolutePath.EndsWith("/todoist-0/move", StringComparison.Ordinal)
                ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
        }));
        var (store, viewModel) = await CreateBulkTodoistIntakeAsync(client, total: 8);

        var adoption = viewModel.AdoptAllConnectedTasksAsync();
        try
        {
            await threeRequestsStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(3, Volatile.Read(ref calls));
            Assert.False(viewModel.CanAddAllConnectedTasks);
            await viewModel.AdoptAllConnectedTasksAsync();
        }
        finally
        {
            releaseRequests.TrySetResult();
            await adoption;
        }

        Assert.Equal(8, calls);
        Assert.Equal(8, (await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All })).Count);
        Assert.Equal("Added 8 tasks · 1 Todoist filing action failed", viewModel.ConnectedAdoptionSummary);
        Assert.Contains("Todoist task 0:", Assert.Single(viewModel.ConnectedAdoptionFailures));
    }

    [Fact]
    public async Task Bulk_add_preserves_another_Inbox_task_editor_and_its_queued_save()
    {
        var filingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFiling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new MoveHandler(async (_, token) =>
        {
            filingStarted.TrySetResult();
            await releaseFiling.Task.WaitAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var (store, viewModel) = await CreateBulkTodoistIntakeAsync(client, total: 1);
        await store.UpsertTaskAsync(new TaskItem { Id = "existing", Title = "Existing task", WorkflowStatus = TaskWorkflowStatus.Inbox });
        await viewModel.SelectNavigationAsync(viewModel.NavigationItems.Single(item => item.Kind == TaskListKind.Inbox));

        var adoption = viewModel.AdoptAllConnectedTasksAsync();
        Task<bool>? save = null;
        try
        {
            await filingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await viewModel.SelectTaskAsync(viewModel.Tasks.Single(task => task.Task.Id == "existing"));
            viewModel.DetailTitle = "Edited during bulk add";
            save = viewModel.SaveSelectedAsync();
            Assert.False(save.IsCompleted);
        }
        finally
        {
            releaseFiling.TrySetResult();
            await adoption;
        }

        Assert.True(await save!);
        Assert.Equal("Edited during bulk add", (await store.GetTaskAsync("existing"))!.Title);
        Assert.Equal("existing", viewModel.SelectedTask?.Task.Id);
    }

    [Fact]
    public async Task Stopping_bulk_add_finishes_filing_only_the_committed_Todoist_batch()
    {
        var filingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFiling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var filed = new ConcurrentBag<string>();
        using var client = new HttpClient(new MoveHandler(async (request, token) =>
        {
            filingStarted.TrySetResult();
            await releaseFiling.Task.WaitAsync(token);
            filed.Add(request.RequestUri!.Segments[^2].TrimEnd('/'));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var (store, viewModel) = await CreateBulkTodoistIntakeAsync(client, total: 25);

        var adoption = viewModel.AdoptAllConnectedTasksAsync();
        try
        {
            await filingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            viewModel.ConnectedAdoptionProgress.Stop();
        }
        finally
        {
            releaseFiling.TrySetResult();
            await adoption;
        }

        var committed = await store.GetTasksAsync(new TaskQuery { Kind = TaskListKind.All });
        Assert.NotEmpty(committed);
        Assert.True(committed.Count < 25);
        Assert.Equal(committed.Select(task => task.SourceProviderTaskId).Order(), filed.Order());
        Assert.Equal(25 - committed.Count, viewModel.WaitingConnectedTaskCount);
        Assert.Equal($"Stopped · Added {committed.Count} tasks", viewModel.ConnectedAdoptionSummary);
        Assert.Empty(viewModel.ConnectedAdoptionFailures);
    }

    [Fact]
    public async Task Bulk_Todoist_filing_retries_HTTP_429_after_the_provider_delay()
    {
        var attempts = new ConcurrentQueue<long>();
        using var client = new HttpClient(new MoveHandler((_, _) =>
        {
            attempts.Enqueue(Stopwatch.GetTimestamp());
            if (attempts.Count == 1)
            {
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
                return Task.FromResult(response);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));
        var (_, viewModel) = await CreateBulkTodoistIntakeAsync(client, total: 1);

        await viewModel.AdoptAllConnectedTasksAsync();

        var ticks = attempts.ToArray();
        Assert.Equal(2, ticks.Length);
        Assert.True(Stopwatch.GetElapsedTime(ticks[0], ticks[1]) >= TimeSpan.FromMilliseconds(1950));
        Assert.Equal("Added 1 task", viewModel.ConnectedAdoptionSummary);
        Assert.Empty(viewModel.ConnectedAdoptionFailures);
    }

    private async Task<(SqliteTaskStore Store, MainWindowViewModel ViewModel)> CreateBulkTodoistIntakeAsync(HttpClient client, int total)
    {
        var store = await CreateStoreAsync();
        var credentials = new InMemoryCredentialStore();
        await credentials.SaveAsync("todoist-token", "test-token");
        var viewModel = new MainWindowViewModel(store, credentials, (token, connectionId) => new TodoistProvider(client, token, connectionId));
        await viewModel.SaveTodoistRoutingRuleAsync(new TodoistRoutingRuleDraft(
            null, string.Empty, SpaceIds.Default, "processed", MatchNoLabels: true));
        for (var index = 0; index < total; index++)
        {
            await store.UpsertProviderSourceItemAsync(CreateTodoistSource() with
            {
                Id = $"source-{index}",
                ExternalId = $"todoist-{index}",
                ProviderTaskId = $"todoist-{index}",
                Title = $"Todoist task {index}",
            });
        }
        await viewModel.LoadConnectedTasksAsync();
        return (store, viewModel);
    }

    private sealed class MoveHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private static ProviderSourceItem CreateTodoistSource() => new()
    {
        Id = "source-todoist-task",
        IntegrationId = IntegrationIds.Todoist,
        ProviderConnectionId = "todoist_default",
        ExternalId = "todoist-task",
        ProviderTaskId = "todoist-task",
        Title = "Todoist task",
        SourceProjectId = "inbox",
        SuggestedSpaceId = SpaceIds.Default,
        SnapshotJson = "{}",
    };

    private sealed class RecordingMoveProvider : ITaskProjectMoveProvider
    {
        public List<(string TaskId, string ProjectId)> Moves { get; } = [];
        public string IntegrationId => IntegrationIds.Todoist;
        public string ProviderConnectionId => "todoist_default";

        public Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProviderSnapshot([], [], []));

        public Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task MoveTaskAsync(string taskId, string projectId, CancellationToken cancellationToken = default)
        {
            Moves.Add((taskId, projectId));
            return Task.CompletedTask;
        }
    }

    private sealed class FailingMoveProvider : ITaskProjectMoveProvider
    {
        public string IntegrationId => IntegrationIds.Todoist;
        public string ProviderConnectionId => "todoist_default";

        public Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProviderSnapshot([], [], []));

        public Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task MoveTaskAsync(string taskId, string projectId, CancellationToken cancellationToken = default) =>
            Task.FromException(new InvalidOperationException("Todoist rejected the move"));
    }

    private async Task<SqliteTaskStore> CreateStoreAsync()
    {
        Directory.CreateDirectory(_directory);
        var store = new SqliteTaskStore(Path.Combine(_directory, "tasks.db"));
        await store.InitializeAsync();
        return store;
    }

    public void Dispose() => TestDirectory.Delete(_directory);
}
