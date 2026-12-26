-- The reminder values this computer and Personal Cloud last agreed on, per task. A difference from the
-- task's own values is a change to send; it also tells which side a downloaded value may replace.
CREATE TABLE IF NOT EXISTS personal_cloud_reminders (
    instance_id TEXT NOT NULL,
    task_id TEXT NOT NULL,
    reminder_at INTEGER,
    handled_at INTEGER,
    PRIMARY KEY (instance_id, task_id)
);
