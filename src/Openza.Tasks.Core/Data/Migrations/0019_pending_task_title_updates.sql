CREATE TABLE IF NOT EXISTS pending_task_title_updates (
  id TEXT PRIMARY KEY NOT NULL,
  task_id TEXT NOT NULL,
  provider TEXT NOT NULL,
  provider_task_id TEXT NOT NULL,
  title TEXT NOT NULL,
  created_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now')),
  retry_count INTEGER NOT NULL DEFAULT 0,
  UNIQUE(provider, provider_task_id)
);
