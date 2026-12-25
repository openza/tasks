-- Manual order of checklist items (child tasks) under their task. NULL: not placed yet;
-- such items sort after numbered ones, then by created time and ID, so existing checklists look the same.
ALTER TABLE tasks ADD COLUMN checklist_order INTEGER;

