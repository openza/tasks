using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Application.Tasks;

public sealed record MicrosoftToDoListChoice(string ListId, string Name, string? SpaceId, string? ProjectId);

public sealed record MicrosoftToDoMovePlan(
    IReadOnlyList<ProviderSourceAdoptionRequest> Requests, int MappedLists, int SkippedLists, int SkippedTasks);

public sealed partial class TaskApplicationService
{
    public async Task<IReadOnlyDictionary<string, MicrosoftToDoListDestination?>> GetMicrosoftToDoDestinationsAsync(
        string accountId, CancellationToken cancellationToken = default)
    {
        var routeId = MicrosoftToDoMoveRouteId(accountId);
        var routes = await Store.GetSyncRoutesAsync(cancellationToken).ConfigureAwait(false);
        return ReadMicrosoftToDoDestinations(routes.FirstOrDefault(route => route.Id == routeId));
    }

    public async Task<MicrosoftToDoMovePlan> PlanMicrosoftToDoMoveAsync(
        string accountId, IReadOnlyList<MicrosoftToDoListChoice> choices, CancellationToken cancellationToken = default)
    {
        var routeId = MicrosoftToDoMoveRouteId(accountId);
        var routes = await Store.GetSyncRoutesAsync(cancellationToken).ConfigureAwait(false);
        var route = routes.FirstOrDefault(route => route.Id == routeId) ?? new SyncRouteInfo
        {
            Id = routeId,
            Name = "Microsoft To Do list destinations",
            SourceConnectionId = "mstodo_default",
        };
        var saved = ReadMicrosoftToDoDestinations(route);
        var spaces = await Store.GetSpacesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var projects = await Store.GetProjectsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        foreach (var choice in choices)
        {
            if (choice.SpaceId is not null &&
                (!spaces.Any(space => space.Id == choice.SpaceId) ||
                 (choice.ProjectId is not null && !projects.Any(project =>
                     project.Id == choice.ProjectId && project.SpaceId == choice.SpaceId && project.IntegrationId == IntegrationIds.Local))))
                throw new InvalidOperationException($"Choose an available destination for {choice.Name}.");
        }

        var selected = new Dictionary<string, MicrosoftToDoListDestination?>(StringComparer.Ordinal);
        foreach (var choice in choices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MicrosoftToDoListDestination? destination = null;
            if (choice.SpaceId is not null)
            {
                var projectId = choice.ProjectId ??
                    (await CreateProjectAsync(choice.SpaceId, choice.Name, cancellationToken: cancellationToken).ConfigureAwait(false)).Id;
                destination = new(choice.ListId, choice.SpaceId, projectId);
            }
            selected.Add(choice.ListId, destination);
            saved[choice.ListId] = destination;
            await Store.UpsertSyncRouteAsync(route with
            {
                SettingsJson = JsonSerializer.Serialize(saved),
                UpdatedAt = DateTimeOffset.UtcNow,
            }, cancellationToken).ConfigureAwait(false);
        }

        var sources = await Store.GetProviderSourceItemsAsync(IntegrationIds.MicrosoftToDo, includeIgnored: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var requests = new List<ProviderSourceAdoptionRequest>();
        var skippedTasks = 0;
        foreach (var source in sources)
        {
            if (source.ProviderConnectionId != "mstodo_default" || source.SourceProjectId is null ||
                !selected.TryGetValue(source.SourceProjectId, out var destination))
                continue;
            if (destination is null || source.IsSkipped || source.CompletionState != TaskCompletionState.Open)
            {
                skippedTasks++;
                continue;
            }
            requests.Add(new(source.Id, destination.SpaceId, destination));
        }

        var mapped = selected.Values.Count(destination => destination is not null);
        return new(requests, mapped, selected.Count - mapped, skippedTasks);
    }

    private static string MicrosoftToDoMoveRouteId(string accountId) =>
        $"mstodo_list_destinations_{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(accountId)))}";

    private static Dictionary<string, MicrosoftToDoListDestination?> ReadMicrosoftToDoDestinations(SyncRouteInfo? route)
    {
        try
        {
            return route?.SettingsJson is { } json
                ? JsonSerializer.Deserialize<Dictionary<string, MicrosoftToDoListDestination?>>(json) ?? []
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
