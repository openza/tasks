using System.CommandLine;
using System.Globalization;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.PersonalCloud;

internal static partial class OpenzaCli
{
    private static Argument<string[]> TaskIdsArgument() => new("id") { Arity = ArgumentArity.OneOrMore };

    private static Task<int> WriteTaskBatchAsync(CliContext context, string[] ids, long? revision, bool includingSubtasks,
        Func<string, Task> action, CancellationToken cancellationToken, Func<string, Task>? coveredAction = null) =>
        WriteTaskBatchAsync(context, ids, revision, includingSubtasks, async id =>
        {
            await action(id);
            return new TaskBatchResult(id, Success, null, null);
        }, cancellationToken, coveredAction);

    private static Task<int> DeleteTaskBatchAsync(CliContext context, string[] ids, long? revision,
        bool confirmed, bool permanent, bool dryRun, CancellationToken cancellationToken) =>
        WriteTaskBatchAsync(context, ids, revision, true, async id =>
        {
            var preview = await context.Service.GetTaskDeletionPreviewAsync(id, cancellationToken: cancellationToken);
            if (!dryRun && !confirmed)
                return new TaskBatchResult(id, ConfirmationRequired, "confirmation_required", "Deletion requires --yes.");
            if (!dryRun)
                await context.Service.DeleteTaskSubtreeWithSummaryAsync(id, preview.Revision, cancellationToken, permanent);
            return new TaskBatchResult(id, Success, null, null, Title: preview.Title, SubtaskCount: preview.SubtaskCount);
        }, cancellationToken);

    private static async Task<int> WriteTaskBatchAsync(CliContext context, string[] ids, long? revision, bool includingSubtasks,
        Func<string, Task<TaskBatchResult>> action, CancellationToken cancellationToken, Func<string, Task>? coveredAction = null)
    {
        if (revision is not null)
            throw new ArgumentException("--revision requires exactly one task ID.");
        var coveredBy = new Dictionary<string, string>(StringComparer.Ordinal);
        if (includingSubtasks)
        {
            var tasks = await context.Service.ListTasksAsync(new TaskQuery { Kind = TaskListKind.All, IncludeSubtasks = true }, cancellationToken);
            var parents = tasks.ToDictionary(task => task.Id, task => task.ParentId, StringComparer.Ordinal);
            var selected = ids.ToHashSet(StringComparer.Ordinal);
            foreach (var id in selected)
            {
                var visited = new HashSet<string>(StringComparer.Ordinal) { id };
                var current = id;
                while (parents.GetValueOrDefault(current) is { } parent && visited.Add(parent))
                {
                    if (selected.Contains(parent)) coveredBy[id] = parent;
                    current = parent;
                }
            }
        }

        var completed = new Dictionary<string, TaskBatchResult>(StringComparer.Ordinal);
        var uniqueIds = ids.Distinct(StringComparer.Ordinal).ToArray();
        foreach (var id in uniqueIds.Where(id => !coveredBy.ContainsKey(id)))
            completed[id] = await RunAsync(id, action);
        if (coveredAction is not null)
            foreach (var id in uniqueIds.Where(coveredBy.ContainsKey))
            {
                var root = coveredBy[id];
                if (completed[root].ExitCode == Success)
                    completed[id] = await RunAsync(id, async taskId =>
                    {
                        await coveredAction(taskId);
                        return new TaskBatchResult(taskId, Success, null, null);
                    });
            }

        async Task<TaskBatchResult> RunAsync(string id, Func<string, Task<TaskBatchResult>> run)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return await run(id); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                var (exitCode, code) = error switch
                {
                    TaskConflictException => (Conflict, "conflict"),
                    ProviderLinkedTaskDeleteException or OperationRestrictedException => (OperationRestricted, "operation_restricted"),
                    PersonalCloudK0ContractException cloud => (MapPersonalCloudContractExitCode(cloud.Code), cloud.Code),
                    KeyNotFoundException or ReferenceResolutionException => (NotFoundOrAmbiguous, "not_found_or_ambiguous"),
                    ArgumentException => (InvalidArguments, "invalid_arguments"),
                    _ => (UnexpectedError, "unexpected_error"),
                };
                return new TaskBatchResult(id, exitCode, code, error.Message);
            }
        }

        var results = ids.Select(id => completed.TryGetValue(id, out var result) ? result :
            completed[coveredBy[id]] with { Id = id, CoveredBy = coveredBy[id], Title = null, SubtaskCount = null }).ToArray();
        var rows = results.Select(result => new[] { result.Id, result.ExitCode.ToString(CultureInfo.InvariantCulture),
            result.Code ?? "", result.Message ?? "", result.CoveredBy ?? "", result.Title ?? "",
            result.SubtaskCount?.ToString(CultureInfo.InvariantCulture) ?? "" });
        context.Output.Write(results, rows, ["id", "exit_code", "code", "message", "covered_by", "title", "subtask_count"], rows);
        return results.FirstOrDefault(result => result.ExitCode != Success)?.ExitCode ?? Success;
    }

    private sealed record TaskBatchResult(string Id, int ExitCode, string? Code, string? Message,
        string? CoveredBy = null, string? Title = null, int? SubtaskCount = null);
}
