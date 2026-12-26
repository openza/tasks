using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using System.Text;
using System.Text.Json;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Core.Data;

/// <summary>
/// Personal Cloud keeps notes of up to 4,096 bytes (about 4,000 English characters). A task whose note is longer, and later
/// changes to it, wait on this computer so that everything else still syncs. They are kept with parked changes under their
/// own code, are not shown as conflicts, and the Sync page names the task. Once the note is short enough, the task is
/// sent again from what it is then.
/// </summary>
public sealed partial class SqliteTaskStore
{
    internal const string HeldForLongNote = "waiting:long_note";

    /// <summary>The longest note Personal Cloud accepts, in UTF-8 bytes.</summary>
    public const int PersonalCloudNoteLimitBytes = 4096;

    /// <summary>Whether a change carries a note longer than Personal Cloud keeps.</summary>
    internal static bool HasNoteTooLongToSync(PersonalCloudK1OutboxEntry entry)
    {
        if (entry.Operation is not ("task.createRich" or "task.create" or "task.updateOpenzaFields" or "task.patch")) return false;
        using var document = JsonDocument.Parse(entry.CanonicalJson);
        if (!document.RootElement.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return false;
        var holder = entry.Operation switch
        {
            "task.createRich" => payload.TryGetProperty("task", out var task) ? task : default,
            "task.patch" => payload.TryGetProperty("fields", out var fields) ? fields : default,
            _ => payload,
        };
        return holder.ValueKind == JsonValueKind.Object && holder.TryGetProperty("notes", out var notes) &&
            notes.ValueKind == JsonValueKind.String && NoteIsTooLongToSync(notes.GetString());
    }

    public static bool NoteIsTooLongToSync(string? notes) =>
        notes is not null && Encoding.UTF8.GetByteCount(notes) > PersonalCloudNoteLimitBytes;

    /// <summary>Moves a change with a too-long note, and the changes that depend on it, out of the upload queue.</summary>
    internal async Task<bool> HoldForLongNoteAsync(PersonalCloudK1OutboxEntry entry, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await WorkspaceEnabledAsync(connection, entry.InstanceId, cancellationToken).ConfigureAwait(false)) return false;
        await ParkTaskConflictAsync(connection, entry.InstanceId, entry.DeviceId, entry.EntityId, entry.DeviceSequence, cancellationToken,
            expectedMutationId: entry.MutationId, rejectionCode: HeldForLongNote).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>The titles of the tasks that wait on this computer because their note is too long.</summary>
    public async Task<IReadOnlyList<string>> GetTasksHeldForLongNotesAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await TableExistsAsync(connection, "personal_cloud_task_conflicts", cancellationToken).ConfigureAwait(false)) return [];
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.title FROM tasks t
            WHERE t.id IN(SELECT c.entity_id FROM personal_cloud_task_conflicts c WHERE c.instance_id=@i AND c.rejection_code=@code)
            ORDER BY t.title COLLATE NOCASE, t.id
            """;
        command.Parameters.AddWithValue("@i", instanceId);
        command.Parameters.AddWithValue("@code", HeldForLongNote);
        var titles = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) titles.Add(reader.GetString(0));
        return titles;
    }

    /// <summary>The Sync page's line about tasks whose note is too long, or null when there are none.</summary>
    public static string? DescribeHeldForLongNotes(IReadOnlyList<string> titles)
    {
        if (titles.Count == 0) return null;
        var named = titles.Count == 1 ? $"\"{titles[0]}\" has a note" : titles.Count == 2
            ? $"\"{titles[0]}\" and \"{titles[1]}\" have notes"
            : $"\"{titles[0]}\" and {titles.Count - 1} other tasks have notes";
        return $"{named} too long to sync. Shorten {(titles.Count == 1 ? "it" : "them")} to about 4,000 characters, and {(titles.Count == 1 ? "it syncs" : "they sync")} again.";
    }

    /// <summary>
    /// Lets go of tasks whose note is now short enough, or that were deleted here. A task never sent is staged again from what
    /// it is now; for a task already in the cloud, this computer's details are queued again, as when keeping this desktop's version,
    /// or, when that can't be done by itself, it becomes an ordinary conflict for the person.
    /// Returns how many tasks were never sent, so the caller stages them.
    /// </summary>
    internal async Task<int> ReleaseShortenedLongNotesAsync(string instanceId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await TableExistsAsync(connection, "personal_cloud_task_conflicts", cancellationToken).ConfigureAwait(false)) return 0;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var unsent = 0;
        foreach (var held in (await ReadTaskConflictsAsync(connection, instanceId, cancellationToken).ConfigureAwait(false)).Where(IsHeldForLongNote))
        {
            var tasks = new List<Models.TaskItem>();
            foreach (var id in held.TaskIds)
                if ((await SqliteTaskReadQueries.ReadTasksAsync(connection, cancellationToken, id).ConfigureAwait(false)).FirstOrDefault() is { } task)
                    tasks.Add(task);
            if (tasks.Any(task => NoteIsTooLongToSync(task.Notes))) continue;
            var neverSent = held.CreatedTask is not null || held.Operations.Contains("task.create");
            if (neverSent)
            {
                await WorkspaceExecuteAsync(connection, """
                    DELETE FROM personal_cloud_workspace_indirect_versions WHERE mutation_id IN(SELECT mutation_id FROM personal_cloud_task_conflicts
                      WHERE instance_id=@i AND entity_id IN(SELECT value FROM json_each(@ids)));
                    DELETE FROM personal_cloud_task_conflicts WHERE instance_id=@i AND entity_id IN(SELECT value FROM json_each(@ids));
                    """, cancellationToken, ("@i", instanceId), ("@ids", JsonSerializer.Serialize(held.TaskIds))).ConfigureAwait(false);
                unsent++;
                continue;
            }
            // Already in the cloud: the held edits go back in the queue in their order, each carrying the note as it is now,
            // so the long note itself is never sent. If another computer changed the task meanwhile, the cloud refuses the
            // first of them and it becomes an ordinary conflict for the person.
            await RequeueHeldEditsAsync(connection, instanceId, held.DeviceId, held.TaskIds, tasks.ToDictionary(task => task.Id, task => task.Notes), cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return unsent;
    }

    private static async Task RequeueHeldEditsAsync(SqliteConnection connection, string instanceId, string deviceId, IReadOnlyCollection<string> taskIds,
        IReadOnlyDictionary<string, string?> notes, CancellationToken cancellationToken)
    {
        var ids = JsonSerializer.Serialize(taskIds);
        var read = connection.CreateCommand();
        read.CommandText = """
            SELECT mutation_id,entity_id,canonical_json FROM personal_cloud_task_conflicts
            WHERE instance_id=@i AND device_id=@d AND entity_id IN(SELECT value FROM json_each(@ids)) ORDER BY device_sequence
            """;
        read.Parameters.AddWithValue("@i", instanceId); read.Parameters.AddWithValue("@d", deviceId); read.Parameters.AddWithValue("@ids", ids);
        var rows = new List<(string Id, string Entity, string Json)>();
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        await WorkspaceExecuteAsync(connection, "INSERT OR IGNORE INTO personal_cloud_device_state(instance_id,device_id,next_device_sequence) VALUES(@i,@d,1)", cancellationToken, ("@i", instanceId), ("@d", deviceId)).ConfigureAwait(false);
        var sequenceCommand = connection.CreateCommand();
        sequenceCommand.CommandText = "SELECT next_device_sequence FROM personal_cloud_device_state WHERE instance_id=@i AND device_id=@d";
        sequenceCommand.Parameters.AddWithValue("@i", instanceId); sequenceCommand.Parameters.AddWithValue("@d", deviceId);
        var next = Convert.ToInt64(await sequenceCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // Only the first held edit that carries a task's note sends it, as it is now. A later one would send the same note
        // again, which the cloud refuses, so it carries no note: an edit left with nothing else is dropped, and the edits
        // after it build on one version less.
        var noteSent = new HashSet<string>(StringComparer.Ordinal);
        // A note shortened back to what the cloud copy already says is not sent at all.
        foreach (var (taskId, current) in notes)
            if (await CloudNotesAsync(connection, instanceId, deviceId, taskId, rows.FirstOrDefault(row => row.Entity == taskId).Json, cancellationToken).ConfigureAwait(false) is { } cloudNotes &&
                (cloudNotes.Value ?? "") == (current ?? ""))
                noteSent.Add(taskId);
        var dropped = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var node = JsonNode.Parse(row.Json)!.AsObject();
            if (dropped.GetValueOrDefault(row.Entity) is > 0 and var fewer && node["baseEntityVersion"]?.GetValue<long>() is { } baseVersion)
                node["baseEntityVersion"] = baseVersion - fewer;
            if (notes.TryGetValue(row.Entity, out var current) && NotesHolder(node) is { } holder && holder.ContainsKey("notes"))
            {
                if (noteSent.Add(row.Entity)) holder["notes"] = current;
                else if (node["operation"]?.GetValue<string>() is "task.updateOpenzaFields" or "task.patch" && holder.Count == 1)
                {
                    dropped[row.Entity] = dropped.GetValueOrDefault(row.Entity) + 1;
                    await WorkspaceExecuteAsync(connection, """
                        DELETE FROM personal_cloud_workspace_indirect_versions WHERE mutation_id=@m;
                        DELETE FROM personal_cloud_task_conflicts WHERE mutation_id=@m;
                        """, cancellationToken, ("@m", row.Id)).ConfigureAwait(false);
                    continue;
                }
                else holder.Remove("notes");
            }
            var id = $"mutation_{Guid.NewGuid():N}";
            node["mutationId"] = id; node["deviceSequence"] = next++;
            var json = PersonalCloudK0Codec.Canonicalize(node.ToJsonString());
            await WorkspaceExecuteAsync(connection, "INSERT INTO personal_cloud_outbox(mutation_id,product,instance_id,device_id,device_sequence,operation,entity_id,canonical_json,canonical_hash,created_at) VALUES(@m,'tasks',@i,@d,@q,@o,@e,@j,@h,@a)", cancellationToken,
                ("@m", id), ("@i", instanceId), ("@d", deviceId), ("@q", next - 1), ("@o", node["operation"]!.GetValue<string>()), ("@e", row.Entity), ("@j", json),
                ("@h", PersonalCloudK0Codec.ComputeCanonicalHash(json)), ("@a", now)).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_workspace_indirect_versions SET mutation_id=@n WHERE mutation_id=@m", cancellationToken, ("@n", id), ("@m", row.Id)).ConfigureAwait(false);
            await WorkspaceExecuteAsync(connection, "DELETE FROM personal_cloud_task_conflicts WHERE mutation_id=@m", cancellationToken, ("@m", row.Id)).ConfigureAwait(false);
        }
        await WorkspaceExecuteAsync(connection, "UPDATE personal_cloud_device_state SET next_device_sequence=@q WHERE instance_id=@i AND device_id=@d", cancellationToken, ("@q", next), ("@i", instanceId), ("@d", deviceId)).ConfigureAwait(false);
    }

    /// <summary>Puts the note as it is now wherever the held edit carries one.</summary>
    /// <summary>
    /// The task's note as the cloud copy has it, when that is known here: from the saved cloud record, or else from this
    /// computer's own last accepted edit of the note, provided no one changed the task since (the first held edit builds
    /// on the version the cloud copy still has).
    /// </summary>
    private static async Task<StrongBox<string?>?> CloudNotesAsync(SqliteConnection connection, string instanceId, string deviceId, string taskId,
        string? firstHeldJson, CancellationToken cancellationToken)
    {
        if (await ReadCurrentCloudTaskRecordAsync(connection, instanceId, taskId, cancellationToken).ConfigureAwait(false) is { } cloud)
            return new(cloud["notes"]?.GetValue<string>());
        if (firstHeldJson is null || JsonNode.Parse(firstHeldJson)?["baseEntityVersion"]?.GetValue<long>() is not { } heldBase ||
            await ReadStoredPersonalCloudEntityVersionAsync(connection, instanceId, taskId, cancellationToken).ConfigureAwait(false) != heldBase)
            return null;
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT canonical_json FROM personal_cloud_outbox
            WHERE instance_id=@i AND device_id=@d AND entity_id=@e AND acknowledged_at IS NOT NULL ORDER BY device_sequence DESC
            """;
        command.Parameters.AddWithValue("@i", instanceId); command.Parameters.AddWithValue("@d", deviceId); command.Parameters.AddWithValue("@e", taskId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var mutation = JsonNode.Parse(reader.GetString(0))!.AsObject();
            if (NotesHolder(mutation) is { } holder && holder.TryGetPropertyValue("notes", out var value))
                return new(value?.GetValue<string>());
            // Added here with no note.
            if (mutation["operation"]?.GetValue<string>() is "task.create" or "task.createRich") return new(null);
        }
        return null;
    }

    /// <summary>The part of a held edit that carries the task's details, the note among them.</summary>
    private static JsonObject? NotesHolder(JsonObject mutation) =>
        mutation["payload"] is JsonObject payload ? payload["task"] as JsonObject ?? payload["fields"] as JsonObject ?? payload : null;

    private static bool IsHeldForLongNote(ConflictState conflict) =>
        conflict.RejectionCode == HeldForLongNote || conflict.Dependents.Any(dependent => dependent.RejectionCode == HeldForLongNote);

    /// <summary>Waiting on this computer for a reason of its own, not a conflict for the person to settle.</summary>
    private static bool IsHeldHere(ConflictState conflict) => IsHeldForConnectedApps(conflict) || IsHeldForLongNote(conflict);
}
