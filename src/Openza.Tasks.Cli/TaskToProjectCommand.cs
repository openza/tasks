using System.CommandLine;
using System.Globalization;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Core.Models;

internal static partial class OpenzaCli
{
    private static Command BuildTaskToProjectCommand(Option<string> format)
    {
        var id = new Argument<string>("id") { Description = "The task whose checklist items become the project's tasks." };
        var dryRun = new Option<bool>("--dry-run") { Description = "Show the project name, the items that move and stay, and what is not carried over, without writing or making a restore point." };
        var revision = new Option<long?>("--revision") { Description = "Expected task revision for conflict detection." };
        var command = new Command("to-project",
            "Turn a task with checklist items into a project. Makes a restore point first; the task goes to Recently deleted unless it is linked to another app.");
        command.Arguments.Add(id);
        command.Options.Add(dryRun);
        command.Options.Add(revision);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(parseResult, format, async context =>
        {
            var taskId = parseResult.GetValue(id)!;
            if (parseResult.GetValue(dryRun))
            {
                var plan = await context.Service.PreviewTaskToProjectAsync(taskId, parseResult.GetValue(revision), cancellationToken);
                WriteTaskToProject(context.Output, plan, null);
                return Success;
            }
            var result = await context.Service.TurnTaskIntoProjectAsync(taskId, parseResult.GetValue(revision),
                CreateBackupService(context), cancellationToken);
            WriteTaskToProject(context.Output, result.Plan, result);
            return Success;
        }, cancellationToken, readOnlyOverride: parseResult.GetValue(dryRun)));
        return command;
    }

    private static void WriteTaskToProject(CliOutput output, TaskToProjectPlan plan, TaskToProjectResult? result)
    {
        var dryRun = result is null;
        var moved = plan.Moves.Select(move => move.Id).ToArray();
        var kept = plan.Kept.Select(item => item.Id).ToArray();
        var data = new
        {
            dryRun,
            taskId = plan.TaskId,
            projectId = result?.ProjectId,
            projectName = plan.ProjectName,
            spaceId = plan.SpaceId,
            movedTaskIds = moved,
            keptTaskIds = kept,
            moves = plan.Moves.Select(move => new
            {
                id = move.Id, title = move.Title, parentId = move.ParentId,
                status = StatusName(move.Status), completed = move.Completed,
            }),
            kept = plan.Kept.Select(item => new { id = item.Id, title = item.Title, linkedTo = item.LinkedTo }),
            originalDeleted = result?.OriginalDeleted ?? plan.DeletesOriginal,
            restorePoint = result?.RestorePoint,
            notCarriedOver = plan.NotCarriedOver,
            linkedTo = plan.LinkedTo,
        };
        var text = new List<string[]>
        {
            new[] { dryRun ? $"Turn into project: {plan.ProjectName}" : $"Created project: {plan.ProjectName}  {result!.ProjectId}" },
            new[] { dryRun ? $"Moves ({moved.Length}):" : $"Moved ({moved.Length}):" },
        };
        text.AddRange(plan.Moves.Select(move => new[]
        {
            $"  {move.Id}  {move.Title}  {(move.Completed ? "finished, " : "")}{StatusName(move.Status)}{(move.ParentId is null ? "" : $", under {move.ParentId}")}",
        }));
        if (kept.Length > 0)
        {
            text.Add([$"Stays under the task ({kept.Length}):"]);
            text.AddRange(plan.Kept.Select(item => new[] { $"  {item.Id}  {item.Title}  linked to {item.LinkedTo}" }));
        }
        text.Add([plan.DeletesOriginal
            ? dryRun ? "The task goes to Recently deleted." : "The task is in Recently deleted."
            : plan.LinkedTo is not null ? $"The task stays, linked to {plan.LinkedTo}." : "The task stays, with the items that cannot move."]);
        if (plan.NotCarriedOver.Count > 0)
            text.Add([$"Not carried over: {string.Join(", ", plan.NotCarriedOver)}"]);
        if (result is not null)
            text.Add([$"Restore point: {result.RestorePoint}"]);
        output.Write(data, text,
            ["dry_run", "task_id", "project_id", "project_name", "moved_count", "kept_count", "original_deleted", "restore_point", "not_carried_over"],
            [[dryRun.ToString().ToLowerInvariant(), plan.TaskId, result?.ProjectId ?? "", plan.ProjectName,
                moved.Length.ToString(CultureInfo.InvariantCulture), kept.Length.ToString(CultureInfo.InvariantCulture),
                data.originalDeleted.ToString().ToLowerInvariant(), result?.RestorePoint ?? "", string.Join(",", plan.NotCarriedOver)]]);
    }

    private static string StatusName(TaskWorkflowStatus status) => status.ToString().ToLowerInvariant();
}
