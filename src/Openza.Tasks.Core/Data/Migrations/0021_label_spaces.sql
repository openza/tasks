ALTER TABLE labels ADD COLUMN space_id TEXT REFERENCES spaces(id);
CREATE INDEX idx_labels_space_id ON labels(space_id);
