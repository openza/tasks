-- The reminder time the person has already dealt with (opened, dismissed). A reminder waits while
-- reminder_at differs from it. Reminders already past when this is added are settled, so an update
-- never brings up old ones.
ALTER TABLE tasks ADD COLUMN reminder_handled_at INTEGER;
UPDATE tasks SET reminder_handled_at = reminder_at WHERE reminder_at IS NOT NULL AND reminder_at <= unixepoch();
