-- The reminder time that already gave a notification on this computer. It is shown once: such a
-- reminder never comes back as the "Earlier reminder" line. This stays on this computer.
ALTER TABLE tasks ADD COLUMN reminder_shown_at INTEGER;
