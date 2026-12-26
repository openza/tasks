-- The reminder time the person has already dealt with (opened, dismissed). A reminder waits while
-- reminder_at differs from it. Reminders already past when this is added are settled, so an update
-- never brings up old ones.
ALTER TABLE tasks ADD COLUMN reminder_handled_at INTEGER;
UPDATE tasks SET reminder_handled_at = reminder_at WHERE reminder_at IS NOT NULL AND reminder_at <= unixepoch();

-- A time that has already passed when it is saved is not something to be told about. Triggers cover
-- every way of saving one: the editor, the command line, imports, repeats and connected apps.
CREATE TRIGGER IF NOT EXISTS tasks_past_reminder_insert AFTER INSERT ON tasks
WHEN NEW.reminder_at IS NOT NULL AND NEW.reminder_at <= unixepoch()
BEGIN
    UPDATE tasks SET reminder_handled_at = NEW.reminder_at WHERE id = NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS tasks_past_reminder_update AFTER UPDATE OF reminder_at ON tasks
WHEN NEW.reminder_at IS NOT OLD.reminder_at AND NEW.reminder_at <= unixepoch()
BEGIN
    UPDATE tasks SET reminder_handled_at = NEW.reminder_at WHERE id = NEW.id;
END;
