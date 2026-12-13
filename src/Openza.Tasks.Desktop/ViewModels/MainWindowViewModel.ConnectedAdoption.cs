using System.Collections.Concurrent;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Desktop.Services;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int ConnectedAdoptionBatchSize = 20;
    private string _connectedAdoptionSummary = string.Empty;
    private IReadOnlyList<string> _connectedAdoptionFailures = [];

    public BatchProgressViewModel ConnectedAdoptionProgress { get; } = new();
    public string ConnectedAdoptionSummary => _connectedAdoptionSummary;
    public IReadOnlyList<string> ConnectedAdoptionFailures => _connectedAdoptionFailures;
    public bool HasConnectedAdoptionSummary => _connectedAdoptionSummary.Length > 0;
    public bool HasConnectedAdoptionFailures => _connectedAdoptionFailures.Count > 0;
    public bool HasConnectedPaneContent => HasConnectedTasks || ConnectedAdoptionProgress.IsRunning || HasConnectedAdoptionSummary;

    public async Task AdoptAllConnectedTasksAsync()
    {
        var sources = _allConnectedTasks.Select(item => item.Source)
            .Where(source => !source.IsSkipped)
            .OrderBy(source => !string.IsNullOrWhiteSpace(source.ParentExternalId))
            .ToArray();
        if (!ConnectedAdoptionProgress.TryStart(sources.Length, out var cancellationToken))
        {
            return;
        }

        OnPropertyChanged(nameof(CanAddAllConnectedTasks));
        SetConnectedAdoptionSummary(string.Empty, []);
        var currentSpaceId = _currentSpaceId;
        var defaultSpaceId = _defaultSpaceId;
        try
        {
            await RunBusyAsync(async () =>
            {
                var adoptedCount = 0;
                var unavailableCount = 0;
                string? lastTaskId = null;
                string? adoptionError = null;
                var filingFailures = new ConcurrentQueue<string>();
                var throttle = new TodoistFilingThrottle();
                var credential = new Lazy<Task<string?>>(() => _credentials.GetAsync(TodoistTokenKey));
                try
                {
                    var routes = sources.Any(source => source.IntegrationId == IntegrationIds.Todoist)
                        ? await Task.Run(() => _store.GetSyncRoutesAsync(cancellationToken), cancellationToken)
                        : [];

                    await AdoptConnectedBatchesAsync(sources, cancellationToken, async batch =>
                    {
                        var requests = batch.Select(source =>
                            (source.Id, currentSpaceId ?? source.SuggestedSpaceId ?? defaultSpaceId)).ToArray();
                        var results = await Task.Run(
                            () => _store.AdoptProviderSourceItemsAsync(requests, cancellationToken), cancellationToken);

                        var adopted = batch.Where((_, index) => results[index] is not null).ToArray();
                        adoptedCount += adopted.Length;
                        unavailableCount += batch.Length - adopted.Length;
                        lastTaskId = results.LastOrDefault(task => task is not null)?.Id ?? lastTaskId;
                        ConnectedAdoptionProgress.Advance(batch.Length);

                        await Parallel.ForEachAsync(adopted.Where(source => source.IntegrationId == IntegrationIds.Todoist),
                            new ParallelOptions
                            {
                                MaxDegreeOfParallelism = TodoistFilingThrottle.Concurrency,
                            },
                            async (source, token) =>
                            {
                                var filing = await TryApplyTodoistPostImportFilingAsync(source, routes, credential, throttle, token);
                                if (filing.Error.Length > 0)
                                {
                                    filingFailures.Enqueue($"{source.Title}: {filing.Error}");
                                }
                            });
                    });
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
                catch (Exception exception)
                {
                    adoptionError = $"Could not continue adding tasks: {exception.Message}";
                }

                var taskCount = adoptedCount == 1 ? "1 task" : $"{adoptedCount} tasks";
                var summary = cancellationToken.IsCancellationRequested ? $"Stopped · Added {taskCount}" : $"Added {taskCount}";
                if (unavailableCount > 0)
                {
                    summary += $" · {unavailableCount} no longer available";
                }
                var failures = filingFailures.ToList();
                if (failures.Count > 0)
                {
                    summary += failures.Count == 1
                        ? " · 1 Todoist filing action failed"
                        : $" · {failures.Count} Todoist filing actions failed";
                }
                if (adoptionError is not null)
                {
                    summary += " · Adding could not finish";
                    failures.Add(adoptionError);
                }
                SetConnectedAdoptionSummary(summary, failures);
                await LoadConnectedTasksCoreAsync();
                await RefreshAsyncCore(SelectedTask?.Task.Id ?? lastTaskId, preserveEditor: true);
            }, showBusy: false);
        }
        finally
        {
            ConnectedAdoptionProgress.Finish();
            OnPropertyChanged(nameof(CanAddAllConnectedTasks));
            OnPropertyChanged(nameof(ShowAddAllConnectedTasks));
            OnPropertyChanged(nameof(AddAllConnectedTasksText));
        }
    }

    private static async Task AdoptConnectedBatchesAsync<T>(
        IReadOnlyList<T> sources, CancellationToken cancellationToken,
        Func<T[], Task> adoptBatch)
    {
        foreach (var batch in sources.Chunk(ConnectedAdoptionBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await adoptBatch(batch);
        }
    }

    private void SetConnectedAdoptionSummary(string summary, IReadOnlyList<string> failures)
    {
        _connectedAdoptionSummary = summary;
        _connectedAdoptionFailures = failures;
        OnPropertyChanged(nameof(ConnectedAdoptionSummary));
        OnPropertyChanged(nameof(ConnectedAdoptionFailures));
        OnPropertyChanged(nameof(HasConnectedAdoptionSummary));
        OnPropertyChanged(nameof(HasConnectedAdoptionFailures));
    }
}
