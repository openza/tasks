using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Core.Sync;

public interface ISyncProvider
{
    string IntegrationId { get; }
    string ProviderConnectionId => IntegrationId switch
    {
        IntegrationIds.Local => "local_default",
        IntegrationIds.Todoist => "todoist_default",
        IntegrationIds.MicrosoftToDo => "mstodo_default",
        _ => IntegrationId,
    };
    Task<ProviderSnapshot> FetchSnapshotAsync(CancellationToken cancellationToken = default);
    Task CompleteTaskAsync(PendingCompletion completion, CancellationToken cancellationToken = default);
}

public interface ITaskDateUpdateProvider : ISyncProvider
{
    Task UpdateTaskDateAsync(PendingTaskDateUpdate update, CancellationToken cancellationToken = default);
}

public interface ITaskTitleUpdateProvider : ISyncProvider
{
    Task UpdateTaskTitleAsync(PendingTaskTitleUpdate update, CancellationToken cancellationToken = default);
}

public interface ITaskProjectMoveProvider : ISyncProvider
{
    Task MoveTaskAsync(string taskId, string projectId, CancellationToken cancellationToken = default);
}

public enum ProviderTaskState
{
    /// <summary>The app could not say. Nothing may be concluded from this.</summary>
    Unknown,
    Open,
    Completed,
    Gone,
}

/// <param name="LastSeenAt">When the app last returned this task as open.</param>
public sealed record ProviderTaskLookup(string ExternalId, DateTimeOffset LastSeenAt);

/// <summary>Implemented by providers that can say what happened to a task that is missing from their snapshot.</summary>
public interface ITaskLookupProvider : ISyncProvider
{
    /// <returns>One state per requested task. Tasks that were not checked are left out or are Unknown.</returns>
    Task<IReadOnlyDictionary<string, ProviderTaskState>> LookUpTasksAsync(IReadOnlyList<ProviderTaskLookup> tasks,
        CancellationToken cancellationToken = default);
}

/// <summary>Implemented by providers that can list tasks completed longer ago than their snapshot covers.</summary>
public interface ICompletedHistoryProvider : ISyncProvider
{
    /// <summary>
    /// Passes the id of each older completed task to <paramref name="read"/>, newest period first, until it returns false
    /// or the searched history ends. Throws when the app cannot answer.
    /// </summary>
    Task ReadCompletedHistoryAsync(Func<string, bool> read, CancellationToken cancellationToken = default);
}

public sealed record ProviderSnapshot(
    IReadOnlyList<TaskItem> Tasks,
    IReadOnlyList<ProjectItem> Projects,
    IReadOnlyList<LabelItem> Labels,
    string? SyncToken = null)
{
    public IReadOnlyList<TaskItem> CompletedTasks { get; init; } = [];
    /// <summary>A hash that names the signed-in account and survives a new sign-in. Null when the app did not say.</summary>
    public string? Account { get; init; }
}

public sealed record SyncSummary(
    string Provider,
    bool Success,
    int TasksAdded,
    int TasksUpdated,
    int TasksDeleted,
    int ProjectsSynced,
    int LabelsSynced,
    int CompletionsSynced,
    string? Error = null,
    string? NewSyncToken = null,
    int DateUpdatesSynced = 0,
    int TitleUpdatesSynced = 0)
{
    public string? ErrorCode { get; init; }
    public int ReopensSynced { get; init; }
    /// <summary>Linked tasks that the app no longer has and the user has not reviewed yet.</summary>
    public int MissingTasks { get; init; }
    public IReadOnlyList<string> MicrosoftToDoListIds { get; init; } = [];
    /// <summary>The connected app refused its saved sign-in; only connecting it again fixes that.</summary>
    public const string AuthenticationRequiredCode = "authentication_required";

    public static SyncSummary Failed(string provider, Exception exception) =>
        new(provider, false, 0, 0, 0, 0, 0, 0, exception.Message) { ErrorCode = ErrorCodeFor(exception) };

    public static string? ErrorCodeFor(Exception exception) =>
        exception is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden }
            or ProviderSignInRequiredException || exception.InnerException is ProviderSignInRequiredException
            ? AuthenticationRequiredCode : null;
}

/// <summary>The saved sign-in for a connected account is gone or expired; only signing in again fixes it.</summary>
public sealed class ProviderSignInRequiredException(string message) : InvalidOperationException(message);
