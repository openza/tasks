CREATE TABLE recently_deleted_tasks (
    task_id TEXT PRIMARY KEY REFERENCES tasks(id) ON DELETE CASCADE,
    root_id TEXT NOT NULL,
    deleted_at INTEGER NOT NULL,
    project_id TEXT
);

CREATE INDEX recently_deleted_tasks_root ON recently_deleted_tasks(root_id);
