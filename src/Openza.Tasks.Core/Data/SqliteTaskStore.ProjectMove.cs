using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

public sealed record ProjectMovePreview(string ProjectName, string TargetSpaceId, string TargetSpaceName,
    int TaskCount, int CompletedTaskCount, int SubtaskCount, int ChildProjectCount, IReadOnlyList<string> Labels,
    IReadOnlyList<string> NameClashes, string SourceSpaceName, bool HasLabelMerges)
{
    public IReadOnlyList<ProjectMoveBlockedTask> BlockedTasks { get; init; } = [];
}

public sealed record ProjectMoveBlockedTask(string TaskId, string TaskTitle, string ParentId, string ParentTitle)
{
    public string Message => $"'{TaskTitle}' is a subtask of '{ParentTitle}', which isn't in this project. Move or detach it first.";
}

public sealed partial class SqliteTaskStore
{
    private sealed record ProjectMoveLabel(LabelItem Source, string TargetId, bool CreateTarget, bool RemoveSource)
    {
        public bool Merges => Source.Id != TargetId && !CreateTarget;
    }

    private sealed record ProjectMovePlan(ProjectMovePreview Preview, IReadOnlyList<ProjectItem> Projects,
        IReadOnlyList<TaskItem> Tasks, IReadOnlyList<ProjectMoveLabel> Labels, IReadOnlySet<string> OrphanedTasks);

