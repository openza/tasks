using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.Models;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Core.Sync;

namespace Openza.Tasks.Core.Data;

public sealed partial class SqliteTaskStore
{
    public async Task SavePersonalCloudWorkspaceCapabilitiesAsync(string instanceId, bool workspace, bool providerCatalog, CancellationToken cancellationToken = default, int providerCatalogProtocolVersion = 1)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, """
            INSERT INTO personal_cloud_workspace_capabilities(instance_id,workspace,provider_catalog) VALUES(@i,@w,@p)
            ON CONFLICT(instance_id) DO UPDATE SET workspace=excluded.workspace,provider_catalog=excluded.provider_catalog
            """, cancellationToken, ("@i", instanceId), ("@w", workspace ? 1 : 0), ("@p", providerCatalog ? providerCatalogProtocolVersion : 0)).ConfigureAwait(false);
    }

    public async Task<bool> SupportsPersonalCloudWorkspaceAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await WorkspaceEnabledAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> HasPersonalCloudWorkspaceBaselineAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand(); command.CommandText = "SELECT hydrated FROM personal_cloud_workspace_capabilities WHERE instance_id=@i";
        command.Parameters.AddWithValue("@i", instanceId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 1;
    }

    public async Task<bool> IsPersonalCloudChecklistOrderHydratedAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT checklist_order_hydrated FROM personal_cloud_workspace_capabilities WHERE instance_id=@i";
        command.Parameters.AddWithValue("@i", instanceId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 1;
    }

    public async Task MarkPersonalCloudChecklistOrderHydratedAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_workspace_capabilities SET checklist_order_hydrated=1 WHERE instance_id=@i",
            cancellationToken, ("@i", instanceId)).ConfigureAwait(false);
    }

    // Metadata received from the cloud is a safe descriptor; metadata written by this desktop is not.
    private static K0SafeSourceDescriptor? StoredSourceDescriptor(string? metadata)
    {
        if (string.IsNullOrWhiteSpace(metadata)) return null;
        try { return PersonalCloudK0Codec.Deserialize<K0SafeSourceDescriptor>(metadata); }
        catch (Exception error) when (error is JsonException or PersonalCloudK0ContractException) { return null; }
    }

    private static async Task<bool> WorkspaceEnabledAsync(SqliteConnection connection, string instanceId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT workspace FROM personal_cloud_workspace_capabilities WHERE instance_id=@i";
        command.Parameters.AddWithValue("@i", instanceId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 1;
    }

    public async Task<bool> SupportsPersonalCloudProviderScopesAsync(string instanceId, CancellationToken cancellationToken = default)
        => await GetPersonalCloudProviderCatalogProtocolVersionAsync(instanceId, cancellationToken).ConfigureAwait(false) == 2;

    public async Task<int> GetPersonalCloudProviderCatalogProtocolVersionAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand(); command.CommandText = "SELECT provider_catalog FROM personal_cloud_workspace_capabilities WHERE instance_id=@i";
        command.Parameters.AddWithValue("@i", instanceId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task<IReadOnlyList<JsonElement>> GetPersonalCloudWorkspaceRecordsAsync(string instanceId, string kind, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT canonical_json FROM personal_cloud_workspace_records WHERE instance_id=@i AND kind=@k ORDER BY entity_id";
        command.Parameters.AddWithValue("@i", instanceId); command.Parameters.AddWithValue("@k", kind);
        var records = new List<JsonElement>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            using var document = JsonDocument.Parse(reader.GetString(0)); records.Add(document.RootElement.Clone());
        }
        return records;
    }

    private static async Task<bool> SaveWorkspaceRecordAsync(SqliteConnection connection, string instanceId, string kind, JsonElement item, CancellationToken cancellationToken)
    {
        if (kind == "tasks")
        {
            var existing = connection.CreateCommand(); existing.CommandText = "SELECT entity_version FROM personal_cloud_entity_versions WHERE instance_id=@i AND product='tasks' AND entity_id=@id";
            existing.Parameters.AddWithValue("@i", instanceId); existing.Parameters.AddWithValue("@id", WText(item, "id")!);
            var version = await existing.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (version is not null and not DBNull && Convert.ToInt64(version) > item.GetProperty("entityVersion").GetInt64()) return false;
        }
        if (kind is "spaces" or "projects" or "tasks" && WText(item, "deletedAt") is null)
        {
            var previous = await ReadWorkspaceRecordAsync(connection, instanceId, kind, WText(item, "id")!, cancellationToken).ConfigureAwait(false);
            if (previous is { } record && WText(record, "deletedAt") is not null) return false;
        }
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO personal_cloud_workspace_records(instance_id,kind,entity_id,entity_version,canonical_json)
            VALUES(@i,@k,@e,@v,@j) ON CONFLICT(instance_id,kind,entity_id) DO UPDATE SET
              entity_version=excluded.entity_version,canonical_json=excluded.canonical_json
            WHERE personal_cloud_workspace_records.entity_version<excluded.entity_version
            """;
        command.Parameters.AddWithValue("@i", instanceId); command.Parameters.AddWithValue("@k", kind);
        command.Parameters.AddWithValue("@e", WText(item, "id")!); command.Parameters.AddWithValue("@v", item.GetProperty("entityVersion").GetInt64());
        command.Parameters.AddWithValue("@j", PersonalCloudK0Codec.Canonicalize(item.GetRawText()));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private static async Task<bool> HasPendingWorkspaceOverlayAsync(SqliteConnection connection, string instanceId, string id, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM personal_cloud_outbox WHERE instance_id=@i AND entity_id=@e
              AND acknowledged_at IS NULL AND operation NOT IN('source.refreshSnapshot','externalCommand.confirm','externalCommand.reject','externalCommand.cancel'))
              OR EXISTS(SELECT 1 FROM personal_cloud_task_conflicts WHERE instance_id=@i AND entity_id=@e)
              OR EXISTS(SELECT 1 FROM personal_cloud_workspace_indirect_versions v JOIN personal_cloud_outbox o ON o.mutation_id=v.mutation_id
                WHERE v.instance_id=@i AND v.entity_id=@e AND v.entity_version>0 AND o.acknowledged_at IS NULL)
              OR EXISTS(SELECT 1 FROM personal_cloud_workspace_indirect_versions v JOIN personal_cloud_task_conflicts c ON c.mutation_id=v.mutation_id
                WHERE v.instance_id=@i AND v.entity_id=@e AND v.entity_version>0)
            """;
        command.Parameters.AddWithValue("@i", instanceId); command.Parameters.AddWithValue("@e", id);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    private static async Task<Dictionary<string, string>> ReadProviderOwnedTaskTitlesAsync(
        SqliteConnection connection, IEnumerable<string> taskIds, CancellationToken cancellationToken)
    {
        var ids = taskIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return new(StringComparer.Ordinal);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.id,t.title FROM tasks t
            WHERE t.id IN(SELECT value FROM json_each(@ids))
              AND (t.integration_id<>@local OR t.provider_connection_id IS NOT NULL OR t.external_id IS NOT NULL
                OR t.source_integration_id IS NOT NULL OR t.source_connection_id IS NOT NULL
                OR t.source_external_id IS NOT NULL OR t.source_provider_task_id IS NOT NULL
                OR EXISTS(SELECT 1 FROM pending_task_title_updates p WHERE p.task_id=t.id)
                OR EXISTS(SELECT 1 FROM failed_provider_writes f WHERE f.task_id=t.id
                    AND f.type='title-update' AND f.retry_count>=@max_retry))
            """;
        command.Parameters.AddWithValue("@ids", JsonSerializer.Serialize(ids));
        command.Parameters.AddWithValue("@local", IntegrationIds.Local);
        command.Parameters.AddWithValue("@max_retry", TaskSyncEngine.MaxProviderWriteAttempts);
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            titles.Add(reader.GetString(0), reader.GetString(1));
        return titles;
    }

    private static async Task<HashSet<string>> ReadTitleUpdateIntentTaskIdsAsync(
        SqliteConnection connection, IEnumerable<string> taskIds, CancellationToken cancellationToken)
    {
        var ids = taskIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return new(StringComparer.Ordinal);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT task_id FROM pending_task_title_updates
            WHERE task_id IN(SELECT value FROM json_each(@ids))
            UNION
            SELECT task_id FROM failed_provider_writes
            WHERE type='title-update' AND retry_count>=@max_retry
              AND task_id IN(SELECT value FROM json_each(@ids))
            """;
        command.Parameters.AddWithValue("@ids", JsonSerializer.Serialize(ids));
        command.Parameters.AddWithValue("@max_retry", TaskSyncEngine.MaxProviderWriteAttempts);
        var taskIdsWithIntent = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            taskIdsWithIntent.Add(reader.GetString(0));
        return taskIdsWithIntent;
    }

    private static async Task<bool> ShouldPreserveDeferredProviderOpenAsync(SqliteConnection connection, string instanceId,
        string id, DateTimeOffset? cloudCompletedAt, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(
              SELECT 1 FROM tasks t
              JOIN personal_cloud_provider_observed_reopens q ON q.task_id=t.id AND q.instance_id=@i
              WHERE t.id=@e AND t.completion_state='open' AND q.observation='reopen'
                AND (@completed_at IS NULL OR q.observed_at>@completed_at))
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@e", id);
        command.Parameters.AddWithValue("@completed_at", cloudCompletedAt is { } completed
            ? completed.ToUnixTimeMilliseconds()
            : DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    private static async Task<bool> HasProviderObservationAsync(SqliteConnection connection, string instanceId, string taskId,
        string observation, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM personal_cloud_provider_observed_reopens WHERE instance_id=@i AND task_id=@e AND observation=@o)";
        command.Parameters.AddWithValue("@i", instanceId); command.Parameters.AddWithValue("@e", taskId); command.Parameters.AddWithValue("@o", observation);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    private async Task ApplyWorkspacePayloadAsync(SqliteConnection connection, string instanceId, JsonElement payload, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, TaskItem>? priorTasks = null, bool applyStoredTask = false, JsonElement? bootstrapLabels = null, bool applyStoredMetadata = false,
        IReadOnlySet<string>? restorableIds = null, bool ownEcho = false)
    {
        // Store every complete server record atomically. While delivery is pending, domain
        // rows retain their optimistic overlay; its exact outbox envelope remains authoritative.
        foreach (var item in payload.GetProperty("spaces").EnumerateArray())
        {
            if (!applyStoredMetadata && !await SaveWorkspaceRecordAsync(connection, instanceId, "spaces", item, cancellationToken).ConfigureAwait(false)) continue;
            if (await HasPendingWorkspaceOverlayAsync(connection, instanceId, WText(item, "id")!, cancellationToken).ConfigureAwait(false)) continue;
            await WorkspaceExecuteAsync(connection, """
                INSERT INTO spaces(id,name,color,icon,sort_order,is_archived,created_at,updated_at) VALUES(@id,@n,@c,@ic,@o,@a,@cr,@u)
                ON CONFLICT(id) DO UPDATE SET name=excluded.name,color=excluded.color,icon=excluded.icon,
                  sort_order=excluded.sort_order,is_archived=excluded.is_archived,created_at=excluded.created_at,updated_at=excluded.updated_at
                """, cancellationToken, ("@id", WText(item, "id")), ("@n", WText(item, "name")), ("@c", WText(item, "color")),
                ("@ic", WText(item, "icon")), ("@o", item.GetProperty("sortOrder").GetInt32()),
                ("@a", WText(item, "deletedAt") is not null || item.GetProperty("isArchived").GetBoolean() ? 1 : 0),
                ("@cr", WDate(item, "createdAt")), ("@u", WDate(item, "updatedAt"))).ConfigureAwait(false);
        }
        if (bootstrapLabels is not null || payload.TryGetProperty("labels", out _))
        {
            foreach (var label in (bootstrapLabels ?? payload.GetProperty("labels")).EnumerateArray())
                await ApplyWorkspaceLabelAsync(connection, instanceId, label, cancellationToken, applyStoredMetadata).ConfigureAwait(false);
        }
        foreach (var item in payload.GetProperty("projects").EnumerateArray())
        {
            if (!applyStoredMetadata && !await SaveWorkspaceRecordAsync(connection, instanceId, "projects", item, cancellationToken).ConfigureAwait(false)) continue;
            if (await HasPendingWorkspaceOverlayAsync(connection, instanceId, WText(item, "id")!, cancellationToken).ConfigureAwait(false)) continue;
            if (WText(item, "deletedAt") is not null)
            {
                // The complete task array clears assignments later in this same transaction.
                // Retain a hidden archived FK target while a local optimistic task still refers to it.
                await WorkspaceExecuteAsync(connection, "UPDATE projects SET is_archived=1,status='archived' WHERE id=@id", cancellationToken, ("@id", WText(item, "id"))).ConfigureAwait(false);
                continue;
            }
            await WorkspaceExecuteAsync(connection, """
                INSERT INTO projects(id,space_id,integration_id,name,description,color,icon,parent_id,sort_order,status,is_archived,is_favorite,created_at,updated_at)
                VALUES(@id,@s,'openza_tasks',@n,@d,@c,@ic,@p,@o,@st,@a,@f,@cr,@u)
                ON CONFLICT(id) DO UPDATE SET space_id=excluded.space_id,name=excluded.name,description=excluded.description,color=excluded.color,
                  icon=excluded.icon,parent_id=excluded.parent_id,sort_order=excluded.sort_order,status=excluded.status,
                  is_archived=excluded.is_archived,is_favorite=excluded.is_favorite,created_at=excluded.created_at,updated_at=excluded.updated_at
                """, cancellationToken, ("@id", WText(item, "id")), ("@s", WText(item, "spaceId")), ("@n", WText(item, "name")),
                ("@d", WText(item, "description")), ("@c", WText(item, "color")), ("@ic", WText(item, "icon")), ("@p", WText(item, "parentId")),
                ("@o", item.GetProperty("sortOrder").GetInt32()), ("@st", WText(item, "status")), ("@a", WText(item, "status") == "archived" ? 1 : 0),
                ("@f", item.GetProperty("isFavorite").GetBoolean() ? 1 : 0), ("@cr", WDate(item, "createdAt")), ("@u", WDate(item, "updatedAt"))).ConfigureAwait(false);
            await MoveMicrosoftToDoProjectDestinationsAsync(connection, [WText(item, "id")!], WText(item, "spaceId")!, cancellationToken).ConfigureAwait(false);
        }
        var existing = priorTasks ?? (payload.GetProperty("tasks").GetArrayLength() == 0 ? new Dictionary<string, TaskItem>() :
            (await ReadTasksAsync(connection, cancellationToken).ConfigureAwait(false)).ToDictionary(t => t.Id, StringComparer.Ordinal));
        var titleIntentTaskIds = await ReadTitleUpdateIntentTaskIdsAsync(connection,
            payload.GetProperty("tasks").EnumerateArray().Select(item => WText(item, "id")!), cancellationToken).ConfigureAwait(false);
        foreach (var item in payload.GetProperty("tasks").EnumerateArray())
        {
            var id = WText(item, "id")!;
            // Changes arrive in order, so the link counts even when this computer's own newer edits keep the rest of the record out.
            // A removed link left here would turn a later completion into a request to the connected app. A new link skipped here,
            // as when a task is added and ticked before the next sync, would lose that completion's request.
            if (!applyStoredTask && WText(item, "deletedAt") is null)
            {
                var link = item.GetProperty("source");
                if (link.ValueKind == JsonValueKind.Null)
                    await RemoveBridgeSourceAsync(connection, instanceId, id, cancellationToken).ConfigureAwait(false);
                else if (!await HasProviderObservationAsync(connection, instanceId, id, ProviderObservations.Unlink, cancellationToken).ConfigureAwait(false))
                    await SaveBridgeSourceAsync(connection, instanceId, id,
                        PersonalCloudK0Codec.Deserialize<K0SafeSourceDescriptor>(link.GetRawText()), cancellationToken).ConfigureAwait(false);
            }
            if (!applyStoredTask && !await SaveWorkspaceRecordAsync(connection, instanceId, "tasks", item, cancellationToken).ConfigureAwait(false)) continue;
            var version = item.GetProperty("entityVersion").GetInt64();
            await UpsertPersonalCloudEntityVersionAsync(connection, instanceId, id, version, cancellationToken).ConfigureAwait(false);
            if (await HasPendingWorkspaceOverlayAsync(connection, instanceId, id, cancellationToken).ConfigureAwait(false)) continue;
            if (WText(item, "deletedAt") is not null)
            {
                await WorkspaceExecuteAsync(connection, """
                    INSERT INTO personal_cloud_tombstones(instance_id,product,entity_id,entity_version,deleted_at,purge_after)
                    VALUES(@i,'tasks',@e,@v,@d,NULL) ON CONFLICT(instance_id,product,entity_id) DO UPDATE SET
                      entity_version=excluded.entity_version,deleted_at=excluded.deleted_at
                    """, cancellationToken, ("@i", instanceId), ("@e", id), ("@v", version), ("@d", WDate(item, "deletedAt"))).ConfigureAwait(false);
                if (restorableIds?.Contains(id) != true) continue;
            }
            var sourceJson = item.GetProperty("source");
            var source = sourceJson.ValueKind == JsonValueKind.Null ? null : PersonalCloudK0Codec.Deserialize<K0SafeSourceDescriptor>(sourceJson.GetRawText());
            var projectId = WText(item, "projectId");
            // Deleting a project clears it only from live cloud tasks, so a deleted task can still name it.
            if (projectId is not null && WText(item, "deletedAt") is not null &&
                !await IsLiveWorkspaceProjectAsync(connection, instanceId, projectId, cancellationToken).ConfigureAwait(false))
                projectId = null;
            existing.TryGetValue(id, out var prior);
            var cloudCompletedAt = WText(item, "completionState") == "completed" ? WMoment(item, "completedAt") : null;
            var preserveDeferredProviderOpen = await ShouldPreserveDeferredProviderOpenAsync(connection, instanceId, id,
                cloudCompletedAt, cancellationToken).ConfigureAwait(false);
            // Until the cloud accepts what this computer saw in the connected app, its older facts must not undo it here.
            var preserveCompletion = cloudCompletedAt is null && prior?.CompletionState == TaskCompletionState.Completed &&
                await HasProviderObservationAsync(connection, instanceId, id, ProviderObservations.Completed, cancellationToken).ConfigureAwait(false);
            var cloudSource = source;
            if (source is not null && await HasProviderObservationAsync(connection, instanceId, id, ProviderObservations.Unlink, cancellationToken).ConfigureAwait(false))
                source = null;
            var priorSource = prior is null ? null : PersonalCloudK0Mapper.CreateSafeSourceDescriptor(prior);
            var sameSource = source is not null && priorSource is not null && source.IntegrationKind == priorSource.IntegrationKind && source.ExternalIdHash == priorSource.ExternalIdHash;
            var preserveProviderTitle = prior is not null && (sameSource || titleIntentTaskIds.Contains(id));
            var task = (prior ?? new TaskItem { Id = id }) with
            {
                SpaceId = WText(item, "spaceId")!, ProjectId = projectId, ParentId = WText(item, "parentId"),
                Title = preserveProviderTitle ? prior!.Title : WText(item, "title")!, CompletionState = preserveCompletion ? TaskCompletionState.Completed : preserveDeferredProviderOpen ? TaskCompletionState.Open : TaskStatusExtensions.CompletionFromStorageValue(WText(item, "completionState")),
                WorkflowStatus = TaskStatusExtensions.WorkflowFromStorageValue(WText(item, "workflowStatus")), Priority = item.GetProperty("priority").GetInt32(),
                PlannedOn = WDay(item, "plannedOn"), PlannedAt = WMoment(item, "plannedAt"), DeadlineOn = WDay(item, "deadlineOn"), DeadlineAt = WMoment(item, "deadlineAt"),
                ScheduledStart = WMoment(item, "scheduledStart"), ScheduledEnd = WMoment(item, "scheduledEnd"),
                DurationMinutes = item.GetProperty("durationMinutes").ValueKind == JsonValueKind.Null ? null : item.GetProperty("durationMinutes").GetInt32(),
                RecurrenceRule = WText(item, "recurrenceRule"), Notes = WText(item, "notes"), CompletedAt = preserveCompletion ? prior!.CompletedAt : preserveDeferredProviderOpen ? null : WMoment(item, "completedAt"),
                CreatedAt = WMoment(item, "createdAt")!.Value,
                UpdatedAt = item.TryGetProperty("updatedAt", out _) ? WMoment(item, "updatedAt") : prior?.UpdatedAt,
                Revision = (prior?.Revision ?? 0) + 1,
                SourceIntegrationId = source?.IntegrationKind, SourceExternalId = sameSource ? prior?.SourceExternalId : null,
                SourceConnectionId = sameSource ? prior?.SourceConnectionId : null, SourceProviderTaskId = sameSource ? prior?.SourceProviderTaskId : null,
                SourceUrl = source?.SourceUrl, SourceTitle = source?.Title, SourceDescription = source?.Description, SourceProjectName = source?.ProjectName,
                SourcePriority = source?.Priority, SourcePlannedOn = source?.PlannedOn is null ? null : DateOnly.ParseExact(source.PlannedOn, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                SourcePlannedAt = source?.PlannedAt is null ? null : ParseProtocolTimestamp(source.PlannedAt),
                SourceDeadlineOn = source?.DeadlineOn is null ? null : DateOnly.ParseExact(source.DeadlineOn, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                SourceDeadlineAt = source?.DeadlineAt is null ? null : ParseProtocolTimestamp(source.DeadlineAt),
                SourceMetadataJson = source is null ? null : PersonalCloudK0Codec.Serialize(source),
            };
            // Only a reader that asked for checklist order receives it; without the key the local order stays.
            var cloudChecklistOrder = item.TryGetProperty("checklistOrder", out var orderValue);
            if (cloudChecklistOrder)
                task = task with { ChecklistOrder = orderValue.ValueKind == JsonValueKind.Null ? null : orderValue.GetInt64() };
            var labels = item.GetProperty("labels").EnumerateArray().Select(l => new LabelItem
            {
                Id = WText(l, "id")!, Name = WText(l, "name")!, IntegrationId = IntegrationIds.Local,
            }).ToArray();
            // Our own echo can carry more than the mutation root (a tree move), so each
            // task keeps its revision when the server record adds nothing new to it.
            // Source metadata written on this desktop has another shape than the echoed one,
            // so an unchanged source is recognised by its safe descriptor instead.
            var storedSource = StoredSourceDescriptor(prior?.SourceMetadataJson) ?? (sameSource ? priorSource : null);
            var compared = storedSource is not null && source is not null && source with { RefreshedAt = storedSource.RefreshedAt } == storedSource
                ? task with
                {
                    SourceUrl = prior!.SourceUrl, SourceTitle = prior.SourceTitle, SourceDescription = prior.SourceDescription,
                    SourceProjectName = prior.SourceProjectName, SourcePriority = prior.SourcePriority,
                    SourcePlannedOn = prior.SourcePlannedOn, SourcePlannedAt = prior.SourcePlannedAt,
                    SourceDeadlineOn = prior.SourceDeadlineOn, SourceDeadlineAt = prior.SourceDeadlineAt,
                    SourceMetadataJson = prior.SourceMetadataJson,
                }
                : task;
            var preserveRevision = ownEcho && prior is not null &&
                (compared with
                {
                    PlannedOn = NormalizeDatePair(task.PlannedOn, task.PlannedAt).Date,
                    DeadlineOn = NormalizeDatePair(task.DeadlineOn, task.DeadlineAt).Date,
                    UpdatedAt = prior.UpdatedAt,
                    Revision = prior.Revision,
                }) == prior &&
                labels.Select(l => (l.Id, l.Name)).ToHashSet().SetEquals(prior.Labels.Select(l => (l.Id, l.Name)));
            await UpsertTaskCoreAsync(connection, task, cancellationToken, preserveRevision: preserveRevision).ConfigureAwait(false);
            if (cloudChecklistOrder && prior is not null && prior.ChecklistOrder != task.ChecklistOrder)
                await WorkspaceExecuteAsync(connection, "UPDATE tasks SET checklist_order=@o WHERE id=@id", cancellationToken,
                    ("@id", id), ("@o", task.ChecklistOrder is { } order ? order : DBNull.Value)).ConfigureAwait(false);
            await ApplyCloudReminderAsync(connection, instanceId, id, item, cancellationToken).ConfigureAwait(false);
            await SetTaskLabelsCoreAsync(connection, id, labels, cancellationToken).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "INSERT OR IGNORE INTO personal_cloud_replica_entities(instance_id,product,entity_id) VALUES(@i,'tasks',@e)", cancellationToken, ("@i", instanceId), ("@e", id)).ConfigureAwait(false);
            if (cloudSource is not null) await SaveBridgeSourceAsync(connection, instanceId, id, cloudSource, cancellationToken).ConfigureAwait(false);
            else await RemoveBridgeSourceAsync(connection, instanceId, id, cancellationToken).ConfigureAwait(false);
        }
        foreach (var kind in new[] { "scopes", "catalog", "intents", "routes" })
        foreach (var item in payload.TryGetProperty(kind, out var array) ? array.EnumerateArray() : Enumerable.Empty<JsonElement>())
        {
            await SaveWorkspaceRecordAsync(connection, instanceId, kind, item, cancellationToken).ConfigureAwait(false);
            if (kind == "intents" && WText(item, "state") is "confirmed" or "rejected")
                await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_provider_intent_actions SET phase='settled' WHERE instance_id=@i AND intent_id=@id", cancellationToken,
                    ("@i", instanceId), ("@id", WText(item, "id"))).ConfigureAwait(false);
        }
        await WorkspaceExecuteAsync(connection, """
            DELETE FROM projects WHERE id IN(SELECT entity_id FROM personal_cloud_workspace_records
              WHERE instance_id=@i AND kind='projects' AND json_extract(canonical_json,'$.deletedAt') IS NOT NULL)
              AND NOT EXISTS(SELECT 1 FROM tasks WHERE project_id=projects.id)
            """, cancellationToken, ("@i", instanceId)).ConfigureAwait(false);
    }

    private static async Task<bool> IsLiveWorkspaceProjectAsync(SqliteConnection connection, string instanceId, string projectId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM projects WHERE id=@p) AND NOT EXISTS(
              SELECT 1 FROM personal_cloud_workspace_records WHERE instance_id=@i AND kind='projects' AND entity_id=@p
                AND json_extract(canonical_json,'$.deletedAt') IS NOT NULL)
            """;
        command.Parameters.AddWithValue("@i", instanceId); command.Parameters.AddWithValue("@p", projectId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0;
    }

    public async Task<long> ReplacePersonalCloudWorkspaceFromBootstrapAsync(string instanceId, string deviceId, string json, CancellationToken cancellationToken = default)
    {
        var (checkpoint, snapshot) = PersonalCloudWorkspaceCodec.ParseBootstrap(json);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EnsureNoPendingPersonalCloudIntentsAsync(connection, instanceId, cancellationToken, allowHeldForConnectedApps: true).ConfigureAwait(false);
        await RecordPersonalCloudPairingComparisonAsync(connection, instanceId, deviceId, [snapshot], cancellationToken).ConfigureAwait(false);
        await CreateIncomingWorkspaceTasksAsync(connection, cancellationToken).ConfigureAwait(false);
        await AddIncomingWorkspaceTasksAsync(connection, snapshot, cancellationToken).ConfigureAwait(false);
        await PrepareWorkspaceBootstrapReplacementAsync(connection, instanceId, cancellationToken).ConfigureAwait(false);
        await ApplyWorkspaceBootstrapSnapshotAsync(connection, instanceId, snapshot, cancellationToken).ConfigureAwait(false);
        await FinishWorkspaceBootstrapAsync(connection, instanceId, deviceId, checkpoint, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return checkpoint;
    }

    private static Task CreateIncomingWorkspaceTasksAsync(SqliteConnection connection, CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, "DROP TABLE IF EXISTS temp.incoming_workspace_tasks; CREATE TEMP TABLE incoming_workspace_tasks(id TEXT PRIMARY KEY NOT NULL)", cancellationToken);

    private static Task AddIncomingWorkspaceTasksAsync(SqliteConnection connection, JsonElement snapshot, CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, """
            INSERT INTO incoming_workspace_tasks(id) SELECT json_extract(value,'$.id') FROM json_each(@tasks)
              WHERE json_extract(value,'$.deletedAt') IS NULL OR json_extract(value,'$.id') IN (
                SELECT json_extract(value,'$.entityId') FROM json_each(@tombstones) WHERE json_extract(value,'$.restorable')=1)
            """, cancellationToken, ("@tasks", snapshot.GetProperty("tasks").GetRawText()), ("@tombstones", snapshot.GetProperty("tombstones").GetRawText()));

    private static async Task PrepareWorkspaceBootstrapReplacementAsync(SqliteConnection connection, string instanceId, CancellationToken cancellationToken)
    {
        // Keep retained task rows and their device-only metadata/links. Only absent or
        // deleted replica tasks are removed; unpublished local data remains for staging.
        await WorkspaceExecuteAsync(connection, """
            UPDATE provider_source_items SET adopted_task_id=NULL,adoption_state='missing',updated_at=@now
              WHERE adopted_task_id IN(SELECT entity_id FROM personal_cloud_replica_entities WHERE instance_id=@i AND product='tasks')
              AND adopted_task_id NOT IN(SELECT id FROM incoming_workspace_tasks);
            UPDATE sync_item_links SET local_task_id=NULL,updated_at=@now
              WHERE local_task_id IN(SELECT entity_id FROM personal_cloud_replica_entities WHERE instance_id=@i AND product='tasks')
              AND local_task_id NOT IN(SELECT id FROM incoming_workspace_tasks);
            DELETE FROM task_labels WHERE task_id IN(SELECT entity_id FROM personal_cloud_replica_entities WHERE instance_id=@i AND product='tasks')
              AND task_id NOT IN(SELECT id FROM incoming_workspace_tasks);
            DELETE FROM pending_completions WHERE task_id IN(
              SELECT entity_id FROM personal_cloud_replica_entities WHERE instance_id=@i AND product='tasks'
                AND entity_id NOT IN(SELECT id FROM incoming_workspace_tasks));
            DELETE FROM pending_task_title_updates WHERE task_id IN(
              SELECT entity_id FROM personal_cloud_replica_entities WHERE instance_id=@i AND product='tasks'
                AND entity_id NOT IN(SELECT id FROM incoming_workspace_tasks));
            DELETE FROM pending_task_date_updates WHERE task_id IN(
              SELECT entity_id FROM personal_cloud_replica_entities WHERE instance_id=@i AND product='tasks'
                AND entity_id NOT IN(SELECT id FROM incoming_workspace_tasks));
            DELETE FROM failed_provider_writes WHERE task_id IN(
              SELECT entity_id FROM personal_cloud_replica_entities WHERE instance_id=@i AND product='tasks'
                AND entity_id NOT IN(SELECT id FROM incoming_workspace_tasks))
              AND type IN('completion','title-update','date-update');
            DELETE FROM tasks WHERE id IN(SELECT entity_id FROM personal_cloud_replica_entities WHERE instance_id=@i AND product='tasks')
              AND id NOT IN(SELECT id FROM incoming_workspace_tasks);
            -- The snapshot decides again which of its tasks are deleted. Tasks it does not know stay in the trash.
            DELETE FROM recently_deleted_tasks WHERE task_id IN(SELECT id FROM incoming_workspace_tasks);
            DELETE FROM personal_cloud_replica_entities WHERE instance_id=@i AND product='tasks';
            DELETE FROM personal_cloud_applied_changes WHERE instance_id=@i AND product='tasks';
            DELETE FROM personal_cloud_checkpoints WHERE instance_id=@i AND product='tasks';
            DELETE FROM personal_cloud_entity_versions WHERE instance_id=@i AND product='tasks';
            -- A task that is only here keeps its tombstone: the snapshot can't say it was deleted.
            DELETE FROM personal_cloud_tombstones WHERE instance_id=@i AND product='tasks'
              AND NOT (entity_id IN(SELECT id FROM tasks) AND entity_id NOT IN(SELECT id FROM incoming_workspace_tasks));
            DELETE FROM personal_cloud_provider_sources WHERE instance_id=@i;
            DELETE FROM personal_cloud_provider_commands WHERE instance_id=@i;
            DELETE FROM personal_cloud_workspace_records WHERE instance_id=@i;
            DELETE FROM personal_cloud_workspace_indirect_versions WHERE instance_id=@i;
            """, cancellationToken, ("@i", instanceId), ("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())).ConfigureAwait(false);
    }

    private static IEnumerable<string> WorkspaceRestorableIds(JsonElement snapshot) =>
        snapshot.GetProperty("tombstones").EnumerateArray()
            .Where(item => item.TryGetProperty("restorable", out var restorable) && restorable.ValueKind == JsonValueKind.True)
            .Select(item => WText(item, "entityId")!);

    private async Task ApplyWorkspaceBootstrapSnapshotAsync(SqliteConnection connection, string instanceId, JsonElement snapshot, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, TaskItem>? priorTasks = null, IReadOnlySet<string>? restorableIds = null)
    {
        // Apply label metadata after Space references and before attaching labels to tasks.
        var payloadJson = "{" + string.Join(',', new[] { "spaces", "projects", "tasks", "scopes", "catalog", "intents", "routes" }.Select(k => $"\"{k}\":{(snapshot.TryGetProperty(k, out var a) ? a.GetRawText() : "[]")}")) + "}";
        using var payload = JsonDocument.Parse(payloadJson);
        restorableIds ??= WorkspaceRestorableIds(snapshot).ToHashSet(StringComparer.Ordinal);
        await ApplyWorkspacePayloadAsync(connection, instanceId, payload.RootElement, cancellationToken, priorTasks,
            bootstrapLabels: snapshot.GetProperty("labels"), restorableIds: restorableIds).ConfigureAwait(false);
        foreach (var element in snapshot.GetProperty("tombstones").EnumerateArray())
        {
            var tombstone = PersonalCloudK0Codec.Deserialize<PersonalCloudBootstrapTombstone>(element.GetRawText());
            if (tombstone.EntityKind != "task" || tombstone.EntityVersion <= 0) throw PersonalCloudWorkspaceCodec.Invalid();
            PersonalCloudK0Codec.ValidateIdentifier(tombstone.EntityId, "tombstone.entityId");
            PersonalCloudK0Codec.ValidateTimestamp(tombstone.DeletedAt, "tombstone.deletedAt");
            await WorkspaceExecuteAsync(connection, """
                INSERT INTO personal_cloud_tombstones(instance_id,product,entity_id,entity_version,deleted_at,purge_after)
                VALUES(@i,'tasks',@e,@v,@d,@p) ON CONFLICT(instance_id,product,entity_id) DO UPDATE SET
                  entity_version=excluded.entity_version,deleted_at=excluded.deleted_at,purge_after=excluded.purge_after
                """, cancellationToken, ("@i", instanceId), ("@e", tombstone.EntityId), ("@v", tombstone.EntityVersion),
                ("@d", ParseProtocolTimestamp(tombstone.DeletedAt).ToUnixTimeMilliseconds()),
                ("@p", tombstone.PurgeAfter is null ? null : ParseProtocolTimestamp(tombstone.PurgeAfter).ToUnixTimeMilliseconds())).ConfigureAwait(false);
            await UpsertPersonalCloudEntityVersionAsync(connection, instanceId, tombstone.EntityId, tombstone.EntityVersion, cancellationToken).ConfigureAwait(false);
            if (tombstone.Restorable)
            {
                var record = await ReadWorkspaceRecordAsync(connection, instanceId, "tasks", tombstone.EntityId, cancellationToken).ConfigureAwait(false);
                await RecordRecentlyDeletedSubtreeAsync(connection, tombstone.EntityId, tombstone.EntityId,
                    ParseProtocolTimestamp(tombstone.DeletedAt), cancellationToken,
                    record is { } task ? WText(task, "projectId") : null).ConfigureAwait(false);
            }
        }
        // Legacy external commands are still bridge requests, not workspace intents.
        foreach (var element in snapshot.GetProperty("externalCommands").EnumerateArray())
        {
            var command = PersonalCloudK0Codec.Deserialize<PersonalCloudBootstrapExternalCommand>(element.GetRawText());
            await SaveBridgeCommandAsync(connection, instanceId, command.TaskId, command.RequestedChangeSeq, command.Command, command.State, command.ErrorCode, cancellationToken, command.UpdatedAt).ConfigureAwait(false);
        }
    }

    private static async Task ApplyWorkspaceLabelAsync(SqliteConnection connection, string instanceId, JsonElement label, CancellationToken cancellationToken, bool applyStored = false)
    {
        var id = WText(label, "id")!;
        var scoped = label.TryGetProperty("spaceId", out _);
        if (WText(label, "deletedAt") is null && (!scoped || label.GetProperty("entityVersion").GetInt64() == 0))
            await WorkspaceExecuteAsync(connection, """
                INSERT OR IGNORE INTO personal_cloud_workspace_records(instance_id,kind,entity_id,entity_version,canonical_json)
                VALUES(@i,'cloudLabels',@id,0,'{}')
                """, cancellationToken, ("@i", instanceId), ("@id", id)).ConfigureAwait(false);
        else if (WText(label, "deletedAt") is not null)
            await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_workspace_records WHERE instance_id=@i AND kind='cloudLabels' AND entity_id=@id",
                cancellationToken, ("@i", instanceId), ("@id", id)).ConfigureAwait(false);
        if (!applyStored && scoped && label.GetProperty("entityVersion").GetInt64() > 0)
            if (!await SaveWorkspaceRecordAsync(connection, instanceId, "labels", label, cancellationToken).ConfigureAwait(false)) return;
        if (await HasPendingWorkspaceOverlayAsync(connection, instanceId, id, cancellationToken).ConfigureAwait(false)) return;
        if (WText(label, "deletedAt") is not null)
        {
            if (scoped) await WorkspaceExecuteAsync(connection, "DELETE FROM labels WHERE id=@id", cancellationToken, ("@id", id)).ConfigureAwait(false);
            return;
        }
        await WorkspaceExecuteAsync(connection, """
            INSERT INTO labels(id,integration_id,name,created_at,space_id) VALUES(@id,'openza_tasks',@name,@at,@space)
            ON CONFLICT(id) DO UPDATE SET name=excluded.name,space_id=CASE WHEN @scoped=1 THEN excluded.space_id ELSE labels.space_id END
            """, cancellationToken, ("@id", id), ("@name", WText(label, "name")), ("@at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ("@space", scoped ? WText(label, "spaceId") : null), ("@scoped", scoped ? 1 : 0)).ConfigureAwait(false);
        if (scoped && WText(label, "spaceId") is { } space)
            // Restoring a task from Recently deleted removes labels outside its Space.
            await WorkspaceExecuteAsync(connection, """
                DELETE FROM task_labels WHERE label_id=@id AND task_id IN(SELECT id FROM tasks WHERE space_id<>@space)
                  AND task_id NOT IN(SELECT task_id FROM recently_deleted_tasks)
                """, cancellationToken, ("@id", id), ("@space", space)).ConfigureAwait(false);
    }

    private static async Task FinishWorkspaceBootstrapAsync(SqliteConnection connection, string instanceId, string deviceId, long checkpoint, CancellationToken cancellationToken)
    {
        await DetachPersonalCloudOrphansAsync(connection, instanceId, includeMissing: true, cancellationToken).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "INSERT INTO personal_cloud_checkpoints(instance_id,device_id,product,last_change_seq,updated_at) VALUES(@i,@d,'tasks',@q,@now)", cancellationToken,
            ("@i", instanceId), ("@d", deviceId), ("@q", checkpoint), ("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())).ConfigureAwait(false);
        await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_workspace_capabilities SET hydrated=1 WHERE instance_id=@i", cancellationToken, ("@i", instanceId)).ConfigureAwait(false);
    }

    private static Task DetachPersonalCloudOrphansAsync(SqliteConnection connection, string instanceId, bool includeMissing, CancellationToken cancellationToken) =>
        WorkspaceExecuteAsync(connection, """
            UPDATE tasks SET parent_id=NULL, revision=revision+1
            WHERE integration_id='openza_tasks' AND parent_id IS NOT NULL
              AND NOT EXISTS(
                  SELECT 1 FROM recently_deleted_tasks child JOIN recently_deleted_tasks parent ON parent.task_id=tasks.parent_id
                  WHERE child.task_id=tasks.id AND child.deleted_at=parent.deleted_at)
              AND (
                parent_id IN (
                    SELECT t.entity_id FROM personal_cloud_tombstones t
                    WHERE t.product='tasks' AND (
                        (@missing=1 AND t.instance_id<>@i) OR
                        (t.instance_id=@i AND NOT EXISTS(
                            SELECT 1 FROM personal_cloud_outbox o
                            WHERE o.instance_id=t.instance_id AND o.entity_id=t.entity_id AND o.acknowledged_at IS NULL
                              AND o.operation='task.delete'
                        ) AND NOT EXISTS(
                            SELECT 1 FROM personal_cloud_task_conflicts c
                            WHERE c.instance_id=t.instance_id AND c.entity_id=t.entity_id
                              AND json_extract(c.canonical_json,'$.operation')='task.delete'
                        ))
                    )
                ) OR
                -- A parent this device restored keeps its deleted record until the restore comes back.
                parent_id IN (SELECT r.entity_id FROM personal_cloud_workspace_records r
                    WHERE r.instance_id=@i AND r.kind='tasks' AND json_extract(r.canonical_json,'$.deletedAt') IS NOT NULL
                      AND NOT EXISTS(SELECT 1 FROM personal_cloud_entity_versions e
                        WHERE e.instance_id=@i AND e.product='tasks' AND e.entity_id=r.entity_id AND e.entity_version>r.entity_version)
                      AND NOT EXISTS(SELECT 1 FROM personal_cloud_outbox o
                        WHERE o.instance_id=@i AND o.entity_id=r.entity_id AND o.acknowledged_at IS NULL AND o.operation='task.restore')
                      AND NOT EXISTS(SELECT 1 FROM personal_cloud_task_conflicts c
                        WHERE c.instance_id=@i AND c.entity_id=r.entity_id AND json_extract(c.canonical_json,'$.operation')='task.restore')) OR
                parent_id IN (SELECT entity_id FROM personal_cloud_deferred_changes
                    WHERE instance_id=@i AND product='tasks' AND json_extract(canonical_json,'$.operation')='task.deleted') OR
                (@missing=1 AND NOT EXISTS(SELECT 1 FROM tasks parent WHERE parent.id=tasks.parent_id)))
            """, cancellationToken, ("@i", instanceId), ("@missing", includeMissing ? 1 : 0));

    private static string? WText(JsonElement item, string key) => PersonalCloudWorkspaceCodec.Text(item, key);
    private static DateTimeOffset? WMoment(JsonElement item, string key) => WText(item, key) is { } stamp ? ParseProtocolTimestamp(stamp) : null;
    private static object? WDate(JsonElement item, string key) => WMoment(item, key)?.ToUnixTimeMilliseconds();
    private static DateOnly? WDay(JsonElement item, string key) => WText(item, key) is { } day ? DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
    private static async Task WorkspaceExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand(); command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
