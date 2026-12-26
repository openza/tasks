using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Openza.Tasks.Application.Runtime;
using Openza.Tasks.Application.Sync;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;
using Openza.Tasks.Cli;

return await OpenzaCli.RunAsync(args);

internal static partial class OpenzaCli
{
    private static readonly HttpClient SyncHttpClient = new();
    private static readonly AsyncLocal<CliWindowsPackageAccess?> WindowsPackageAccessScope = new();
    internal static CliWindowsPackageAccess WindowsPackageAccess { get; } = CliWindowsPackageAccess.CreateDefault();
    internal static CliWindowsPackageAccess CurrentWindowsPackageAccess => WindowsPackageAccessScope.Value ?? WindowsPackageAccess;
    internal static HttpClient SyncHttpClientForDependencies => SyncHttpClient;
    internal const int JsonSchemaVersion = 2;
    private const int Success = 0;
    private const int UnexpectedError = 1;
    private const int InvalidArguments = 2;
    private const int NotFoundOrAmbiguous = 3;
    private const int Conflict = 4;
    private const int ConfirmationRequired = 5;
    private const int OperationRestricted = 6;

    public static Task<int> RunAsync(string[] args) => RunAsync(args, CliDependencies.Default);

    internal static async Task<int> RunAsync(string[] args, CliDependencies dependencies)
    {
        var previousPackageAccess = WindowsPackageAccessScope.Value;
        if (dependencies.WindowsPackageAccess is not null)
            WindowsPackageAccessScope.Value = dependencies.WindowsPackageAccess;
        try
        {
            var root = BuildRootCommand(dependencies);
            var parseResult = root.Parse(args);
            if (parseResult.Errors.Count > 0 || parseResult.UnmatchedTokens.Count > 0)
            {
                var messages = parseResult.Errors.Select(error => error.Message)
                    .Concat(parseResult.UnmatchedTokens.Select(token => $"Unrecognized command or argument '{token}'."))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                WriteError(GetRequestedFormat(args), InvalidArguments, "invalid_arguments", messages[0], messages);
                return InvalidArguments;
            }
            return await parseResult.InvokeAsync();
        }
        finally { WindowsPackageAccessScope.Value = previousPackageAccess; }
    }

    private static RootCommand BuildRootCommand(CliDependencies dependencies)
    {
        var format = new Option<string>("--format")
        {
            Description = "Output format: text, json, or tsv.",
            DefaultValueFactory = _ => "text",
            Recursive = true,
        };
        format.Aliases.Add("-f");
        format.Validators.Add(result =>
        {
            if (result.Tokens.Count > 0 && result.Tokens[0].Value is not ("text" or "json" or "tsv"))
            {
                result.AddError("--format must be text, json, or tsv.");
            }
        });

        var root = new RootCommand("Openza Tasks CLI. Workflow status is none (unassigned), inbox (default), next, waiting, or someday; completion is separate. Provider-linked task titles are source-owned; Openza fields include notes, projects, labels, workflow status, and local dates. Colors accept #RRGGBB hex or standard named colors.");
        root.Options.Add(format);
        root.Subcommands.Add(BuildStatusCommand(format));
        root.Subcommands.Add(BuildSearchCommand(format));
        root.Subcommands.Add(BuildTaskCommand(format));
        root.Subcommands.Add(BuildSpaceCommand(format));
        root.Subcommands.Add(BuildProjectCommand(format));
        root.Subcommands.Add(BuildLabelCommand(format));
        root.Subcommands.Add(BuildRestorePointCommand(format));
        root.Subcommands.Add(BuildSyncCommand(format, dependencies));
        root.Subcommands.Add(BuildPersonalCloudCommand(format, dependencies));
        root.Subcommands.Add(BuildCloudBudgetCommand(format));
        return root;
    }

    private static Command BuildSyncCommand(Option<string> format, CliDependencies dependencies)
    {
        var sync = new Command("sync", "Inspect provider readiness or synchronize Todoist changes.");
        sync.Subcommands.Add(BuildSyncStatusCommand(format, dependencies));
        sync.Subcommands.Add(BuildSyncRunCommand(format, dependencies));
        sync.Subcommands.Add(BuildSyncFailedCommand(format));
        return sync;
    }

