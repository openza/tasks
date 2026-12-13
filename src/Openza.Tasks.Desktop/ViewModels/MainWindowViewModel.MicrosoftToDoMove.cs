using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels;

public sealed record MicrosoftToDoMoveOptions(
    string AccountId,
    IReadOnlyList<ProjectItem> Lists,
    IReadOnlyList<SpaceItem> Spaces,
    IReadOnlyList<ProjectItem> Projects,
    IReadOnlyDictionary<string, MicrosoftToDoListDestination?> Destinations,
    string DefaultSpaceId);

public sealed partial class MainWindowViewModel
{
    private HashSet<string>? _currentMicrosoftToDoLists;

    public bool IsMicrosoftToDoConnected => _preferencesStore.Load().MicrosoftToDoAccount is not null;

    public async Task<MicrosoftToDoMoveOptions?> GetMicrosoftToDoMoveOptionsAsync()
    {
        var account = _preferencesStore.Load().MicrosoftToDoAccount;
        if (account is null || IsSyncing || _currentMicrosoftToDoLists is not { Count: > 0 } listIds)
            return null;

        var lists = await _store.GetProviderProjectsAsync(IntegrationIds.MicrosoftToDo);
        var spaces = await _store.GetSpacesAsync();
        var projects = await _store.GetProjectsAsync();
        var destinations = await _taskService.GetMicrosoftToDoDestinationsAsync(account.HomeAccountId);
        return new(account.HomeAccountId, lists.Where(list => listIds.Contains(list.Id)).ToArray(), spaces,
            projects.Where(project => project.IntegrationId == IntegrationIds.Local).ToArray(), destinations,
            _currentSpaceId ?? _defaultSpaceId);
    }

    public async Task<string> MoveMicrosoftToDoListsAsync(
        string accountId, IReadOnlyList<MicrosoftToDoListChoice> choices, BatchProgressViewModel progress)
    {
        if (_preferencesStore.Load().MicrosoftToDoAccount?.HomeAccountId != accountId ||
            _currentMicrosoftToDoLists is null || choices.Any(choice => !_currentMicrosoftToDoLists.Contains(choice.ListId)) ||
            !await _syncGate.WaitAsync(0))
            throw new InvalidOperationException("Check the Microsoft To Do connection and wait for sync to finish.");

        try
        {
            var summary = string.Empty;
            await RunBusyAsync(async () =>
            {
                var plan = await Task.Run(() => _taskService.PlanMicrosoftToDoMoveAsync(accountId, choices));
                var added = 0;
                var unavailable = 0;
                var stopped = false;
                var error = string.Empty;
                if (progress.TryStart(plan.Requests.Count, out var cancellationToken))
                {
                    try
                    {
                        await AdoptConnectedBatchesAsync(plan.Requests, cancellationToken, async batch =>
                        {
                            var results = await Task.Run(() => _store.AdoptProviderSourceItemsAsync(batch, cancellationToken), cancellationToken);
                            var count = results.Count(task => task is not null);
                            added += count;
                            unavailable += batch.Length - count;
                            progress.Advance(batch.Length);
                        });
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        stopped = true;
                    }
                    catch (Exception exception)
                    {
                        error = $" · Adding could not finish: {exception.Message}";
                    }
                    finally
                    {
                        progress.Finish();
                    }
                }

                summary = (stopped ? "Stopped · " : string.Empty) +
                    $"{MoveCount(plan.MappedLists, "list")} linked · {MoveCount(plan.SkippedLists, "list")} skipped · " +
                    $"{MoveCount(added, "task")} added · {MoveCount(plan.SkippedTasks, "task")} skipped";
                if (unavailable > 0)
                    summary += $" · {unavailable} no longer available";
                if (stopped)
                    summary += $" · {plan.Requests.Count - progress.Completed} remaining";
                summary += error;
                await ReloadSpacesAsync();
                await LoadConnectedTasksCoreAsync();
                await RefreshAsyncCore(SelectedTask?.Task.Id, preserveEditor: true);
            }, rethrow: true, reportError: false, showBusy: false);
            return summary;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private static string MoveCount(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    private async Task<MicrosoftToDoListDestination?> GetMicrosoftToDoDestinationAsync(ProviderSourceItem source)
    {
        if (source.IntegrationId != IntegrationIds.MicrosoftToDo || source.ProviderConnectionId != "mstodo_default" ||
            source.CompletionState != TaskCompletionState.Open || source.SourceProjectId is null ||
            _preferencesStore.Load().MicrosoftToDoAccount is not { } account)
            return null;

        var destinations = await _taskService.GetMicrosoftToDoDestinationsAsync(account.HomeAccountId);
        return destinations.GetValueOrDefault(source.SourceProjectId);
    }
}
