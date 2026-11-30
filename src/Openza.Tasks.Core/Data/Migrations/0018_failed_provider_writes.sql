CREATE TABLE IF NOT EXISTS failed_provider_writes (
  id TEXT PRIMARY KEY NOT NULL,
  type TEXT NOT NULL,
  task_id TEXT NOT NULL,
  provider TEXT NOT NULL,
  provider_task_id TEXT NOT NULL,
  completed INTEGER,
  completed_at INTEGER,
  planned_on TEXT,
  planned_at INTEGER,
  created_at INTEGER NOT NULL,
  failed_at INTEGER NOT NULL,
  retry_count INTEGER NOT NULL,
  error_message TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_failed_provider_writes_provider_failed
  ON failed_provider_writes(provider, failed_at DESC);
