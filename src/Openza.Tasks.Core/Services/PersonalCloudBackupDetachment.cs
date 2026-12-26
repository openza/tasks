using Microsoft.Data.Sqlite;

namespace Openza.Tasks.Core.Services;

/// <summary>What a completed restore kept and what the user must reconnect.</summary>
/// <param name="UnsentCloudItemCount">Items on this computer with changes that never reached the cloud.</param>
/// <param name="UnsentCloudDeletionCount">Items deleted on the old computer but not yet in the cloud.</param>
/// <param name="WaitingAppChangeCount">Changes the old computer had not sent to a connected app. Nothing sends them until the user does.</param>
/// <param name="UnsendableAppChangeCount">How many of those cannot be sent as things are.</param>
/// <param name="ConnectedApps">Names of the other apps the backup was connected to, or null.</param>
/// <param name="UnsentCloudRestoreCount">Tasks brought back from Recently deleted that the cloud still has as deleted.</param>
public sealed record RestoreResult(
    bool DetachedFromPersonalCloud = false,
    int UnsentCloudItemCount = 0,
    int UnsentCloudDeletionCount = 0,
    string? ConnectedApps = null,
    bool SafetyPointCreated = false,
    int WaitingAppChangeCount = 0,
    int UnsendableAppChangeCount = 0,
    int UnsentCloudRestoreCount = 0)
{
    /// <summary>Plain-language follow-up for the user, or null when nothing needs reconnecting.</summary>
    public string? Notice => DetachedFromPersonalCloud ? string.Join(" ", NoticeParagraphs) : null;

    /// <summary>The same text as <see cref="Notice"/>, one topic at a time. Topics that don't apply are left out.</summary>
    public IReadOnlyList<string> NoticeParagraphs
    {
        get
        {
            if (!DetachedFromPersonalCloud) return [];
            List<string> paragraphs =
            [
                "Your tasks, projects, Spaces and labels are back on this computer.",
                "This backup came from a different Personal Cloud connection, so Personal Cloud is not connected here. "
                    + $"To sync again, connect Personal Cloud in Settings{(ConnectedApps is null ? "" : $", and reconnect {ConnectedApps}")}. "
                    + "Connect before you make changes: items also in the cloud will change to the cloud version, and items deleted there since the backup will be removed.",
            ];
            string[] unsent =
            [
                UnsentCloudItemCount switch
                {
                    0 => "",
                    1 => "1 item had changes that never reached the cloud. They are on this computer, but the cloud version replaces them if it has that item.",
                    _ => $"{UnsentCloudItemCount} items had changes that never reached the cloud. They are on this computer, but the cloud version replaces them if it has those items.",
                },
                UnsentCloudDeletionCount switch
                {
                    0 => "",
                    1 => "1 deletion never reached the cloud, so that item may come back when you connect.",
                    _ => $"{UnsentCloudDeletionCount} deletions never reached the cloud, so those items may come back when you connect.",
                },
                UnsentCloudRestoreCount switch
                {
                    0 => "",
                    1 => "1 task was brought back from Recently deleted, but the cloud still has it as deleted. It is on this computer until you connect. Connecting deletes it again.",
                    _ => $"{UnsentCloudRestoreCount} tasks were brought back from Recently deleted, but the cloud still has them as deleted. They are on this computer until you connect. Connecting deletes them again.",
                },
            ];
            if (unsent.Any(text => text.Length > 0))
                paragraphs.Add(string.Join(" ", unsent.Where(text => text.Length > 0)));
            if (WaitingAppChangeCount > 0)
                paragraphs.Add($"{Changes(WaitingAppChangeCount)} still waiting for {ConnectedApps ?? "a connected app"} and {(WaitingAppChangeCount == 1 ? "was" : "were")} not sent. "
                    + "To send or discard each one, open Sync and look under Changes not sent to connected apps."
                    + (UnsendableAppChangeCount == 0 ? "" : $" {UnsendableAppChangeCount} of them can't be sent as things are; the list says why."));
            return paragraphs;
        }
    }

    private static string Changes(int count) => count == 1 ? "1 change was" : $"{count} changes were";
}

