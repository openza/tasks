using System.Globalization;
using System.Text.Json;
using System.CommandLine;
using Openza.Tasks.Application.Sync;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

internal static partial class OpenzaCli
{
    private static Command BuildPersonalCloudCommand(Option<string> format, CliDependencies dependencies)
    {
        var command = new Command("personal-cloud", "Inspect and synchronize the saved Personal Cloud connection.");
        command.Subcommands.Add(BuildPersonalCloudStatusCommand(format, dependencies));
        command.Subcommands.Add(BuildPersonalCloudSyncCommand(format, dependencies));
        command.Subcommands.Add(BuildPersonalCloudConflictsCommand(format));
        command.Subcommands.Add(BuildPersonalCloudReplaceTasksCommand(format, dependencies));
        return command;
    }

    private static Command BuildPersonalCloudStatusCommand(Option<string> format, CliDependencies dependencies)
    {
        var command = new Command("status", "Read Personal Cloud connection, checkpoint, pending work and local errors.");
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var service = CreatePersonalCloudSyncService(context, dependencies);
            var connection = service.CurrentConnection;
            var initialService = service as IPersonalCloudInitialSyncProgressService;
            var dispatchService = service as IPersonalCloudReadOnlyDispatchStatusService;
            var initial = initialService is null ? null : await initialService.GetInitialSyncProgressAsync(cancellationToken);
            var dispatch = dispatchService is null ? null : await dispatchService.GetDispatchStatusReadOnlyAsync(cancellationToken);
            var checkpoint = connection is null ? (0L, (DateTimeOffset?)null) :
                await ((SqliteTaskStore)context.Store).GetPersonalCloudCheckpointStatusAsync(
                    connection.InstanceId, connection.DeviceId, cancellationToken);
            var pendingOutbox = connection is null ? 0L : await ((SqliteTaskStore)context.Store)
                .GetPendingPersonalCloudOutboxCountAsync(connection.InstanceId, connection.DeviceId, cancellationToken);
            var pendingProviderCommands = connection is null ? 0 : await ((SqliteTaskStore)context.Store)
                .GetPendingPersonalCloudProviderCommandCountAsync(connection.InstanceId, cancellationToken);
            var persistedFailures = connection is null ? [] : await ((SqliteTaskStore)context.Store)
                .GetPersonalCloudPersistedFailuresAsync(connection.InstanceId, connection.DeviceId, cancellationToken);
            var errors = new[] { initial?.ErrorCode, dispatch?.Code }.Concat(persistedFailures.Select(failure => failure.Code))
                .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray();
            var data = new
            {
                connected = connection is not null,
                lastSyncAt = checkpoint.Item2,
                checkpointSequence = checkpoint.Item1,
                pendingChanges = pendingOutbox,
                pendingProviderCommands,
                initialSync = initial,
                dispatchStatus = dispatch,
                persistedFailures,
                errors,
            };
            context.Output.Write(data,
                [["Connected", data.connected.ToString()], ["Last sync", data.lastSyncAt?.ToString("O", CultureInfo.InvariantCulture) ?? ""],
                 ["Pending changes", data.pendingChanges.ToString(CultureInfo.InvariantCulture)],
                 ["Pending provider commands", data.pendingProviderCommands.ToString(CultureInfo.InvariantCulture)],
                 ["Errors", string.Join(",", data.errors)]],
                ["connected", "last_sync_at", "checkpoint_sequence", "pending_changes", "pending_provider_commands", "initial_sync_phase", "dispatch_error", "persisted_failures", "errors"],
                [[data.connected.ToString().ToLowerInvariant(), data.lastSyncAt?.ToString("O", CultureInfo.InvariantCulture) ?? "",
                  data.checkpointSequence.ToString(CultureInfo.InvariantCulture), data.pendingChanges.ToString(CultureInfo.InvariantCulture),
                  data.pendingProviderCommands.ToString(CultureInfo.InvariantCulture), initial?.Phase.ToString().ToLowerInvariant() ?? "",
                  dispatch?.Code ?? "", JsonSerializer.Serialize(persistedFailures), string.Join(",", data.errors)]]);
            return Success;
        }, cancellationToken, readOnlyOverride: true));
        return command;
    }

    private static Command BuildPersonalCloudSyncCommand(Option<string> format, CliDependencies dependencies)
    {
        var yes = new Option<bool>("--yes") { Description = "Confirm provider and Personal Cloud writes for this sync." };
        var command = new Command("sync", "Run connected provider sync, Personal Cloud sync, and the provider bridge.");
        command.Options.Add(yes);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            if (!parseResult.GetValue(yes))
            {
                context.Output.WriteError(ConfirmationRequired, "confirmation_required",
                    "Personal Cloud sync may send queued cloud and provider changes. Re-run with --yes.");
                return ConfirmationRequired;
            }
            if (!IsProviderSyncPlatformSupported())
            {
                context.Output.WriteError(OperationRestricted, "operation_restricted",
                    "Personal Cloud CLI sync is supported only on Linux and Windows.");
                return OperationRestricted;
            }
            if (context.ConnectionStore.Load() is null)
            {
                context.Output.WriteError(OperationRestricted, "not_connected", "Personal Cloud is not connected.");
                return OperationRestricted;
            }
            if ((await context.Store.GetIntegrationsAsync(cancellationToken)).Any(integration =>
                    integration.Id == IntegrationIds.MicrosoftToDo && integration.IsConfigured && integration.IsActive))
            {
                context.Output.WriteError(OperationRestricted, "bridge_upgrade_required",
                    "CLI Personal Cloud sync is blocked while Microsoft To Do is active. The CLI cannot refresh that provider's catalog; use Desktop sync to preserve its availability.");
                return OperationRestricted;
            }

            var credentialStore = dependencies.CreateCredentialStore(context.Runtime);
            var cloud = CreatePersonalCloudSyncService(context, dependencies, credentialStore);
            var providerResolver = new CliConnectedSyncProviderResolver(context.Store, credentialStore, dependencies.CreateProvider);
            var service = new ConnectedSyncApplicationService(context.Store, providerResolver, context.Runtime, cloud);
            var result = await service.RunAsync(cancellationToken: cancellationToken);
            var providerFailure = result.Providers.FirstOrDefault(summary => !summary.Success);
            var timedOut = result.Phases.FirstOrDefault(phase => phase.Outcome == ConnectedSyncPhaseOutcome.TimedOut);
            var data = new
            {
                success = timedOut is null && result.PersonalCloudError is null && result.PersonalCloud?.BlockedCode is null && providerFailure is null,
                providers = result.Providers,
                personalCloud = result.PersonalCloud,
                providerBridge = result.ProviderBridge,
                notices = context.Store is Openza.Tasks.Core.Data.SqliteTaskStore local
                    ? (await local.GetSyncNoticesAsync(cancellationToken).ConfigureAwait(false)).Select(notice => notice.Message).ToArray() : [],
                error = timedOut is null ? result.PersonalCloudError : $"{timedOut.Phase} sync phase timed out.",
                errorCode = timedOut is null ? result.PersonalCloudErrorCode : "sync_timeout",
            };
            if (timedOut is not null)
            {
                var exitCode = MapPersonalCloudContractExitCode("sync_timeout");
                context.Output.WriteError(exitCode, "sync_timeout", WithPartialResults(data.error!, result), data);
                return exitCode;
            }
            if (result.PersonalCloudError is not null)
            {
                var code = result.PersonalCloudErrorCode ?? "sync_failed";
                var exitCode = MapPersonalCloudContractExitCode(code);
                context.Output.WriteError(exitCode, code, WithPartialResults(result.PersonalCloudError, result), data);
                return exitCode;
            }
            if (result.PersonalCloud?.BlockedCode is { } blockedCode)
            {
                var exitCode = MapPersonalCloudContractExitCode(blockedCode);
                var message = blockedCode == PersonalCloudSyncResult.LabelSpacesUpgradeCode ? PersonalCloudSyncResult.LabelSpacesUpgradeMessage :
                    blockedCode == PersonalCloudSyncResult.ProjectMoveUpgradeCode ? PersonalCloudSyncResult.ProjectMoveUpgradeMessage :
                    blockedCode == PersonalCloudSyncResult.TaskLinkWaitingCode ? PersonalCloudSyncResult.TaskLinkWaitingMessage :
                    blockedCode == PersonalCloudSyncResult.ProjectMoveConflictCode ? PersonalCloudSyncResult.ProjectMoveConflictMessage :
                    "Personal Cloud sync is blocked; inspect personal-cloud status for local error details.";
                context.Output.WriteError(exitCode, blockedCode, WithPartialResults(message, result), data);
                return exitCode;
            }
            if (providerFailure is not null)
            {
                var code = providerFailure.ErrorCode ?? "sync_failed";
                var exitCode = MapPersonalCloudContractExitCode(code);
                context.Output.WriteError(exitCode, code,
                    WithPartialResults($"{providerFailure.Provider} sync failed: {providerFailure.Error}", result), data);
                return exitCode;
            }
            context.Output.Write(data,
                [["Success", data.success.ToString()], ["Providers", result.Providers.Count.ToString(CultureInfo.InvariantCulture)],
                 ["Cloud pushed", (result.PersonalCloud?.PushedMutations ?? 0).ToString(CultureInfo.InvariantCulture)],
                 ["Cloud pulled", (result.PersonalCloud?.PulledChanges ?? 0).ToString(CultureInfo.InvariantCulture)],
                 ["Provider bridge", result.ProviderBridge?.Summary ?? "not run"],
                 ["Still waiting", (result.PersonalCloud?.RemainingChanges ?? 0).ToString(CultureInfo.InvariantCulture)],
                 ["Needs a decision", (result.PersonalCloud?.TaskConflictCount ?? 0).ToString(CultureInfo.InvariantCulture)], ["Error", ""]],
                ["success", "provider_count", "cloud_pushed", "cloud_pulled", "checkpoint", "bridge_confirmed", "bridge_rejected", "bridge_uncertain", "bridge_pending", "error"],
                [[data.success.ToString().ToLowerInvariant(), result.Providers.Count.ToString(CultureInfo.InvariantCulture),
                  (result.PersonalCloud?.PushedMutations ?? 0).ToString(CultureInfo.InvariantCulture),
                  (result.PersonalCloud?.PulledChanges ?? 0).ToString(CultureInfo.InvariantCulture),
                  (result.PersonalCloud?.Checkpoint ?? 0).ToString(CultureInfo.InvariantCulture),
                  (result.ProviderBridge?.Confirmed ?? 0).ToString(CultureInfo.InvariantCulture),
                  (result.ProviderBridge?.Rejected ?? 0).ToString(CultureInfo.InvariantCulture),
                  (result.ProviderBridge?.Uncertain ?? 0).ToString(CultureInfo.InvariantCulture),
                  (result.ProviderBridge?.Pending ?? 0).ToString(CultureInfo.InvariantCulture), ""]]);
            return Success;
        }, cancellationToken, readOnlyOverride: !parseResult.GetValue(yes)));
        return command;
    }

    private static string WithPartialResults(string message, ConnectedSyncResult result)
    {
        var steps = result.Providers.Select(provider =>
            $"{provider.Provider}: {(provider.Success ? "completed" : $"failed ({provider.Error})")}").ToList();
        steps.Add(result.PersonalCloud is { } cloud
            ? $"Personal Cloud: pushed {cloud.PushedMutations}, pulled {cloud.PulledChanges}, blocked {cloud.BlockedCode ?? "none"}"
            : $"Personal Cloud: {(result.PersonalCloudError is null ? "not run" : $"failed ({result.PersonalCloudError})")}");
        var delivery = result.Phases.FirstOrDefault(phase => phase.Phase == ConnectedSyncPhase.ProviderBridge);
        steps.Add("Provider bridge: " + delivery?.Outcome switch
        {
            ConnectedSyncPhaseOutcome.Succeeded => delivery.Detail,
            ConnectedSyncPhaseOutcome.Failed => $"failed ({delivery.Error})",
            ConnectedSyncPhaseOutcome.TimedOut => "timed out",
            _ => "not run",
        });
        return $"{message} Partial results: {string.Join("; ", steps)}";
    }

    private static Command BuildPersonalCloudConflictsCommand(Option<string> format)
    {
        var command = new Command("conflicts", "List or resolve Personal Cloud task conflicts.");
        var list = new Command("list", "List unresolved task conflicts.");
        list.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var conflicts = await context.Service.ListPersonalCloudTaskConflictsAsync(cancellationToken);
            context.Output.Write(conflicts,
                conflicts.Select(item => new[] { item.TaskId, item.Title, item.Fields.Count.ToString(CultureInfo.InvariantCulture), item.RevisionToken }),
                ["task_id", "title", "field_count", "revision_token"],
                conflicts.Select(item => new[] { item.TaskId, item.Title, item.Fields.Count.ToString(CultureInfo.InvariantCulture), item.RevisionToken }));
            return Success;
        }, cancellationToken, readOnlyOverride: true));
        command.Subcommands.Add(list);

        var taskId = new Argument<string>("task-id");
        var choice = new Option<string>("--choice") { Required = true, Description = "Resolution: keep-desktop or keep-cloud." };
        choice.Validators.Add(result =>
        {
            if (result.Tokens.Count > 0 && result.Tokens[0].Value is not ("keep-desktop" or "keep-cloud"))
                result.AddError("--choice must be keep-desktop or keep-cloud.");
        });
        var revision = new Option<string>("--revision") { Required = true, Description = "Current conflict revision token from conflicts list." };
        var resolve = new Command("resolve", "Resolve a task conflict by keeping the Desktop or Cloud version.");
        resolve.Arguments.Add(taskId);
        resolve.Options.Add(choice);
        resolve.Options.Add(revision);
        resolve.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var resolution = parseResult.GetValue(choice)!;
            await context.Service.ResolvePersonalCloudTaskConflictAsync(
                parseResult.GetValue(taskId)!, resolution == "keep-desktop", parseResult.GetValue(revision)!, cancellationToken);
            var data = new { taskId = parseResult.GetValue(taskId), choice = resolution, resolved = true };
            context.Output.Write(data, [[data.taskId!, data.choice, "true"]], ["task_id", "choice", "resolved"], [[data.taskId!, data.choice, "true"]]);
            return Success;
        }, cancellationToken, readOnlyOverride: false));
        command.Subcommands.Add(resolve);
        return command;
    }

    private static IPersonalCloudSyncService CreatePersonalCloudSyncService(
        CliContext context,
        CliDependencies dependencies,
        ICredentialStore? credentialStore = null) =>
        dependencies.CreatePersonalCloudSyncService(
            context.Runtime,
            (SqliteTaskStore)context.Store,
            context.ConnectionStore,
            credentialStore ?? dependencies.CreateCredentialStore(context.Runtime));
}