    public async Task<ProjectMovePreview> PreviewProjectMoveAsync(string projectId, string spaceId, string? name = null,
        CancellationToken cancellationToken = default, PersonalCloudConnectionProfile? cloud = null)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = ((SqliteConnection)connection).BeginTransaction(deferred: true);
        if (cloud is not null)
            await EnsureProjectMoveUnconflictedAsync(connection, cloud.InstanceId, projectId, cancellationToken).ConfigureAwait(false);
        return (await ReadProjectMovePlanAsync(connection, projectId, spaceId, name, cancellationToken).ConfigureAwait(false)).Preview;
    }

    public async Task<ProjectMovePreview> MoveProjectAsync(string projectId, string spaceId, string? name,
        PersonalCloudConnectionProfile? cloud, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (cloud is not null)
            await EnsureProjectMoveUnconflictedAsync(connection, cloud.InstanceId, projectId, cancellationToken).ConfigureAwait(false);
        var preview = await MoveProjectCoreAsync(connection, projectId, spaceId, name, cloud?.InstanceId, cloud?.DeviceId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return preview;
    }

    private static async Task EnsureProjectMoveUnconflictedAsync(SqliteConnection connection, string instanceId, string projectId,
        CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, "personal_cloud_task_conflicts", cancellationToken).ConfigureAwait(false)) return;
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM personal_cloud_task_conflicts
              WHERE instance_id=@i AND entity_id=@id AND json_extract(canonical_json,'$.operation') GLOB 'project.*')
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@id", projectId);
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0)
            throw new PersonalCloudK0ContractException("version_conflict", "Resolve this project's sync conflict first");
    }

    private async Task<ProjectMovePreview> MoveProjectCoreAsync(SqliteConnection connection, string projectId, string spaceId, string? name,
        string? instanceId, string? deviceId, CancellationToken cancellationToken, long? originalVersion = null)
    {
        var plan = await ReadProjectMovePlanAsync(connection, projectId, spaceId, name, cancellationToken).ConfigureAwait(false);
        if (plan.Preview.BlockedTasks.Count != 0)
            throw new PersonalCloudK0ContractException("version_conflict", plan.Preview.BlockedTasks[0].Message);
        if (plan.Preview.NameClashes.Count != 0)
            throw new PersonalCloudK0ContractException("version_conflict", "Project name already exists in the target Space: " +
                string.Join(", ", plan.Preview.NameClashes));

        var now = DateTimeOffset.UtcNow;
        var projectIds = plan.Projects.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var taskIds = plan.Tasks.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        if (instanceId is not null)
        {
            var version = originalVersion ?? await WorkspaceVersionAsync(connection, instanceId, "projects", projectId, cancellationToken).ConfigureAwait(false)
                ?? throw new PersonalCloudK0ContractException("pending_intents", "Publish this project before moving it.");
            var entry = await AppendWorkspaceMutationAsync(connection, instanceId, deviceId!, "project.move", projectId, version,
                new { spaceId, name = plan.Preview.ProjectName, labels = plan.Labels.Select(l => new { id = l.Source.Id, targetId = l.TargetId }) },
                cancellationToken).ConfigureAwait(false);
            await SaveTaskMoveDependenciesAsync(connection, instanceId, entry.MutationId,
                plan.Projects.SelectMany(project => new[] { project.SpaceId, project.ParentId })
                    .Concat(plan.Tasks.SelectMany(task => new[] { task.ProjectId, task.ParentId })), cancellationToken).ConfigureAwait(false);
            foreach (var (kind, id) in plan.Projects.Skip(1).Select(p => ("projects", p.Id))
                .Concat(plan.Tasks.Select(t => ("tasks", t.Id)))
                .Concat(plan.Labels.Where(l => l.Source.Id == l.TargetId || l.RemoveSource).Select(l => ("labels", l.Source.Id)))
                .Concat(plan.Labels.Where(l => l.CreateTarget).Select(l => ("labels", l.TargetId))).Distinct())
            {
                var current = kind == "tasks"
                    ? await ReadPersonalCloudEntityVersionAsync(connection, instanceId, id, cancellationToken).ConfigureAwait(false)
                    : await WorkspaceVersionAsync(connection, instanceId, kind, id, cancellationToken).ConfigureAwait(false);
                if (current is not null || kind == "labels")
                    await SaveIndirectWorkspaceVersionAsync(connection, instanceId, kind, id, entry.MutationId,
                        current ?? 0, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var project in plan.Projects)
            await UpsertProjectCoreAsync(connection, project with
            {
                SpaceId = spaceId, UpdatedAt = now,
                ParentId = project.Id == projectId ? null : project.ParentId,
                Name = project.Id == projectId ? plan.Preview.ProjectName : project.Name,
            }, cancellationToken).ConfigureAwait(false);
        foreach (var task in plan.Tasks)
            await WorkspaceExecuteAsync(connection, """
                UPDATE tasks SET space_id=@s,project_id=@p,parent_id=CASE WHEN @orphaned THEN NULL ELSE parent_id END,
                    updated_at=@at,revision=revision+1 WHERE id=@id
                """, cancellationToken, ("@s", spaceId), ("@id", task.Id), ("@at", now.ToUnixTimeMilliseconds()),
                ("@p", task.ProjectId is { } project && projectIds.Contains(project) ? project : null),
                ("@orphaned", plan.OrphanedTasks.Contains(task.Id))).ConfigureAwait(false);
        var labelIds = (await ReadLabelsAsync(connection, cancellationToken).ConfigureAwait(false)).Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var label in plan.Labels)
        {
            if (label.Source.Id == label.TargetId)
                await UpsertLabelCoreAsync(connection, label.Source with { SpaceId = spaceId }, cancellationToken).ConfigureAwait(false);
            else
            {
                if (labelIds.Add(label.TargetId))
                    await UpsertLabelCoreAsync(connection, label.Source with { Id = label.TargetId, SpaceId = spaceId }, cancellationToken).ConfigureAwait(false);
                await WorkspaceExecuteAsync(connection, """
                    INSERT OR IGNORE INTO task_labels(task_id,label_id)
                    SELECT task_id,@target FROM task_labels WHERE label_id=@source AND task_id IN(SELECT value FROM json_each(@tasks));
                    DELETE FROM task_labels WHERE label_id=@source AND task_id IN(SELECT value FROM json_each(@tasks));
                    """, cancellationToken, ("@source", label.Source.Id), ("@target", label.TargetId),
                    ("@tasks", JsonSerializer.Serialize(taskIds))).ConfigureAwait(false);
                if (label.RemoveSource)
                    await WorkspaceExecuteAsync(connection, "DELETE FROM labels WHERE id=@id", cancellationToken, ("@id", label.Source.Id)).ConfigureAwait(false);
            }
        }
        await MoveMicrosoftToDoProjectDestinationsAsync(connection, projectIds, spaceId, cancellationToken).ConfigureAwait(false);
        return plan.Preview;
    }

    private async Task<ProjectMovePlan> ReadProjectMovePlanAsync(SqliteConnection connection, string projectId, string spaceId, string? name,
        CancellationToken cancellationToken)
    {
        var projects = await ReadProjectsAsync(connection, null, true, cancellationToken).ConfigureAwait(false);
        var root = projects.FirstOrDefault(p => p.Id == projectId)
            ?? throw new PersonalCloudK0ContractException("entity_not_found", "The project does not exist.");
        var target = connection.CreateCommand();
        target.CommandText = """
            SELECT source.name,destination.name FROM spaces source CROSS JOIN spaces destination
            WHERE source.id=@source AND destination.id=@id AND destination.is_archived=0
            """;
        target.Parameters.AddWithValue("@source", root.SpaceId);
        target.Parameters.AddWithValue("@id", spaceId);
        string sourceName, targetName;
        await using (var reader = await target.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new PersonalCloudK0ContractException("entity_not_found", "The target Space is not available.");
            sourceName = reader.GetString(0);
            targetName = reader.GetString(1);
        }
        if (root.SpaceId == spaceId)
            throw new ArgumentException("Choose a different target Space.");
        name = name?.Trim() ?? root.Name;
        if (name.Length == 0 || System.Text.Encoding.UTF8.GetByteCount(name) > 512)
            throw new ArgumentException("Enter a project name of up to 512 UTF-8 bytes.");

        var children = projects.Where(p => p.SpaceId == root.SpaceId).ToLookup(p => p.ParentId, StringComparer.Ordinal);
        var movedProjects = new List<ProjectItem> { root };
        var projectIds = new HashSet<string>(StringComparer.Ordinal) { root.Id };
        for (var i = 0; i < movedProjects.Count; i++)
            foreach (var child in children[movedProjects[i].Id])
                if (projectIds.Add(child.Id)) movedProjects.Add(child);
        var allTasks = await ReadTasksAsync(connection, cancellationToken).ConfigureAwait(false);
        var sourceTasks = allTasks.Where(t => t.SpaceId == root.SpaceId).ToArray();
        var tasksById = allTasks.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var taskChildren = sourceTasks.ToLookup(t => t.ParentId, StringComparer.Ordinal);
        var movedTasks = sourceTasks.Where(t => t.ProjectId is { } project && projectIds.Contains(project)).ToList();
        var taskIds = movedTasks.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < movedTasks.Count; i++)
            foreach (var child in taskChildren[movedTasks[i].Id])
                if (taskIds.Add(child.Id)) movedTasks.Add(child);
        var orphanedTasks = movedTasks.Where(t => t.ParentId is { } parent && !tasksById.ContainsKey(parent))
            .Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var blockedTasks = movedTasks.Where(t => t.ParentId is { } parent && !taskIds.Contains(parent) && !orphanedTasks.Contains(t.Id))
            .Select(t => new ProjectMoveBlockedTask(t.Id, t.Title, t.ParentId!, tasksById[t.ParentId!].Title))
            .ToArray();
        var targetNames = projects.Where(p => p.SpaceId == spaceId).Select(p => p.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var clashes = movedProjects.Select(p => p.Id == projectId ? name : p.Name).Where(n => targetNames.Contains(n.Trim())).ToArray();
        var outsideLabels = allTasks.Where(t => !taskIds.Contains(t.Id)).SelectMany(t => t.Labels)
            .Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
        var targetLabels = (await ReadLabelsAsync(connection, cancellationToken).ConfigureAwait(false)).Where(l => l.SpaceId == spaceId)
            .OrderBy(l => l.Id, StringComparer.Ordinal).ToLookup(l => l.Name.Trim(), StringComparer.OrdinalIgnoreCase);
        var labels = movedTasks.SelectMany(t => t.Labels).Where(l => l.SpaceId == root.SpaceId).DistinctBy(l => l.Id)
            .Select(l =>
            {
                var match = targetLabels[l.Name.Trim()].FirstOrDefault();
                var shared = outsideLabels.Contains(l.Id);
                return new ProjectMoveLabel(l, match?.Id ?? (shared ? $"label_{Guid.NewGuid():N}" : l.Id),
                    shared && match is null, !shared && match is not null);
            }).ToArray();
        return new(new(name, spaceId, targetName, movedTasks.Count, movedTasks.Count(t => t.IsCompleted), movedTasks.Count(t => t.ParentId is not null && !orphanedTasks.Contains(t.Id)), movedProjects.Count - 1,
            labels.Select(l => l.Source.Name).ToArray(), clashes, sourceName, labels.Any(l => l.Merges)) { BlockedTasks = blockedTasks },
            movedProjects, movedTasks, labels, orphanedTasks);
    }

    private static Task MoveMicrosoftToDoProjectDestinationsAsync(SqliteConnection connection, IEnumerable<string> projectIds,
        string spaceId, CancellationToken cancellationToken) => WorkspaceExecuteAsync(connection, """
        UPDATE sync_routes AS r SET settings=(
            SELECT json_group_object(key,json(CASE WHEN json_extract(value,'$.ProjectId') IN(SELECT value FROM json_each(@projects))
                THEN json_set(value,'$.SpaceId',@s) ELSE value END)) FROM json_each(r.settings))
        WHERE id GLOB 'mstodo_list_destinations_*' AND json_valid(settings)
          AND EXISTS(SELECT 1 FROM json_each(r.settings) WHERE json_extract(value,'$.ProjectId') IN(SELECT value FROM json_each(@projects)))
        """, cancellationToken, ("@s", spaceId), ("@projects", JsonSerializer.Serialize(projectIds)));
}