/// <summary>
/// Turns a private copy of another computer's backup into local data. The copy must
/// already use the current schema. The backup file itself is never changed.
/// </summary>
internal static class PersonalCloudBackupDetachment
{
    // Identity, sequences, queues and mappings belong to the computer that made the
    // backup. Keeping any of them could impersonate it or replay its unsent changes.
    // Removing the capabilities row makes the next pairing download the cloud baseline
    // before it uploads anything.
    private static readonly string[] DeviceStateTables =
    [
        "personal_cloud_workspace_bootstrap_pages",
        "personal_cloud_workspace_bootstrap_keys",
        "personal_cloud_workspace_bootstraps",
        "personal_cloud_workspace_capabilities",
        "personal_cloud_workspace_indirect_versions",
        "personal_cloud_outbox",
        "personal_cloud_task_conflicts",
        "personal_cloud_deferred_changes",
        "personal_cloud_deferred_historical_completions",
        "personal_cloud_applied_changes",
        "personal_cloud_checkpoints",
        "personal_cloud_initial_sync",
        "personal_cloud_pairing_comparison",
        "personal_cloud_pairing_base",
        "personal_cloud_device_state",
        "personal_cloud_provider_sources",
        "personal_cloud_provider_commands",
        "personal_cloud_provider_attempts",
        "personal_cloud_provider_command_cancellations",
        "personal_cloud_provider_observed_reopens",
        "personal_cloud_provider_intent_actions",
        "personal_cloud_source_observations",
        "personal_cloud_reminders",
        "personal_cloud_catalog_mappings",
        "personal_cloud_project_choice_mappings",
        "personal_cloud_provider_scope_mappings",
        "personal_cloud_route_mappings",
    ];

    // personal_cloud_replica_entities, _entity_versions, _workspace_records, _task_recovery and
    // _tombstones stay on purpose. They record what the cloud already had, so the
    // next baseline updates those items by ID and removes the ones deleted since.
    public static async Task<RestoreResult> DetachAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // The latest change decides: an item whose last change was a deletion is not on this computer.
        var inspect = connection.CreateCommand();
        inspect.CommandText = """
            WITH changes(entity_id,operation,sequence) AS (
                SELECT entity_id,operation,local_sequence FROM personal_cloud_outbox WHERE acknowledged_at IS NULL
                  AND (operation GLOB 'task.*' OR operation GLOB 'project.*' OR operation GLOB 'space.*' OR operation GLOB 'label.*')
                UNION ALL SELECT entity_id,json_extract(canonical_json,'$.operation'),0 FROM personal_cloud_task_conflicts
                UNION ALL SELECT entity_id,'task.complete',0 FROM personal_cloud_deferred_historical_completions
                UNION ALL SELECT task_id,'source.unlink',0 FROM personal_cloud_provider_observed_reopens WHERE observation='unlink'),
              latest AS (SELECT entity_id,COALESCE(operation,'') GLOB '*.delete' OR COALESCE(operation,'')='task.purge' AS deleted,
                  MAX(sequence) FROM changes GROUP BY entity_id),
              restored AS (SELECT entity_id FROM latest WHERE deleted=0 AND entity_id IN (SELECT entity_id FROM changes WHERE operation='task.restore'))
            SELECT (SELECT COUNT(*) FROM latest WHERE deleted=0 AND entity_id NOT IN (SELECT entity_id FROM restored)),
              (SELECT COUNT(*) FROM latest WHERE deleted=1),
              (SELECT GROUP_CONCAT(display_name,' and ') FROM integrations WHERE id<>'openza_tasks' AND (is_configured=1
                OR id IN (SELECT provider FROM failed_provider_writes WHERE error_message LIKE @restored))),
              (SELECT COUNT(*) FROM restored)
            """;
        inspect.Parameters.AddWithValue("@restored", Sync.RestoredProviderWrites.Marker + "%");
        var result = new RestoreResult();
        await using (var reader = await inspect.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            result = result with
            {
                UnsentCloudItemCount = reader.GetInt32(0),
                UnsentCloudDeletionCount = reader.GetInt32(1),
                ConnectedApps = reader.IsDBNull(2) ? null : reader.GetString(2),
                UnsentCloudRestoreCount = reader.GetInt32(3),
            };
        }

        // Without its cached record, pairing does not send a restore that only the old computer had queued.
        var forget = connection.CreateCommand();
        forget.CommandText = """
            DELETE FROM personal_cloud_workspace_records WHERE kind='tasks' AND entity_id IN (
                SELECT entity_id FROM personal_cloud_outbox WHERE acknowledged_at IS NULL AND operation='task.restore'
                UNION SELECT entity_id FROM personal_cloud_task_conflicts WHERE json_extract(canonical_json,'$.operation')='task.restore')
            """;
        await forget.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        var removed = 0;
        foreach (var table in DeviceStateTables)
        {
            var delete = connection.CreateCommand();
            delete.CommandText = $"DELETE FROM {table}";
            removed += await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result with { DetachedFromPersonalCloud = removed > 0 };
    }
}
