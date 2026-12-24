-- What this computer saw in a connected app and still has to tell Personal Cloud: reopen, completed or unlink.
ALTER TABLE personal_cloud_provider_observed_reopens ADD COLUMN observation TEXT NOT NULL DEFAULT 'reopen';

-- Set when the connected app no longer has the item. The user then decides what happens to the task.
ALTER TABLE provider_source_items ADD COLUMN missing_since INTEGER;

-- A hash of the connected app's account that last returned the item. NULL: not known.
ALTER TABLE provider_source_items ADD COLUMN source_account TEXT;

-- Tasks whose reopening never reached the connected app: dismissed or refused. The app still calls them completed,
-- and that answer is ignored until the app shows the task open or somebody completes it again.
-- An ended row stays, so that hearing about the same request again does not start it over.
CREATE TABLE sync_notices(
  id INTEGER PRIMARY KEY AUTOINCREMENT, kind TEXT NOT NULL, entity_id TEXT NOT NULL, message TEXT NOT NULL, UNIQUE(kind,entity_id));
CREATE TABLE provider_ignored_completions(
  instance_id TEXT NOT NULL, task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
  requested_seq INTEGER NOT NULL, active INTEGER NOT NULL, PRIMARY KEY(instance_id,task_id));
INSERT INTO provider_ignored_completions(instance_id,task_id,requested_seq,active)
SELECT DISTINCT c.instance_id,c.task_id,c.requested_seq,1 FROM personal_cloud_provider_commands c
JOIN tasks t ON t.id=c.task_id AND t.completion_state='open'
JOIN provider_source_items i ON i.adopted_task_id=c.task_id AND i.adoption_state='adopted' AND i.completion_state='completed'
WHERE c.command='reopen' AND (c.state='rejected' OR c.state='cancelled' AND c.error_code IS NOT NULL);
