-- What a computer that already had tasks found when it first compared them with Personal Cloud.
-- One row per pairing, made only when the computer had tasks. state is 'downloading' until the
-- cloud's tasks have been read and compared, then 'complete'. The counts stay NULL when the
-- comparison could not be made, for example with an older Personal Cloud.
CREATE TABLE IF NOT EXISTS personal_cloud_pairing_comparison (
    instance_id TEXT NOT NULL,
    device_id TEXT NOT NULL,
    state TEXT NOT NULL DEFAULT 'downloading',
    paired_at INTEGER NOT NULL,
    compared_at INTEGER,
    local_tasks INTEGER,
    cloud_tasks INTEGER,
    same_id INTEGER,
    same_source INTEGER,
    only_here INTEGER,
    only_here_recent INTEGER,
    only_in_cloud INTEGER,
    same_title INTEGER,
    local_last_changed INTEGER,
    cloud_last_changed INTEGER,
    PRIMARY KEY (instance_id, device_id)
);
