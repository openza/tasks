ALTER TABLE personal_cloud_initial_sync
    ADD COLUMN retired_seed_count INTEGER NOT NULL DEFAULT 0;

CREATE INDEX IF NOT EXISTS idx_personal_cloud_indirect_versions_mutation
    ON personal_cloud_workspace_indirect_versions(instance_id,mutation_id);

CREATE TABLE IF NOT EXISTS personal_cloud_history_maintenance (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    vacuum_ready INTEGER NOT NULL DEFAULT 0
);

INSERT OR IGNORE INTO personal_cloud_history_maintenance(id)
SELECT 1 WHERE EXISTS(SELECT 1 FROM personal_cloud_outbox WHERE acknowledged_at IS NOT NULL)
    OR EXISTS(SELECT 1 FROM personal_cloud_applied_changes);
