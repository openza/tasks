-- What this computer saw in a connected app and still has to tell Personal Cloud: reopen, completed or unlink.
ALTER TABLE personal_cloud_provider_observed_reopens ADD COLUMN observation TEXT NOT NULL DEFAULT 'reopen';

-- Set when the connected app no longer has the item. The user then decides what happens to the task.
ALTER TABLE provider_source_items ADD COLUMN missing_since INTEGER;