    private static Command BuildSyncFailedCommand(Option<string> format)
    {
        var failed = new Command("failed", "List, send, or discard provider changes with recorded failures.");
        var list = new Command("list", "List failed provider changes without changing local data.");
        list.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var rows = await new ProviderWriteFailureApplicationService(context.Store).ListAsync(cancellationToken);
            context.Output.Write(rows,
                rows.Select(item => new[] { item.Id, item.Type, item.TaskTitle, item.ErrorMessage }),
                ["id", "type", "title", "error"],
                rows.Select(item => new[] { item.Id, item.Type, item.TaskTitle, item.ErrorMessage }));
            return Success;
        }, cancellationToken));

        var discard = new Command("discard", "Discard a failed provider change and any matching pending intent.");
        var id = new Argument<string>("id") { Description = "Failed provider change ID from sync failed list." };
        var yes = new Option<bool>("--yes") { Description = "Confirm discarding this failed provider change; this operation requires --yes." };
        discard.Arguments.Add(id);
        discard.Options.Add(yes);
        discard.SetAction(async (parseResult, cancellationToken) =>
        {
            var output = new CliOutput(parseResult.GetValue(format) ?? "text");
            if (!parseResult.GetValue(yes))
            {
                output.WriteError(ConfirmationRequired, "confirmation_required", "Discarding a failed provider change requires --yes.");
                return ConfirmationRequired;
            }
            return await ExecuteAsync(parseResult, format, async context =>
            {
                var discarded = await new ProviderWriteFailureApplicationService(context.Store)
                    .DiscardAsync(parseResult.GetValue(id)!, cancellationToken);
                if (!discarded)
                {
                    context.Output.WriteError(NotFoundOrAmbiguous, "not_found_or_ambiguous", "No failed provider change matched the specified ID.");
                    return NotFoundOrAmbiguous;
                }
                var data = new { id = parseResult.GetValue(id), discarded };
                var discardedValue = discarded ? "true" : "false";
                context.Output.Write(data, [[data.id!, discardedValue]],
                    ["id", "discarded"], [[data.id!, discardedValue]]);
                return Success;
            }, cancellationToken);
        });

        var send = new Command("send", "Queue a change from a restored backup so that the next sync sends it.");
        var sendId = new Argument<string>("id") { Description = "Failed provider change ID from sync failed list." };
        var sendYes = new Option<bool>("--yes") { Description = "Confirm sending this change; this operation requires --yes." };
        send.Arguments.Add(sendId);
        send.Options.Add(sendYes);
        send.SetAction(async (parseResult, cancellationToken) =>
        {
            var output = new CliOutput(parseResult.GetValue(format) ?? "text");
            if (!parseResult.GetValue(sendYes))
            {
                output.WriteError(ConfirmationRequired, "confirmation_required", "Sending a change from a restored backup requires --yes.");
                return ConfirmationRequired;
            }
            return await ExecuteAsync(parseResult, format, async context =>
            {
                var changeId = parseResult.GetValue(sendId)!;
                var changes = new ProviderWriteFailureApplicationService(context.Store);
                var provider = (await changes.ListAsync(cancellationToken)).FirstOrDefault(item => item.Id == changeId)?.Provider;
                var (found, refusal) = await changes.SendAsync(changeId, cancellationToken);
                if (!found)
                {
                    context.Output.WriteError(NotFoundOrAmbiguous, "not_found_or_ambiguous", "No failed provider change matched the specified ID.");
                    return NotFoundOrAmbiguous;
                }
                if (refusal is not null)
                {
                    context.Output.WriteError(OperationRestricted, "change_not_sendable", refusal);
                    return OperationRestricted;
                }
                var nextStep = provider == IntegrationIds.Todoist
                    ? "Queued. The next Todoist sync sends it."
                    : $"Queued. The app sends it at its next sync; this command line can't sync {IntegrationIds.DisplayName(provider!)} by itself.";
                context.Output.Write(new { id = changeId, queued = true, nextStep }, [[changeId, nextStep]], ["id", "queued"], [[changeId, "true"]]);
                return Success;
            }, cancellationToken);
        });

        failed.Subcommands.Add(list);
        failed.Subcommands.Add(send);
        failed.Subcommands.Add(discard);
        return failed;
    }

    private static Command BuildSyncStatusCommand(Option<string> format, CliDependencies dependencies)
    {
        var (provider, direction, scope) = CreateSyncContractOptions();
        var command = new Command("status", "Read local Todoist sync readiness and pending-write counts; no provider request is made.");
        command.Options.Add(provider);
        command.Options.Add(direction);
        command.Options.Add(scope);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            if (!TryValidateSyncContract(parseResult, format, provider, direction, scope)) return InvalidArguments;
            return await ExecuteAsync(parseResult, format, async context =>
            {
                if (!IsProviderSyncPlatformSupported())
                {
                    const string message = "CLI provider sync is supported only on Linux and Windows.";
                    context.Output.WriteError(OperationRestricted, "operation_restricted", message);
                    return OperationRestricted;
                }
                var service = CreateSyncService(context, dependencies);
                var preflight = await service.GetPreflightAsync(
                    parseResult.GetValue(provider)!,
                    parseResult.GetValue(direction)!,
                    parseResult.GetValue(scope)!,
                    cancellationToken);
                WriteSyncPreflight(context.Output, preflight);
                return Success;
            }, cancellationToken);
        });
        return command;
    }

    private static Command BuildSyncRunCommand(Option<string> format, CliDependencies dependencies)
    {
        var (provider, direction, scope) = CreateSyncContractOptions();
        var yes = new Option<bool>("--yes")
        {
            Description = "Confirm the Todoist sync and any provider writes it performs.",
        };
        var command = new Command("run", "Push queued changes or perform a full Todoist fetch/apply sync; does not configure providers.");
        command.Options.Add(provider);
        command.Options.Add(direction);
        command.Options.Add(scope);
        command.Options.Add(yes);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            if (!TryValidateSyncContract(parseResult, format, provider, direction, scope)) return InvalidArguments;
            return await ExecuteAsync(parseResult, format, async context =>
            {
                if (!IsProviderSyncPlatformSupported())
                {
                    const string message = "CLI provider sync is supported only on Linux and Windows.";
                    context.Output.WriteError(OperationRestricted, "operation_restricted", message);
                    return OperationRestricted;
                }
                var providerValue = parseResult.GetValue(provider)!;
                var directionValue = parseResult.GetValue(direction)!;
                var scopeValue = parseResult.GetValue(scope)!;
                using var syncLease = ChannelRuntimeLease.AcquireProviderSync(context.Runtime, providerValue);
                var pending = await context.Store.GetPendingProviderWriteSummaryAsync(providerValue, cancellationToken);
                var fullSync = directionValue == ProviderSyncApplicationService.BothDirection;
                if (!fullSync && pending.Total == 0)
                {
                    var noOpResult = new ProviderPushResult(
                        providerValue,
                        directionValue,
                        scopeValue,
                        Success: true,
                        pending,
                        new PendingProviderWriteSummary(0, 0, 0),
                        pending);
                    WriteSyncResult(context.Output, noOpResult);
                    return Success;
                }
                if (fullSync && !parseResult.GetValue(yes))
                {
                    context.Output.WriteError(ConfirmationRequired, "confirmation_required",
                        "Full Todoist sync can fetch, apply, and send changes. Re-run with --yes.");
                    return ConfirmationRequired;
                }
                if (!parseResult.GetValue(yes))
                {
                    var message = $"Confirmation required to push {pending.Total} queued Todoist changes " +
                        $"({pending.Completions} completions, {pending.Reopens} reopens, " +
                        $"{pending.DateUpdates} date updates, {pending.TitleUpdates} title updates). Re-run with --yes.";
                    context.Output.WriteError(ConfirmationRequired, "confirmation_required", message);
                    return ConfirmationRequired;
                }
                var service = CreateSyncService(context, dependencies);
                var preflight = await service.GetPreflightAsync(providerValue, directionValue, scopeValue, cancellationToken);
                if (!preflight.Ready)
                {
                    const string message = "Todoist is not ready for CLI sync. Connect and enable it in Openza Tasks Settings first.";
                    context.Output.WriteError(OperationRestricted, "operation_restricted", message);
                    return OperationRestricted;
                }

                var result = fullSync
                    ? await service.SyncBothAsync(providerValue, directionValue, scopeValue, cancellationToken)
                    : await service.PushPendingAsync(providerValue, directionValue, scopeValue, cancellationToken);
                if (!result.Success)
                {
                    var operation = fullSync ? "full Todoist sync" : "Todoist pending-write push";
                    context.Output.WriteError(UnexpectedError, "sync_failed",
                        $"{operation} failed: {result.Error} Remaining queued changes: {result.Remaining.Total}.");
                    return UnexpectedError;
                }

                WriteSyncResult(context.Output, result);
                return Success;
            }, cancellationToken, readOnlyOverride: !parseResult.GetValue(yes));
        });
        return command;
    }

    private static (Option<string> Provider, Option<string> Direction, Option<string> Scope) CreateSyncContractOptions()
    {
        var provider = new Option<string>("--provider")
        {
            Description = "Required provider: todoist.",
            Required = true,
        };
        provider.Validators.Add(result => ValidateSyncOptionValue(result, "todoist"));
        var direction = new Option<string>("--direction")
        {
            Description = "Required direction: push for queued writes or both for full sync.",
            Required = true,
        };
        direction.Validators.Add(result => ValidateSyncOptionValue(result, "push", "both"));
        var scope = new Option<string>("--scope")
        {
            Description = "Required scope: pending for push or all for full sync.",
            Required = true,
        };
        scope.Validators.Add(result => ValidateSyncOptionValue(result, "pending", "all"));
        return (provider, direction, scope);
    }

    private static void ValidateSyncOptionValue(OptionResult result, params string[] allowed)
    {
        if (result.Tokens.Count > 0 && !allowed.Contains(result.Tokens[0].Value, StringComparer.Ordinal))
        {
            result.AddError($"{result.Option.Name} must be {string.Join(" or ", allowed)}.");
        }
    }

    private static bool TryValidateSyncContract(
        ParseResult parseResult,
        Option<string> format,
        Option<string> provider,
        Option<string> direction,
        Option<string> scope)
    {
        try
        {
            ProviderSyncApplicationService.ValidateContract(
                parseResult.GetValue(provider)!, parseResult.GetValue(direction)!, parseResult.GetValue(scope)!);
            return true;
        }
        catch (ArgumentException exception)
        {
            WriteError(parseResult.GetValue(format) ?? "text", InvalidArguments, "invalid_arguments", exception.Message);
            return false;
        }
    }

    private static bool IsProviderSyncPlatformSupported() => OperatingSystem.IsLinux() || OperatingSystem.IsWindows();

    private static ProviderSyncApplicationService CreateSyncService(CliContext context, CliDependencies dependencies) =>
        new(
            context.Store,
            dependencies.CreateCredentialStore(context.Runtime),
            dependencies.CreateProvider);

    private static void WriteSyncResult(CliOutput output, ProviderPushResult result) =>
        output.Write(
            result,
            [["Provider", result.Provider], ["Direction", result.Direction], ["Scope", result.Scope],
             ["Applied", result.Applied.Total.ToString(CultureInfo.InvariantCulture)],
             ["Remaining", result.Remaining.Total.ToString(CultureInfo.InvariantCulture)]],
            ["provider", "direction", "scope", "planned", "applied", "remaining", "success"],
            [[result.Provider, result.Direction, result.Scope,
              result.Planned.Total.ToString(CultureInfo.InvariantCulture),
              result.Applied.Total.ToString(CultureInfo.InvariantCulture),
              result.Remaining.Total.ToString(CultureInfo.InvariantCulture),
              result.Success.ToString().ToLowerInvariant()]]);

    private static void WriteSyncPreflight(CliOutput output, ProviderSyncPreflight preflight)
    {
        var providerWriteErrors = string.Join("; ", preflight.ProviderWriteErrors
            .Select(error => $"{error.Count} {error.Type}: {error.ErrorMessage}"));
        output.Write(
            preflight,
            [["Provider", preflight.Provider], ["Direction", preflight.Direction], ["Scope", preflight.Scope],
             ["Configured", preflight.Configured.ToString()], ["Active", preflight.Active.ToString()],
             ["Credential available", preflight.CredentialAvailable.ToString()],
             ["Pending", preflight.Pending.Total.ToString(CultureInfo.InvariantCulture)],
             ["Provider write errors", string.IsNullOrEmpty(providerWriteErrors) ? "None" : providerWriteErrors]],
             ["provider", "direction", "scope", "configured", "active", "credential_available",
             "pending_completions", "pending_reopens", "pending_date_updates", "total_pending",
             "last_full_sync_at"],
            [[preflight.Provider, preflight.Direction, preflight.Scope,
              preflight.Configured.ToString().ToLowerInvariant(), preflight.Active.ToString().ToLowerInvariant(),
              preflight.CredentialAvailable.ToString().ToLowerInvariant(),
              preflight.Pending.Completions.ToString(CultureInfo.InvariantCulture),
              preflight.Pending.Reopens.ToString(CultureInfo.InvariantCulture),
              preflight.Pending.DateUpdates.ToString(CultureInfo.InvariantCulture),
              preflight.Pending.Total.ToString(CultureInfo.InvariantCulture),
              preflight.LastFullSyncAt?.ToString("O", CultureInfo.InvariantCulture) ?? ""]]);
    }

    private static Command BuildStatusCommand(Option<string> format)
    {
        var command = new Command("status", "Show the active Openza environment and task counts.");
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var counts = await context.Service.GetCountsAsync(cancellationToken);
            var data = new
            {
                channel = context.Runtime.Channel.ToString().ToLowerInvariant(),
                dataDirectory = context.Runtime.DataDirectory,
                databasePath = context.Runtime.DatabasePath,
                counts,
            };
            context.Output.Write(data, [
                ["Channel", data.channel],
                ["Data directory", data.dataDirectory],
                ["Open", counts.Open.ToString()],
                ["Completed", counts.Completed.ToString()],
            ],
            ["channel", "data_directory", "database_path", "open", "completed"],
            [[data.channel, data.dataDirectory, data.databasePath, counts.Open.ToString(CultureInfo.InvariantCulture), counts.Completed.ToString(CultureInfo.InvariantCulture)]]);
            return Success;
        }, cancellationToken));
        return command;
    }

    private static Command BuildSearchCommand(Option<string> format)
    {
        var query = new Argument<string>("query") { Description = "Text to search for." };
        var includeCompleted = new Option<bool>("--include-completed") { Description = "Include completed tasks in search results." };
        var limit = new Option<int>("--limit") { Description = "Maximum combined task and project results (1-500).", DefaultValueFactory = _ => 30 };
        var command = new Command("search", "Search tasks and projects across all spaces.");
        command.Arguments.Add(query);
        command.Options.Add(includeCompleted);
        command.Options.Add(limit);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var limitValue = parseResult.GetValue(limit);
            if (limitValue is < 1 or > 500)
            {
                throw new ArgumentException("--limit must be between 1 and 500.");
            }
            var results = await context.Service.SearchAsync(new GlobalSearchQuery
            {
                SearchText = parseResult.GetValue(query) ?? string.Empty,
                IncludeAllSpaces = true,
                IncludeCompletedTasks = parseResult.GetValue(includeCompleted),
                Limit = limitValue,
            }, cancellationToken);
            var childCounts = await context.Service.GetTaskChildCountsAsync(cancellationToken);
            var data = results.Select(item => new
            {
                kind = item.Kind.ToString().ToLowerInvariant(), item.Id, item.SpaceId, item.Title, item.Subtitle, item.Snippet,
                task = item.Task is null ? null : ToTaskRow(item.Task, childCounts.GetValueOrDefault(item.Task.Id)),
                project = item.Project is null ? null : ToProjectRow(item.Project),
            }).ToList();
            context.Output.Write(data,
                results.Select(item => new[] { item.Kind.ToString(), item.Id, item.Title, item.Subtitle }),
                ["kind", "id", "space_id", "title", "subtitle", "snippet"],
                data.Select(item => new[] { item.kind, item.Id, item.SpaceId, item.Title, item.Subtitle, item.Snippet }));
            return Success;
        }, cancellationToken));
        return command;
    }

    private static Command BuildTaskCommand(Option<string> format)
    {
        var task = new Command("task", "List and manage tasks.");
        task.Subcommands.Add(BuildTaskListCommand(format));
        task.Subcommands.Add(BuildTaskShowCommand(format));
        task.Subcommands.Add(BuildTaskAddCommand(format));
        task.Subcommands.Add(BuildTaskUpdateCommand(format));
        task.Subcommands.Add(BuildTaskCompletionCommand("complete", true, format));
        task.Subcommands.Add(BuildTaskCompletionCommand("reopen", false, format));
        task.Subcommands.Add(BuildTaskSkipCommand(format));
        task.Subcommands.Add(BuildTaskChecklistCommand(format));
        task.Subcommands.Add(BuildTaskMoveItemCommand(format));
        task.Subcommands.Add(BuildTaskDeleteCommand(format));
        task.Subcommands.Add(BuildTaskToProjectCommand(format));
        task.Subcommands.Add(BuildTaskRestoreCommand(format));
        return task;
    }

    private static Command BuildTaskListCommand(Option<string> format)
    {
        var view = new Option<string>("--view") { Description = "View: open, inbox, next (alias next-actions), waiting, someday, today, calendar, overdue, completed, deleted, no-project, or all. Open matches Projects > All tasks on desktop; no-project lists open tasks without a project. Inbox is intake; next is actionable, waiting is blocked, someday is deferred.", DefaultValueFactory = _ => "open" };
        var space = new Option<string?>("--space") { Description = "Space exact ID or unique name." };
        var project = new Option<string?>("--project") { Description = "Project exact ID or unique name." };
        var label = new Option<string?>("--label") { Description = "Label exact ID or unique name." };
        var search = new Option<string?>("--search") { Description = "Filter task title, notes, or source description." };
        var sort = new Option<string?>("--sort") { Description = "Sort by created timestamp; oldest first unless --desc is set." };
        var descending = new Option<bool>("--desc") { Description = "Sort newest first with --sort created." };
        var createdAfter = CreateDateOption("--created-after");
        createdAfter.Description = "Inclusive UTC calendar-date lower bound for createdAt (YYYY-MM-DD).";
        var createdBefore = CreateDateOption("--created-before");
        createdBefore.Description = "Inclusive UTC calendar-date upper bound for createdAt (YYYY-MM-DD).";
        var includeSubtasks = new Option<bool>("--include-subtasks") { Description = "Include nested subtasks; default lists top-level tasks only." };
        var command = new Command("list", "List tasks.");
        foreach (var option in new Option[] { view, space, project, label, search, sort, descending, createdAfter, createdBefore, includeSubtasks }) command.Options.Add(option);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var sortValue = parseResult.GetValue(sort);
            if (sortValue is not null && !string.Equals(sortValue, "created", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("--sort must be created.");
            if (parseResult.GetValue(descending) && sortValue is null)
                throw new ArgumentException("--desc requires --sort created.");
            var createdAfterValue = parseResult.GetValue(createdAfter);
            var createdBeforeValue = parseResult.GetValue(createdBefore);
            if (createdAfterValue is { } after && createdBeforeValue is { } before && after > before)
                throw new ArgumentException("--created-after must be on or before --created-before.");

            var selectedSpace = ResolveReference(parseResult.GetValue(space), await context.Service.ListSpacesAsync(cancellationToken), x => x.Id, x => x.Name, "space");
            var spaceId = selectedSpace?.Id;
            var selectedProject = ResolveReference(parseResult.GetValue(project), await context.Service.ListProjectsAsync(spaceId, cancellationToken), x => x.Id, x => x.Name, "project");
            var labelSpaceId = selectedProject?.SpaceId ?? spaceId;
            var selectedLabel = ResolveReference(parseResult.GetValue(label), labelSpaceId is null
                ? await context.Service.ListLabelsAsync(cancellationToken)
                : await context.Service.ListVisibleLabelsAsync(labelSpaceId, cancellationToken), x => x.Id, x => x.Name, "label");
            var kind = ParseView(parseResult.GetValue(view));
            var includeNestedTasks = kind is TaskListKind.Deleted || parseResult.GetValue(includeSubtasks);
            var tasks = await context.Service.ListTasksAsync(new TaskQuery
            {
                Kind = kind,
                SpaceId = spaceId,
                ProjectId = selectedProject?.Id,
                LabelId = selectedLabel?.Id,
                LabelName = selectedLabel is { SpaceId: null } ? selectedLabel.Name : null,
                SearchText = parseResult.GetValue(search),
                SortMode = sortValue is null ? TaskSortMode.PriorityThenDate : TaskSortMode.CreatedNewest,
                SortDirection = sortValue is null
                    ? TaskSortDirection.Ascending
                    : parseResult.GetValue(descending) ? TaskSortDirection.Ascending : TaskSortDirection.Descending,
                CreatedAfter = createdAfterValue,
                CreatedBefore = createdBeforeValue,
                StableCreatedSort = sortValue is not null,
                IncludeSubtasks = true,
            }, cancellationToken);
            if (!includeNestedTasks)
            {
                tasks = tasks.Where(task => string.IsNullOrWhiteSpace(task.ParentId)).ToList();
            }
            var childCounts = await context.Service.GetTaskChildCountsAsync(cancellationToken);
            WriteTaskList(context.Output, tasks, childCounts);
            return Success;
        }, cancellationToken));
        return command;
    }

    private static Command BuildTaskShowCommand(Option<string> format)
    {
        var id = new Argument<string>("id");
        var command = new Command("show", "Show one task by exact id. JSON editableFields lists CLI-mutable task JSON fields. status is workflow state; completed is separate. completedAt is the stored Openza completion time; for provider tasks it may be when sync observed completion, not the provider's original time, and is null when unset. Todoist and Microsoft To Do titles can be edited and queued for sync. Provider-linked parent relationships are source-owned, and linked subtasks cannot change space alone.");
        command.Arguments.Add(id);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var task = await context.Service.GetTaskAsync(parseResult.GetValue(id)!, cancellationToken)
                ?? throw new KeyNotFoundException($"Task '{parseResult.GetValue(id)}' was not found.");
            await WriteTaskDetailsAsync(context, task, cancellationToken);
            return Success;
        }, cancellationToken));
        return command;
    }

    private static Command BuildTaskAddCommand(Option<string> format)
    {
        var title = new Argument<string>("title");
        var notes = new Option<string?>("--notes");
        var space = new Option<string?>("--space");
        var project = new Option<string?>("--project");
        var parent = new Option<string?>("--parent") { Description = "Parent task ID; creates a checklist item (a subtask with no status unless --status is given) in the parent's space." };
        var status = CreateStatusOption(requiredDefault: "inbox");
        var priority = CreatePriorityOption(requiredDefault: "normal");
        var date = CreateDateOption("--date");
        var deadline = CreateDateOption("--deadline");
        var reminder = CreateReminderOption();
        var scheduledStart = CreateScheduleStartOption();
        var duration = CreateDurationOption();
        var labels = new Option<string[]>("--label") { AllowMultipleArgumentsPerToken = true, DefaultValueFactory = _ => [] };
        var command = new Command("add", "Create a local task.");
        command.Arguments.Add(title);
        foreach (var option in new Option[] { notes, space, project, parent, status, priority, date, deadline, reminder, scheduledStart, duration, labels }) command.Options.Add(option);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var created = await context.Service.CreateTaskAsync(new CreateTaskRequest
            {
                Title = parseResult.GetValue(title)!, Notes = parseResult.GetValue(notes), Space = parseResult.GetValue(space), Project = parseResult.GetValue(project),
                ParentId = parseResult.GetValue(parent),
                // A subtask is a checklist line: like one added in the app it has no status unless --status names one.
                Status = parseResult.GetValue(parent) is not null && parseResult.GetResult(status) is not { Implicit: false }
                    ? TaskWorkflowStatus.None : ParseStatus(parseResult.GetValue(status)),
                Priority = ParsePriority(parseResult.GetValue(priority)), PlannedOn = parseResult.GetValue(date),
                ReminderAt = parseResult.GetValue(reminder), DeadlineOn = parseResult.GetValue(deadline), Labels = parseResult.GetValue(labels) ?? [],
                ScheduledStart = parseResult.GetValue(scheduledStart), DurationMinutes = parseResult.GetValue(duration),
            }, cancellationToken);
            await WriteTaskDetailsAsync(context, created, cancellationToken);
            return Success;
        }, cancellationToken));
        return command;
    }

    private static Command BuildTaskUpdateCommand(Option<string> format)
    {
        var id = TaskIdsArgument();
        var title = new Option<string?>("--title") { Description = "Set a task title; Todoist and Microsoft To Do title changes are queued for sync." };
        var notes = new Option<string?>("--notes") { Description = "Set Openza task notes." };
        var clearNotes = new Option<bool>("--clear-notes") { Description = "Clear Openza task notes." };
        var space = new Option<string?>("--space") { Description = "Move spaces; provider-linked subtasks cannot move alone." };
        var project = new Option<string?>("--project") { Description = "Set the task's project ID." };
        var clearProject = new Option<bool>("--clear-project") { Description = "Remove the project assignment." };
        var parent = new Option<string?>("--parent") { Description = "Move the task under this parent task ID; provider-linked parent relationships are source-owned." };
        var clearParent = new Option<bool>("--clear-parent") { Description = "Move the task back to the top level; provider-linked parent relationships are source-owned." };
        var status = CreateStatusOption();
        var priority = CreatePriorityOption();
        var date = CreateDateOption("--date");
        var clearDate = new Option<bool>("--clear-date") { Description = "Clear the planned date." };
        var deadline = CreateDateOption("--deadline");
        var reminder = CreateReminderOption();
        var clearDeadline = new Option<bool>("--clear-deadline") { Description = "Clear the deadline date." };
        var clearReminder = new Option<bool>("--clear-reminder") { Description = "Clear the reminder." };
        var scheduledStart = CreateScheduleStartOption();
        var duration = CreateDurationOption();
        var clearSchedule = new Option<bool>("--clear-schedule") { Description = "Clear the scheduled start and duration." };
        var labels = new Option<string[]>("--label") { AllowMultipleArgumentsPerToken = true, Description = "Set task labels; repeat for multiple labels." };
        var clearLabels = new Option<bool>("--clear-labels") { Description = "Remove all task labels." };
        var repeat = new Option<string?>("--repeat") { Description = "Repeat a local task, for example \"every weekday\", \"every 2 weeks on mon, thu\", \"every month on the 31st\", \"every month on the third saturday\" or \"every year on 24 dec\". A task without a date gets the first matching day." };
        var repeatAfter = new Option<bool>("--repeat-after-completion") { Description = "Count the --repeat interval from the day the task is finished, for example \"every 3 days\"." };
        var repeatUntil = CreateDateOption("--repeat-until");
        var repeatTimes = new Option<int?>("--repeat-times") { Description = "How many more times the task comes back, counting this one." };
        var clearRepeat = new Option<bool>("--clear-repeat") { Description = "Stop repeating; the task stays as it is." };
        var revision = new Option<long?>("--revision") { Description = "Expected task revision for conflict detection." };
        var command = new Command("update", "Update fields supported by task show editableFields. Use --date for Todoist due dates and --deadline for Microsoft To Do due dates on non-recurring tasks. Dates on recurring Microsoft To Do tasks are read-only. Provider-linked parent relationships are source-owned. Linked subtasks cannot move spaces alone.");
        command.Arguments.Add(id);
        foreach (var option in new Option[] { title, notes, clearNotes, space, project, clearProject, parent, clearParent, status, priority, date, clearDate, deadline, clearDeadline, reminder, clearReminder, scheduledStart, duration, clearSchedule, labels, clearLabels, repeat, repeatAfter, repeatUntil, repeatTimes, clearRepeat, revision }) command.Options.Add(option);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            EnsureNotBoth(parseResult, repeat, clearRepeat);
            if (parseResult.GetResult(repeatUntil) is not null && parseResult.GetResult(repeatTimes) is not null)
                throw new ArgumentException("Use --repeat-until or --repeat-times, not both.");
            if (parseResult.GetResult(repeat) is null && (parseResult.GetValue(repeatAfter) || parseResult.GetResult(repeatUntil) is not null || parseResult.GetResult(repeatTimes) is not null))
                throw new ArgumentException("--repeat-after-completion, --repeat-until and --repeat-times go with --repeat.");
            EnsureNotBoth(parseResult, project, clearProject); EnsureNotBoth(parseResult, notes, clearNotes); EnsureNotBoth(parseResult, date, clearDate);
            EnsureNotBoth(parseResult, reminder, clearReminder); EnsureNotBoth(parseResult, deadline, clearDeadline); EnsureNotBoth(parseResult, labels, clearLabels);
            EnsureNotBoth(parseResult, parent, clearParent); EnsureNotBoth(parseResult, scheduledStart, clearSchedule); EnsureNotBoth(parseResult, duration, clearSchedule);
            var ids = parseResult.GetValue(id)!;
            var request = new UpdateTaskRequest
            {
                TaskId = ids[0], ExpectedRevision = parseResult.GetValue(revision),
                Title = FromOption(parseResult, title), Notes = FromOptionOrClear(parseResult, notes, clearNotes), Space = FromOption(parseResult, space),
                Project = FromOptionOrClear(parseResult, project, clearProject),
                ParentId = FromOptionOrClear(parseResult, parent, clearParent),
                Status = parseResult.GetResult(status) is null ? default : OptionalValue<TaskWorkflowStatus>.Set(ParseStatus(parseResult.GetValue(status))),
                Priority = parseResult.GetResult(priority) is null ? default : OptionalValue<int>.Set(ParsePriority(parseResult.GetValue(priority))),
                ReminderAt = FromOptionOrClear(parseResult, reminder, clearReminder),
                PlannedOn = FromOptionOrClear(parseResult, date, clearDate), DeadlineOn = FromOptionOrClear(parseResult, deadline, clearDeadline),
                ScheduledStart = FromOptionOrClear(parseResult, scheduledStart, clearSchedule),
                ScheduledEnd = parseResult.GetValue(clearSchedule) ? OptionalValue<DateTimeOffset?>.Set(null) : default,
                DurationMinutes = FromOptionOrClear(parseResult, duration, clearSchedule),
                Labels = parseResult.GetValue(clearLabels) ? OptionalValue<IReadOnlyList<string>>.Set([])
                    : parseResult.GetResult(labels) is null ? default : OptionalValue<IReadOnlyList<string>>.Set(parseResult.GetValue(labels) ?? []),
                RecurrenceRule = parseResult.GetValue(clearRepeat) ? OptionalValue<string?>.Set(null)
                    : parseResult.GetResult(repeat) is null ? default
                    : OptionalValue<string?>.Set(ParseRepeat(parseResult.GetValue(repeat), parseResult.GetValue(repeatAfter),
                        parseResult.GetValue(repeatUntil), parseResult.GetValue(repeatTimes))),
            };
            if (ids.Length > 1)
            {
                var coveredEdit = request with { Space = default };
                return await WriteTaskBatchAsync(context, ids, request.ExpectedRevision, request.Space.IsSpecified,
                    taskId => context.Service.UpdateTaskInBatchAsync(request with { TaskId = taskId }, cancellationToken), cancellationToken,
                    coveredEdit == new UpdateTaskRequest { TaskId = ids[0] } ? null :
                        taskId => context.Service.UpdateTaskInBatchAsync(coveredEdit with { TaskId = taskId }, cancellationToken));
            }
            var updated = await context.Service.UpdateTaskAsync(request, cancellationToken);
            await WriteTaskDetailsAsync(context, updated, cancellationToken);
            return Success;
        }, cancellationToken));
        return command;
    }

    private static string ParseRepeat(string? text, bool afterCompletion, DateOnly? until, int? times)
    {
        if (!RepeatRuleText.TryParse(text, afterCompletion, out var rule, out var error))
            throw new ArgumentException(error);
        try
        {
            if (until is not null) rule = rule.WithUntil(until);
            if (times is not null) rule = rule.WithCount(times);
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException(exception.Message);
        }
        return rule.ToString();
    }

    private static Command BuildTaskSkipCommand(Option<string> format)
    {
        var id = new Argument<string>("id");
        var revision = new Option<long?>("--revision") { Description = "Expected task revision for conflict detection." };
        var command = new Command("skip", "Move an open repeating task to its next date without finishing it.");
        command.Arguments.Add(id); command.Options.Add(revision);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var updated = await context.Service.SkipRoundAsync(parseResult.GetValue(id)!, parseResult.GetValue(revision), cancellationToken);
            await WriteTaskDetailsAsync(context, updated, cancellationToken);
            return Success;
        }, cancellationToken));
        return command;
    }

    private static Command BuildTaskChecklistCommand(Option<string> format)
    {
        var id = new Argument<string>("id") { Description = "The task whose checklist items to list." };
        var command = new Command("checklist", "List a task's checklist items (its direct subtasks) in their shared order.");
        command.Arguments.Add(id);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var parentId = parseResult.GetValue(id)!;
            _ = await context.Service.GetTaskAsync(parentId, cancellationToken) ?? throw new KeyNotFoundException($"Task '{parentId}' was not found.");
            var items = await context.Service.ListChecklistItemsAsync(parentId, cancellationToken);
            WriteTaskList(context.Output, items, await context.Service.GetTaskChildCountsAsync(cancellationToken));
            return Success;
        }, cancellationToken));
        return command;
    }

    private static Command BuildTaskMoveItemCommand(Option<string> format)
    {
        var id = new Argument<string>("id") { Description = "The checklist item (a subtask) to move." };
        var first = new Option<bool>("--first") { Description = "Move it to the top of its checklist." };
        var last = new Option<bool>("--last") { Description = "Move it to the bottom of its checklist." };
        var up = new Option<bool>("--up") { Description = "Move it up one place." };
        var down = new Option<bool>("--down") { Description = "Move it down one place." };
        var before = new Option<string?>("--before") { Description = "Move it directly before this item of the same task." };
        var after = new Option<string?>("--after") { Description = "Move it directly after this item of the same task." };
        var revision = new Option<long?>("--revision") { Description = "Expected item revision for conflict detection." };
        var command = new Command("move-item", "Move a checklist item among the items of its task. The order is shared with other views of this checklist. Prints the checklist in its new order.");
        command.Arguments.Add(id);
        foreach (var option in new Option[] { first, last, up, down, before, after, revision }) command.Options.Add(option);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var chosen = new List<(ChecklistMove Move, string? RelativeTo)>();
            if (parseResult.GetValue(first)) chosen.Add((ChecklistMove.First, null));
            if (parseResult.GetValue(last)) chosen.Add((ChecklistMove.Last, null));
            if (parseResult.GetValue(up)) chosen.Add((ChecklistMove.Up, null));
            if (parseResult.GetValue(down)) chosen.Add((ChecklistMove.Down, null));
            if (parseResult.GetValue(before) is { } beforeId) chosen.Add((ChecklistMove.Before, beforeId));
            if (parseResult.GetValue(after) is { } afterId) chosen.Add((ChecklistMove.After, afterId));
            if (chosen.Count != 1)
                throw new ArgumentException("Choose exactly one of --first, --last, --up, --down, --before or --after.");
            var items = await context.Service.MoveChecklistItemAsync(parseResult.GetValue(id)!, chosen[0].Move, chosen[0].RelativeTo,
                parseResult.GetValue(revision), cancellationToken);
            WriteTaskList(context.Output, items, await context.Service.GetTaskChildCountsAsync(cancellationToken));
            return Success;
        }, cancellationToken));
        return command;
    }

    private static Command BuildTaskCompletionCommand(string name, bool completed, Option<string> format)
    {
        var id = TaskIdsArgument();
        var revision = new Option<long?>("--revision");
        var command = new Command(name, completed ? "Complete a task." : "Reopen a task.");
        command.Arguments.Add(id); command.Options.Add(revision);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var ids = parseResult.GetValue(id)!;
            var expected = parseResult.GetValue(revision);
            if (ids.Length > 1)
                return await WriteTaskBatchAsync(context, ids, expected, false,
                    async taskId => { await context.Service.SetCompletedAsync(taskId, completed, null, cancellationToken); }, cancellationToken);
            var updated = await context.Service.SetCompletedAsync(ids[0], completed, expected, cancellationToken);
            await WriteTaskDetailsAsync(context, updated, cancellationToken);
            return Success;
        }, cancellationToken));
        return command;
    }

    private static Command BuildTaskDeleteCommand(Option<string> format)
    {
        var id = TaskIdsArgument();
        var yes = new Option<bool>("--yes");
        var permanent = new Option<bool>("--permanent") { Description = "Delete permanently instead of moving to Recently deleted." };
        var dryRun = new Option<bool>("--dry-run") { Description = "Show the task title and count of all descendant subtasks without deleting; does not require --yes." };
        var revision = new Option<long?>("--revision") { Description = "Expected task revision for conflict detection." };
        var command = new Command("delete", "Delete a task and its subtasks.");
        command.Arguments.Add(id);
        command.Options.Add(yes);
        command.Options.Add(permanent);
        command.Options.Add(dryRun);
        command.Options.Add(revision);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var ids = parseResult.GetValue(id)!;
            if (ids.Length > 1)
                return await DeleteTaskBatchAsync(context, ids, parseResult.GetValue(revision),
                    parseResult.GetValue(yes), parseResult.GetValue(permanent), parseResult.GetValue(dryRun), cancellationToken);
            var taskId = ids[0];
            var preview = await context.Service.GetTaskDeletionPreviewAsync(taskId, parseResult.GetValue(revision), cancellationToken);
            if (parseResult.GetValue(dryRun))
            {
                context.Output.Write(new { dryRun = true, id = preview.Id, preview.Title, subtaskCount = preview.SubtaskCount },
                    [["title", preview.Title], ["subtask count", preview.SubtaskCount.ToString(CultureInfo.InvariantCulture)]],
                    ["deleted", "id"], [["false", preview.Id]]);
                return Success;
            }
            if ((parseResult.GetValue(permanent) || preview.SubtaskCount > 0) && !parseResult.GetValue(yes))
            {
                context.Output.WriteError(ConfirmationRequired, "confirmation_required", "Deletion requires --yes.");
                return ConfirmationRequired;
            }
            var deleted = await context.Service.DeleteTaskSubtreeWithSummaryAsync(taskId, parseResult.GetValue(revision), cancellationToken, parseResult.GetValue(permanent));
            context.Output.Write(new { deleted = true, id = deleted.Id, deleted.Title, deletedSubtaskCount = deleted.SubtaskCount },
                [["id", deleted.Id], ["title", deleted.Title], ["deleted subtask count", deleted.SubtaskCount.ToString(CultureInfo.InvariantCulture)]],
                ["deleted", "id"], [["true", deleted.Id]]);
            return Success;
        }, cancellationToken, readOnlyOverride: parseResult.GetValue(dryRun)));
        return command;
    }

    private static Command BuildTaskRestoreCommand(Option<string> format)
    {
        var id = new Argument<string>("id");
        var command = new Command("restore", "Restore a task and its subtasks from Recently deleted.");
        command.Arguments.Add(id);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var taskId = parseResult.GetValue(id)!;
            var (count, notice) = await context.Service.RestoreRecentlyDeletedTaskAsync(taskId, cancellationToken);
            var restored = count.ToString(CultureInfo.InvariantCulture);
            if (notice is not null)
                context.Output.Write(new { id = taskId, restored = count, notice },
                    [["id", taskId], ["restored", restored], ["notice", notice]],
                    ["id", "restored"], [[taskId, restored]]);
            else
                context.Output.Write(new { id = taskId, restored = count },
                    [["id", taskId], ["restored", restored]],
                    ["id", "restored"], [[taskId, restored]]);
            return Success;
        }, cancellationToken));
        return command;
    }

    private static Command BuildSpaceCommand(Option<string> format) => BuildSpaceManagementCommand(format);
    private static Command BuildProjectCommand(Option<string> format) => BuildProjectManagementCommand(format);
    private static Command BuildLabelCommand(Option<string> format) => BuildLabelManagementCommand(format);

    private static Command BuildReferenceListCommand(string name, string description, Option<string> format, Func<TaskApplicationService, CancellationToken, Task<IReadOnlyList<ReferenceRow>>> load)
    {
        var parent = new Command(name, description); var list = new Command("list", description); parent.Subcommands.Add(list);
        list.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var rows = await load(context.Service, cancellationToken);
            context.Output.Write(rows, rows.Select(x => new[] { x.Id, x.Name, x.Detail }),
                ["id", "name", "detail"], rows.Select(x => new[] { x.Id, x.Name, x.Detail })); return Success;
        }, cancellationToken));
        return parent;
    }

    private static async Task<int> ExecuteAsync(
        ParseResult parseResult,
        Option<string> format,
        Func<CliContext, Task<int>> action,
        CancellationToken cancellationToken,
        bool? readOnlyOverride = null,
        bool databaseReplacement = false,
        bool initializeStore = true)
    {
        var formatValue = parseResult.GetValue(format) ?? "text";
        try
        {
            var runtime = await ResolveRuntimeAsync(cancellationToken).ConfigureAwait(false);
            var readOnly = readOnlyOverride ?? IsReadOnlyCommand(parseResult);
            using var lease = databaseReplacement
                ? ChannelRuntimeLease.AcquireExclusive(runtime)
                : ChannelRuntimeLease.AcquireShared(runtime);
            using var databaseLease = databaseReplacement
                ? ChannelRuntimeLease.AcquireDatabaseReplacement(runtime)
                : ChannelRuntimeLease.AcquireDatabaseRead(runtime);
            var store = new SqliteTaskStore(runtime.DatabasePath, readOnly);
            var connectionStore = new JsonPersonalCloudConnectionStore(
                Path.Combine(runtime.DataDirectory, "personal-cloud-connection.json"));
            var service = new TaskApplicationService(store, connectionStore.Load);
            if (initializeStore)
                await service.InitializeAsync(cancellationToken);
            var exitCode = await action(new CliContext(runtime, store, service, connectionStore, new CliOutput(formatValue)));
            // A failed command writes its own structured error to stderr; the next command repeats this warning.
            if (exitCode == 0 && store.StartupWarning is { } warning) Console.Error.WriteLine($"Warning: {warning}");
            return exitCode;
        }
        catch (TaskConflictException exception) { WriteError(formatValue, Conflict, "conflict", exception.Message); return Conflict; }
        catch (ProviderLinkedTaskDeleteException exception) { WriteError(formatValue, OperationRestricted, "operation_restricted", exception.Message); return OperationRestricted; }
        catch (OperationRestrictedException exception) { WriteError(formatValue, OperationRestricted, "operation_restricted", exception.Message); return OperationRestricted; }
        catch (PersonalCloudK0ContractException exception) when (MapPersonalCloudContractExitCode(exception.Code) != UnexpectedError)
        {
            var exitCode = MapPersonalCloudContractExitCode(exception.Code);
            WriteError(formatValue, exitCode, exception.Code, exception.Message);
            return exitCode;
        }
        catch (Exception exception) when (exception is KeyNotFoundException or ReferenceResolutionException)
        { WriteError(formatValue, NotFoundOrAmbiguous, "not_found_or_ambiguous", exception.Message); return NotFoundOrAmbiguous; }
        catch (ArgumentException exception) { WriteError(formatValue, InvalidArguments, "invalid_arguments", exception.Message); return InvalidArguments; }
        catch (Exception exception) { WriteError(formatValue, UnexpectedError, "unexpected_error", exception.Message); return UnexpectedError; }
    }

    private static Task<OpenzaRuntimeContext> ResolveRuntimeAsync(CancellationToken cancellationToken)
    {
        var channel = OpenzaRuntimeContext.ReadChannel(typeof(OpenzaCli).Assembly);
        var devOverride = channel == OpenzaChannel.Dev ? Environment.GetEnvironmentVariable("OPENZA_TASKS_DEV_DATA_DIR") : null;
        return CurrentWindowsPackageAccess.ResolveRuntimeAsync(channel, devOverride, cancellationToken);
    }

    internal static int MapPersonalCloudContractExitCode(string code) => code switch
    {
        "version_conflict" or "conflict_changed" or PersonalCloudSyncResult.ProjectMoveConflictCode => Conflict,
        "entity_not_found" or "parent_not_found" => NotFoundOrAmbiguous,
        "pending_intents" or "pending_provider_writes" or "backup_too_new" or "waiting_changes_conflict" or "provider_restricted" or "cloud_connected" or "invalid_transition" or
            "upgrade_required" or PersonalCloudSyncResult.LabelSpacesUpgradeCode or PersonalCloudSyncResult.ProjectMoveUpgradeCode or PersonalCloudSyncResult.TaskLinkWaitingCode or "bridge_upgrade_required" or "not_connected" or "dispatch_paused" or
            "daily_quota_exceeded" or "local_budget_exceeded" or "local_operation_budget_exceeded" or
            "cloud_retry_backoff" or "fanout_bound_exceeded" or "catchup_status_unavailable" or
            PersonalCloudReplaceBlocker.FirstSyncNotFinished or PersonalCloudReplaceBlocker.ConflictsOpen or
            PersonalCloudReplaceBlocker.ChangesWaiting or PersonalCloudReplaceBlocker.ProviderChangesWaiting or PersonalCloudReplaceBlocker.CloudEmpty => OperationRestricted,
        "invalid_request" => InvalidArguments,
        "sync_busy" or "database_in_use" or "connection_busy" or "cloud_dispatch_busy" => 7,
        _ => UnexpectedError,
    };

    private static void WriteTaskList(CliOutput output, IEnumerable<TaskItem> tasks, IReadOnlyDictionary<string, int> childCounts)
    {
        var rows = tasks.Select(task => ToTaskRow(task, childCounts.GetValueOrDefault(task.Id))).ToList();
        output.Write(rows,
            rows.Select(x => new[] { x.Id, x.Title, x.Status, x.Priority, x.PlannedOn?.ToString("yyyy-MM-dd") ?? "", x.Completed.ToString() }),
            ["id", "title", "status", "priority", "planned_on", "completed"],
            rows.Select(x => new[] { x.Id, x.Title, x.Status, x.Priority, x.PlannedOn?.ToString("yyyy-MM-dd") ?? "", x.Completed.ToString().ToLowerInvariant() }));
    }

    private static async Task WriteTaskDetailsAsync(CliContext context, TaskItem task, CancellationToken cancellationToken)
    {
        var childCounts = await context.Service.GetTaskChildCountsAsync(cancellationToken);
        WriteTaskDetails(context.Output, task, childCounts.GetValueOrDefault(task.Id));
    }

    private static void WriteTaskDetails(CliOutput output, TaskItem task, int childCount)
    {
        var row = ToTaskRow(task, childCount);
        var textValues = new[]
        {
            row.Id, row.Title, row.SpaceId, row.ProjectId ?? "", row.Status, row.Completed.ToString().ToLowerInvariant(), row.Priority,
            row.PlannedOn?.ToString("yyyy-MM-dd") ?? "", row.DeadlineOn?.ToString("yyyy-MM-dd") ?? "", row.Notes ?? "",
            string.Join(",", row.Labels), row.Revision.ToString(CultureInfo.InvariantCulture),
        };
        var tsvValues = (string[])textValues.Clone();
        tsvValues[10] = JsonSerializer.Serialize(row.Labels);
        output.WriteTaskDetails(
            row,
            textValues,
            tsvValues, task.ReminderAt, task.ParentId, childCount, task.ScheduledStart, task.ScheduledEnd, task.DurationMinutes,
            row.Repeat, row.NextRepeatOn);
    }

    private static TaskRow ToTaskRow(TaskItem task, int childCount) => new(
        task.Id, task.Title, task.SpaceId, task.ProjectId, task.WorkflowStatus.ToString().ToLowerInvariant(), task.IsCompleted,
        PriorityName(task.Priority), task.Priority, task.PlannedOn, task.DeadlineOn, task.Notes,
        task.Labels.Select(label => label.Name).ToArray(), !string.IsNullOrWhiteSpace(task.EffectiveRecurrenceRule),
        task.EffectiveRecurrenceRule, task.Revision, task.ReminderAt, task.ParentId, childCount,
        task.ScheduledStart, task.ScheduledEnd, task.DurationMinutes,
        TaskFieldCapabilities.SourceName(task), TaskFieldCapabilities.EditableFields(task), task.CreatedAt,
        task.UpdatedAt, task.CompletedAt, TaskFieldCapabilities.RecurrenceOwner(task),
        RepeatRule.TryParse(task.RecurrenceRule, out var repeat) && TaskApplicationService.HasOpenzaRepeat(task) ? repeat.Describe() : null,
        TaskApplicationService.PreviewNextRoundDate(task));

    private static ProjectRow ToProjectRow(ProjectItem project) => new(
        project.Id, project.SpaceId, project.Name, project.Description, project.Color, project.Icon, project.Status,
        project.IsArchived, project.IsFavorite);

    private static OptionalValue<T> FromOption<T>(ParseResult result, Option<T> option) => result.GetResult(option) is null ? default : OptionalValue<T>.Set(result.GetValue(option));
    private static OptionalValue<T> FromOptionOrClear<T>(ParseResult result, Option<T> option, Option<bool> clear) => result.GetValue(clear) ? OptionalValue<T>.Set(default) : FromOption(result, option);
    private static void EnsureNotBoth<T>(ParseResult result, Option<T> value, Option<bool> clear)
    { if (result.GetResult(value) is not null && result.GetValue(clear)) throw new ArgumentException($"{value.Name} and {clear.Name} cannot be used together."); }

    private static T? ResolveReference<T>(string? value, IReadOnlyList<T> items, Func<T, string> id, Func<T, string> name, string kind)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var exact = items.FirstOrDefault(x => id(x) == value); if (exact is not null) return exact;
        var matches = items.Where(x => string.Equals(name(x), value, StringComparison.CurrentCultureIgnoreCase)).ToList();
        return matches.Count switch { 1 => matches[0], 0 => throw new ReferenceResolutionException($"No {kind} matches '{value}'."), _ => throw new ReferenceResolutionException($"More than one {kind} matches '{value}'. Use its exact id.") };
    }

    private static TaskListKind ParseView(string? value) => value?.ToLowerInvariant() switch
    { "inbox" => TaskListKind.Inbox, "next" or "next-actions" => TaskListKind.NextActions, "waiting" => TaskListKind.Waiting, "someday" => TaskListKind.Someday,
      "today" => TaskListKind.Today, "calendar" => TaskListKind.Calendar, "overdue" => TaskListKind.Overdue, "completed" => TaskListKind.Completed, "deleted" => TaskListKind.Deleted, "all" => TaskListKind.All,
      "no-project" => TaskListKind.NoProject, "open" or null => TaskListKind.Open, _ => throw new ArgumentException($"Unknown task view '{value}'.") };
    private static TaskWorkflowStatus ParseStatus(string? value) => value?.ToLowerInvariant() switch
    { "none" => TaskWorkflowStatus.None, "inbox" => TaskWorkflowStatus.Inbox, "next" => TaskWorkflowStatus.Next, "waiting" => TaskWorkflowStatus.Waiting, "someday" => TaskWorkflowStatus.Someday,
      _ => throw new ArgumentException($"Unknown task status '{value}'.") };
    private static int ParsePriority(string? value) => value?.ToLowerInvariant() switch
    { "highest" => 1, "high" => 2, "normal" => 3, "low" => 4, _ => throw new ArgumentException($"Unknown priority '{value}'.") };
    private static string PriorityName(int value) => value switch { 1 => "highest", 2 => "high", 3 => "normal", _ => "low" };

    private static Option<DateTimeOffset?> CreateReminderOption()
    {
        var option = new Option<DateTimeOffset?>("--reminder") { Description = "Local-only reminder instant in ISO 8601 with Z or UTC offset; the desktop app shows the notification." };
        option.Validators.Add(result =>
        {
            if (result.Tokens.Count == 0) return;
            var value = result.Tokens[0].Value;
            if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                !System.Text.RegularExpressions.Regex.IsMatch(value, @"T.*(Z|[+-]\d{2}:\d{2})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                result.AddError("--reminder must be an ISO 8601 instant with Z or a UTC offset.");
        });
        return option;
    }

    private static Option<DateTimeOffset?> CreateScheduleStartOption()
    {
        var option = new Option<DateTimeOffset?>("--start") { Description = "Scheduled start instant in ISO 8601 with Z or UTC offset." };
        option.Validators.Add(result =>
        {
            if (result.Tokens.Count == 0) return;
            var value = result.Tokens[0].Value;
            if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                !System.Text.RegularExpressions.Regex.IsMatch(value, @"T.*(Z|[+-]\d{2}:\d{2})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                result.AddError("--start must be an ISO 8601 instant with Z or a UTC offset.");
        });
        return option;
    }

    private static Option<int?> CreateDurationOption()
    {
        var option = new Option<int?>("--duration") { Description = "Time-block duration in whole minutes; must be positive." };
        option.Validators.Add(result =>
        {
            if (result.Tokens.Count > 0 && (!int.TryParse(result.Tokens[0].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value <= 0))
                result.AddError("--duration must be a positive whole number of minutes.");
        });
        return option;
    }

    private static Option<DateOnly?> CreateDateOption(string name)
    {
        var option = new Option<DateOnly?>(name) { Description = "Date in YYYY-MM-DD format." };
        option.Validators.Add(result =>
        {
            if (result.Tokens.Count > 0 && !DateOnly.TryParseExact(
                    result.Tokens[0].Value,
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out _))
            {
                result.AddError($"{name} must use YYYY-MM-DD.");
            }
        });
        return option;
    }

    private static Option<string> CreateStatusOption(string? requiredDefault = null) => new("--status")
    {
        Description = "Set task JSON status: none, inbox, next, waiting, or someday. None leaves workflow status unassigned; completion is separate.",
        DefaultValueFactory = requiredDefault is null ? null : _ => requiredDefault,
    };

    private static Option<string> CreatePriorityOption(string? requiredDefault = null) => new("--priority")
    {
        Description = "Priority: highest (1), high (2), normal (3), or low (4).",
        DefaultValueFactory = requiredDefault is null ? null : _ => requiredDefault,
    };

    private static bool IsReadOnlyCommand(ParseResult parseResult)
    {
        var command = parseResult.CommandResult.Command;
        return command.Name is "status" or "search" or "list" or "show";
    }

    private static string GetRequestedFormat(IReadOnlyList<string> args)
    {
        for (var index = 0; index < args.Count; index++)
        {
            var value = args[index];
            if (value is "--format" or "-f")
            {
                return index + 1 < args.Count ? args[index + 1] : "text";
            }
            if (value.StartsWith("--format=", StringComparison.Ordinal)) return value[9..];
            if (value.StartsWith("-f=", StringComparison.Ordinal)) return value[3..];
        }
        return "text";
    }

    private static void WriteError(string format, int exitCode, string code, string message, IReadOnlyList<string>? details = null)
    {
        if (format == "json")
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new
            {
                schemaVersion = JsonSchemaVersion,
                error = new { code, message, exitCode, details = details ?? [message] },
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
            return;
        }
        foreach (var detail in details ?? [message])
        {
            Console.Error.WriteLine(detail);
        }
    }

    private sealed record CliContext(OpenzaRuntimeContext Runtime, ITaskStore Store, TaskApplicationService Service,
        JsonPersonalCloudConnectionStore ConnectionStore, CliOutput Output);
    private sealed record ReferenceRow(string Id, string Name, string Detail);
    private sealed record ProjectRow(string Id, string SpaceId, string Name, string? Description, string Color,
        string? Icon, string Status, bool IsArchived, bool IsFavorite);
    private sealed record TaskRow(
        string Id,
        string Title,
        string SpaceId,
        string? ProjectId,
        string Status,
        bool Completed,
        string Priority,
        int PriorityValue,
        DateOnly? PlannedOn,
        DateOnly? DeadlineOn,
        string? Notes,
        string[] Labels,
        bool IsRecurring,
        string? RecurrenceRule,
        long Revision,
        DateTimeOffset? ReminderAt,
        string? ParentId,
        int ChildCount,
        DateTimeOffset? ScheduledStart,
        DateTimeOffset? ScheduledEnd,
        int? DurationMinutes,
        string Source,
        IReadOnlyList<string> EditableFields,
        DateTimeOffset CreatedAt,
        DateTimeOffset? UpdatedAt,
        DateTimeOffset? CompletedAt,
        string? RecurrenceOwner,
        string? Repeat,
        DateOnly? NextRepeatOn);
}

internal sealed record CliDependencies(
    Func<OpenzaRuntimeContext, ICredentialStore> CreateCredentialStore,
    Func<string, string, ISyncProvider> CreateProvider,
    Func<OpenzaRuntimeContext, SqliteTaskStore, IPersonalCloudConnectionStore, ICredentialStore, IPersonalCloudSyncService> CreatePersonalCloudSyncService,
    CliWindowsPackageAccess? WindowsPackageAccess = null)
{
    internal static CliDependencies Default { get; } = new(
        (runtime) => OpenzaCli.CurrentWindowsPackageAccess.CreateCredentialStore(runtime, CreateDefaultCredentialStore),
        (token, connectionId) => new TodoistProvider(OpenzaCli.SyncHttpClientForDependencies, token, connectionId),
        (runtime, store, connections, credentials) => PersonalCloudSetupFactory.CreateSyncOnly(
            Path.Combine(runtime.DataDirectory, "personal-cloud-dispatch"), connections, credentials, store));

    internal static ICredentialStore CreateDefaultCredentialStore(OpenzaRuntimeContext runtime) =>
        OperatingSystem.IsWindows()
            ? new WindowsCredentialStore(runtime.CredentialNamespace)
            : new SecretToolCredentialStore(runtime.CredentialNamespace, runtime.DisplayName);
}

internal sealed class CliOutput(string format)
{
    private static readonly string[] TaskDetailColumns =
        ["id", "title", "space_id", "project_id", "status", "completed", "priority", "planned_on", "deadline_on", "notes", "labels", "revision"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public void Write<T>(
        T data,
        IEnumerable<string[]> textRows,
        IReadOnlyList<string>? tsvColumns = null,
        IEnumerable<string[]>? tsvRows = null)
    {
        if (format == "json") { Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = OpenzaCli.JsonSchemaVersion, data }, JsonOptions)); return; }
        var rows = textRows.ToList();
        if (format == "tsv")
        {
            if (tsvColumns is null || tsvRows is null)
            {
                throw new InvalidOperationException("A versioned TSV schema is required for this command.");
            }
            WriteTsv(tsvColumns, tsvRows);
            return;
        }
        foreach (var row in rows) Console.WriteLine(string.Join("  ", row));
    }

    public void WriteTaskDetails<T>(
        T data,
        string[] textValues,
        string[] tsvValues,
        DateTimeOffset? reminderAt,
        string? parentId,
        int childCount,
        DateTimeOffset? scheduledStart,
        DateTimeOffset? scheduledEnd,
        int? durationMinutes,
        string? repeat = null,
        DateOnly? nextRepeatOn = null)
    {
        if (format == "json")
        {
            Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = OpenzaCli.JsonSchemaVersion, data }, JsonOptions));
            return;
        }
        if (format == "tsv")
        {
            WriteTsv(TaskDetailColumns, [tsvValues]);
            return;
        }
        for (var index = 0; index < TaskDetailColumns.Length; index++)
        {
            Console.WriteLine($"{TaskDetailColumns[index]}  {textValues[index]}");
        }
        Console.WriteLine($"reminder_at  {reminderAt?.ToString("O") ?? ""}");
        Console.WriteLine($"parent_id  {parentId ?? ""}");
        Console.WriteLine($"child_count  {childCount.ToString(CultureInfo.InvariantCulture)}");
        Console.WriteLine($"scheduled_start  {scheduledStart?.ToString("O") ?? ""}");
        Console.WriteLine($"scheduled_end  {scheduledEnd?.ToString("O") ?? ""}");
        Console.WriteLine($"duration_minutes  {durationMinutes?.ToString(CultureInfo.InvariantCulture) ?? ""}");
        if (repeat is not null)
        {
            Console.WriteLine($"repeat  {repeat}");
            Console.WriteLine($"next_repeat_on  {nextRepeatOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? ""}");
        }
    }

    public void WriteError(int exitCode, string code, string message, object? partialData = null)
    {
        if (format == "json")
        {
            var error = new { code, message, exitCode, details = new[] { message } };
            var envelope = partialData is null
                ? (object)new { schemaVersion = OpenzaCli.JsonSchemaVersion, error }
                : new { schemaVersion = OpenzaCli.JsonSchemaVersion, error, data = partialData };
            Console.Error.WriteLine(JsonSerializer.Serialize(envelope, JsonOptions));
            return;
        }
        Console.Error.WriteLine(message);
    }
    private static void WriteTsv(IReadOnlyList<string> columns, IEnumerable<string[]> rows)
    {
        Console.WriteLine(string.Join('\t', new[] { "schema_version" }.Concat(columns)));
        foreach (var row in rows)
        {
            Console.WriteLine(string.Join('\t', new[] { "1" }.Concat(row).Select(EscapeTsv)));
        }
    }
    private static string EscapeTsv(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\t", "\\t", StringComparison.Ordinal)
        .Replace("\r", "\\r", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal);
}
