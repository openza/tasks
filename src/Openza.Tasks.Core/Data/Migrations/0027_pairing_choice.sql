-- While a computer that had tasks waits for the user's choice, the cloud's download stays staged
-- (transfer_id) and nothing is uploaded. state is then 'awaiting_choice'.
ALTER TABLE personal_cloud_pairing_comparison ADD COLUMN transfer_id TEXT;

-- Each task as it was when the computer paired. Edits made before the choice are found by comparing
-- with it, so "Combine both" can apply them on top of the cloud's version.
CREATE TABLE IF NOT EXISTS personal_cloud_pairing_base (
    instance_id TEXT NOT NULL,
    device_id TEXT NOT NULL,
    task_id TEXT NOT NULL,
    task_json TEXT NOT NULL,
    PRIMARY KEY (instance_id, device_id, task_id)
);
