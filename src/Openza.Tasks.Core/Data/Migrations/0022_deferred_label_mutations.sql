CREATE TABLE personal_cloud_outbox_v22 (
  local_sequence INTEGER PRIMARY KEY AUTOINCREMENT,
  mutation_id TEXT NOT NULL UNIQUE,
  product TEXT NOT NULL,
  instance_id TEXT NOT NULL,
  device_id TEXT NOT NULL,
  device_sequence INTEGER CHECK (device_sequence > 0),
  operation TEXT NOT NULL,
  entity_id TEXT NOT NULL,
  canonical_json TEXT NOT NULL,
  canonical_hash TEXT NOT NULL CHECK (length(canonical_hash) = 64),
  created_at INTEGER NOT NULL,
  acknowledged_at INTEGER,
  server_change_seq INTEGER,
  blocked_artifact_version TEXT,
  deferred_label_seed INTEGER NOT NULL DEFAULT 0,
  UNIQUE (instance_id, device_id, device_sequence)
);
INSERT INTO personal_cloud_outbox_v22(
  local_sequence, mutation_id, product, instance_id, device_id, device_sequence, operation,
  entity_id, canonical_json, canonical_hash, created_at, acknowledged_at, server_change_seq, blocked_artifact_version)
SELECT local_sequence, mutation_id, product, instance_id, device_id, device_sequence, operation,
  entity_id, canonical_json, canonical_hash, created_at, acknowledged_at, server_change_seq, blocked_artifact_version
FROM personal_cloud_outbox;
UPDATE sqlite_sequence SET seq=MAX(seq, COALESCE((SELECT seq FROM sqlite_sequence WHERE name='personal_cloud_outbox'),0))
WHERE name='personal_cloud_outbox_v22';
INSERT INTO sqlite_sequence(name,seq)
SELECT 'personal_cloud_outbox_v22',seq FROM sqlite_sequence WHERE name='personal_cloud_outbox'
AND NOT EXISTS(SELECT 1 FROM sqlite_sequence WHERE name='personal_cloud_outbox_v22');
DROP TABLE personal_cloud_outbox;
ALTER TABLE personal_cloud_outbox_v22 RENAME TO personal_cloud_outbox;
CREATE INDEX idx_personal_cloud_outbox_pending
  ON personal_cloud_outbox(product,instance_id,device_id,acknowledged_at,device_sequence);
CREATE INDEX idx_personal_cloud_outbox_source_history
  ON personal_cloud_outbox(instance_id,entity_id,operation,local_sequence DESC);
