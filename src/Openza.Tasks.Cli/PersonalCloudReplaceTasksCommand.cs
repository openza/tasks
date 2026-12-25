using System.CommandLine;
using System.Globalization;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Services;

// "Replace this computer's tasks" with the Personal Cloud's (#251, design step 10).
internal static partial class OpenzaCli
{
    private static Command BuildPersonalCloudReplaceTasksCommand(Option<string> format, CliDependencies dependencies)
    {
        var yes = new Option<bool>("--yes") { Description = "Confirm replacing the tasks on this computer." };
        var dryRun = new Option<bool>("--dry-run") { Description = "Show what would change, and change nothing." };
        var command = new Command("replace-tasks",
            "Replace the tasks on this computer with your Personal Cloud's. Saves a restore point first; refused while changes wait to be sent.");
        command.Options.Add(yes);
        command.Options.Add(dryRun);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            if (context.ConnectionStore.Load() is null)
            {
                context.Output.WriteError(OperationRestricted, "not_connected", "Personal Cloud is not connected.");
                return OperationRestricted;
            }
            if (CreatePersonalCloudSyncService(context, dependencies) is not IPersonalCloudReplaceTasksService service)
            {
                context.Output.WriteError(OperationRestricted, "sync_unavailable", "Replacing tasks is not available in this build.");
                return OperationRestricted;
            }
            try
            {
                var preview = await service.PreviewReplaceTasksAsync(cancellationToken);
                if (parseResult.GetValue(dryRun))
                {
                    WriteReplacePreview(context.Output, preview, replaced: false);
                    return Success;
                }
                if (!parseResult.GetValue(yes))
                {
                    context.Output.WriteError(ConfirmationRequired, "confirmation_required",
                        $"{DescribeReplace(preview)} Nothing was changed. Re-run with --yes to replace them.", ReplaceData(preview, false));
                    return ConfirmationRequired;
                }
                try { await CreateBackupService(context).CreatePreReplaceBackupAsync(cancellationToken); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                {
                    context.Output.WriteError(UnexpectedError, "backup_failed",
                        "A restore point of the tasks on this computer could not be saved. Nothing was changed.");
                    return UnexpectedError;
                }
                var result = await service.ReplaceTasksAsync(preview, cancellationToken);
                if (result.CountsChanged)
                {
                    context.Output.WriteError(Conflict, "counts_changed",
                        $"The tasks changed while Openza was checking. {DescribeReplace(result.Preview)} Nothing was changed. Run the command again.",
                        ReplaceData(result.Preview, false));
                    return Conflict;
                }
                WriteReplacePreview(context.Output, result.Preview, replaced: true);
                return Success;
            }
            catch (PersonalCloudK0ContractException exception)
            {
                var exitCode = MapPersonalCloudContractExitCode(exception.Code);
                context.Output.WriteError(exitCode, exception.Code, exception.Message);
                return exitCode;
            }
        }, cancellationToken, readOnlyOverride: false));
        return command;
    }

    private static string DescribeReplace(PersonalCloudReplacePreview preview) =>
        $"{Tasks(preview.Removed)} only on this computer will be removed, and {Tasks(preview.Added)} from Personal Cloud will be added. " +
        $"{Tasks(preview.Kept)} in both places will take the Personal Cloud version.";

    private static string Tasks(int count) => count == 1 ? "1 task" : $"{count.ToString(CultureInfo.InvariantCulture)} tasks";

    private static object ReplaceData(PersonalCloudReplacePreview preview, bool replaced) => new
    {
        replaced,
        tasksHere = preview.TasksHere,
        tasksInCloud = preview.TasksInCloud,
        kept = preview.Kept,
        removed = preview.Removed,
        added = preview.Added,
    };

    private static void WriteReplacePreview(CliOutput output, PersonalCloudReplacePreview preview, bool replaced)
    {
        string N(int value) => value.ToString(CultureInfo.InvariantCulture);
        output.Write(ReplaceData(preview, replaced),
            [["Replaced", replaced.ToString()], ["Tasks here", N(preview.TasksHere)], ["Tasks in Personal Cloud", N(preview.TasksInCloud)],
             ["Removed from this computer", N(preview.Removed)], ["Added from Personal Cloud", N(preview.Added)], ["In both places", N(preview.Kept)]],
            ["replaced", "tasks_here", "tasks_in_cloud", "removed", "added", "kept"],
            [[replaced.ToString().ToLowerInvariant(), N(preview.TasksHere), N(preview.TasksInCloud), N(preview.Removed), N(preview.Added), N(preview.Kept)]]);
    }
}
