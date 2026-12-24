-- A database written by Openza Tasks 1.6.0 with made-up data: a computer that used Personal Cloud
-- and had one task it never sent. Not hand-edited, except for this header and the version line.
PRAGMA foreign_keys=OFF;
BEGIN TRANSACTION;
CREATE TABLE integrations (
  id TEXT PRIMARY KEY NOT NULL,
  name TEXT NOT NULL,
  display_name TEXT NOT NULL,
  color TEXT DEFAULT '#808080',
  icon TEXT,
  logo_path TEXT,
  is_active INTEGER NOT NULL DEFAULT 0,
  is_configured INTEGER NOT NULL DEFAULT 0,
  config TEXT,
  last_sync_at INTEGER,
  sync_token TEXT,
  created_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now'))
);
INSERT INTO "integrations" VALUES('openza_tasks','openza_tasks','Openza Tasks','#6366f1','database',NULL,1,1,NULL,NULL,NULL,1798055227);
INSERT INTO "integrations" VALUES('todoist','todoist','Todoist','#E44332','check-circle','assets/logos/todoist.svg',0,0,NULL,NULL,NULL,1798055227);
INSERT INTO "integrations" VALUES('msToDo','msToDo','Microsoft To Do','#00A4EF','layout-grid','assets/logos/microsoft.svg',0,0,NULL,NULL,NULL,1798055227);
INSERT INTO "integrations" VALUES('github','github','GitHub','#24292f','code',NULL,0,0,NULL,NULL,NULL,1798055227);
CREATE TABLE labels (
  id TEXT PRIMARY KEY NOT NULL,
  external_id TEXT,
  integration_id TEXT NOT NULL DEFAULT 'openza_tasks' REFERENCES integrations(id),
  provider_connection_id TEXT REFERENCES provider_connections(id),
  name TEXT NOT NULL,
  color TEXT DEFAULT '#808080',
  description TEXT,
  sort_order INTEGER NOT NULL DEFAULT 0,
  is_favorite INTEGER NOT NULL DEFAULT 0,
  provider_metadata TEXT,
  created_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now'))
);
INSERT INTO "labels" VALUES('label_test',NULL,'openza_tasks',NULL,'Example label','#808080',NULL,0,0,NULL,1798055227);
CREATE TABLE pending_completions (
  id TEXT PRIMARY KEY NOT NULL,
  task_id TEXT NOT NULL,
  provider TEXT NOT NULL,
  provider_task_id TEXT NOT NULL,
  completed INTEGER NOT NULL DEFAULT 1,
  completed_at INTEGER,
  created_at INTEGER NOT NULL,
  retry_count INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE pending_task_date_updates (
  id TEXT PRIMARY KEY NOT NULL,
  task_id TEXT NOT NULL,
  provider TEXT NOT NULL,
  provider_task_id TEXT NOT NULL,
  planned_on TEXT,
  planned_at INTEGER,
  created_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now')),
  retry_count INTEGER NOT NULL DEFAULT 0,
  UNIQUE(provider, provider_task_id)
);
CREATE TABLE personal_cloud_applied_changes (
  instance_id TEXT NOT NULL,
  product TEXT NOT NULL CHECK (product = 'tasks'),
  change_seq INTEGER NOT NULL CHECK (change_seq > 0),
  mutation_id TEXT NOT NULL,
  entity_id TEXT NOT NULL,
  applied_at INTEGER NOT NULL,
  PRIMARY KEY (instance_id, product, change_seq),
  UNIQUE (instance_id, product, mutation_id)
);
INSERT INTO "personal_cloud_applied_changes" VALUES('instance_old_computer_example','tasks',1,'mutation_workspace_1','instance',1798055227985);
CREATE TABLE personal_cloud_catalog_mappings (
 instance_id TEXT NOT NULL, catalog_id TEXT NOT NULL, source_item_id TEXT NOT NULL,
 PRIMARY KEY(instance_id,catalog_id), UNIQUE(instance_id,source_item_id)
);
CREATE TABLE personal_cloud_checkpoints (
  instance_id TEXT NOT NULL,
  device_id TEXT NOT NULL,
  product TEXT NOT NULL CHECK (product = 'tasks'),
  last_change_seq INTEGER NOT NULL CHECK (last_change_seq >= 0),
  updated_at INTEGER NOT NULL,
  PRIMARY KEY (instance_id, device_id, product)
);
INSERT INTO "personal_cloud_checkpoints" VALUES('instance_old_computer_example','device_old_computer_example','tasks',1,1798055227985);
CREATE TABLE personal_cloud_deferred_changes (
  instance_id TEXT NOT NULL,
  product TEXT NOT NULL CHECK (product = 'tasks'),
  change_seq INTEGER NOT NULL CHECK (change_seq > 0),
  entity_id TEXT NOT NULL,
  canonical_json TEXT NOT NULL,
  PRIMARY KEY(instance_id,product,change_seq)
);
CREATE TABLE personal_cloud_deferred_historical_completions (
  instance_id TEXT NOT NULL,
  device_id TEXT NOT NULL,
  mutation_id TEXT NOT NULL,
  entity_id TEXT NOT NULL,
  canonical_json TEXT NOT NULL,
  canonical_hash TEXT NOT NULL CHECK(length(canonical_hash)=64),
  created_at INTEGER NOT NULL,
  blocked_artifact_version TEXT,
  PRIMARY KEY(instance_id,device_id,mutation_id)
);
CREATE TABLE personal_cloud_device_state (
  instance_id TEXT NOT NULL,
  device_id TEXT NOT NULL,
  next_device_sequence INTEGER NOT NULL CHECK (next_device_sequence > 0),
  PRIMARY KEY (instance_id, device_id)
);
INSERT INTO "personal_cloud_device_state" VALUES('instance_old_computer_example','device_old_computer_example',2);
CREATE TABLE personal_cloud_entity_versions (
  instance_id TEXT NOT NULL,
  product TEXT NOT NULL CHECK (product = 'tasks'),
  entity_id TEXT NOT NULL,
  entity_version INTEGER NOT NULL CHECK (entity_version > 0),
  updated_at INTEGER NOT NULL,
  PRIMARY KEY(instance_id,product,entity_id)
);
INSERT INTO "personal_cloud_entity_versions" VALUES('instance_old_computer_example','tasks','task_replicated',1,1798055227962);
INSERT INTO "personal_cloud_entity_versions" VALUES('instance_old_computer_example','tasks','task_deleted_later',1,1798055227981);
CREATE TABLE personal_cloud_initial_sync (
    instance_id TEXT NOT NULL,
    device_id TEXT NOT NULL,
    seed_end_sequence INTEGER,
    phase TEXT NOT NULL DEFAULT 'Preparing',
    error_code TEXT,
    report_sequence INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (instance_id, device_id)
);
INSERT INTO "personal_cloud_initial_sync" VALUES('instance_old_computer_example','device_old_computer_example',NULL,'Preparing',NULL,0);
CREATE TABLE personal_cloud_outbox (
  local_sequence INTEGER PRIMARY KEY AUTOINCREMENT,
  mutation_id TEXT NOT NULL UNIQUE,
  product TEXT NOT NULL,
  instance_id TEXT NOT NULL,
  device_id TEXT NOT NULL,
  device_sequence INTEGER NOT NULL CHECK (device_sequence > 0),
  operation TEXT NOT NULL,
  entity_id TEXT NOT NULL,
  canonical_json TEXT NOT NULL,
  canonical_hash TEXT NOT NULL CHECK (length(canonical_hash) = 64),
  created_at INTEGER NOT NULL,
  acknowledged_at INTEGER,
  server_change_seq INTEGER, blocked_artifact_version TEXT,
  UNIQUE (instance_id, device_id, device_sequence)
);
INSERT INTO "personal_cloud_outbox" VALUES(1,'mutation_7aa5857cb9264ad79e7d2e9dd26eeb41','tasks','instance_old_computer_example','device_old_computer_example',1,'task.create','task_unsent','{"baseEntityVersion":null,"clientCreatedAt":"2026-12-23T19:47:08.008Z","deviceId":"device_old_computer_example","deviceSequence":1,"entityId":"task_unsent","instanceId":"instance_old_computer_example","mutationId":"mutation_7aa5857cb9264ad79e7d2e9dd26eeb41","operation":"task.create","payload":{"task":{"completionState":"open","createdAt":"2026-12-23T19:47:08.006Z","id":"task_unsent","spaceId":"space_test","title":"Never sent","workflowStatus":"inbox"}},"product":"tasks","protocolVersion":1}','95165b55016abc6fd918d7bcacd95f6bbf9e8c4a8cff6bb533433945293c5326',1798055228008,NULL,NULL,NULL);
CREATE TABLE personal_cloud_project_choice_mappings (
 instance_id TEXT NOT NULL, choice_id TEXT NOT NULL, integration_id TEXT NOT NULL,
 source_connection_id TEXT NOT NULL, provider_project_id TEXT NOT NULL,
 PRIMARY KEY(instance_id,choice_id)
);
CREATE TABLE personal_cloud_provider_attempts (
  claim_id TEXT PRIMARY KEY, instance_id TEXT NOT NULL, task_id TEXT NOT NULL,
  requested_seq INTEGER NOT NULL, device_id TEXT NOT NULL, account_binding TEXT NOT NULL,
  command TEXT NOT NULL, source_json TEXT NOT NULL,
  state TEXT NOT NULL CHECK(state IN ('claiming','reserved','starting','dispatching','uncertain','outcome','settled','cancelled')),
  result_mutation_id TEXT,
  UNIQUE(instance_id,task_id,requested_seq,device_id)
);
CREATE TABLE personal_cloud_provider_command_cancellations (
  instance_id TEXT NOT NULL,
  device_id TEXT NOT NULL,
  task_id TEXT NOT NULL,
  requested_seq INTEGER NOT NULL CHECK(requested_seq > 0),
  reason TEXT NOT NULL CHECK(reason IN ('missing_source','cancelled_attempt','initial_seed')),
  mutation_id TEXT,
  blocked_artifact_version TEXT,
  created_at INTEGER NOT NULL,
  PRIMARY KEY(instance_id,task_id,requested_seq),
  UNIQUE(instance_id,mutation_id)
);
CREATE TABLE personal_cloud_provider_commands (
  instance_id TEXT NOT NULL, task_id TEXT NOT NULL, requested_seq INTEGER NOT NULL CHECK(requested_seq>0),
  command TEXT NOT NULL CHECK(command IN ('complete','reopen')),
  state TEXT NOT NULL CHECK(state IN ('pending_desktop','confirmed','rejected','cancelled')),
  error_code TEXT, retry_id TEXT,
  PRIMARY KEY(instance_id,task_id)
);
CREATE TABLE personal_cloud_provider_intent_actions (
 instance_id TEXT NOT NULL, intent_id TEXT NOT NULL, canonical_json TEXT NOT NULL,
 phase TEXT NOT NULL, adopted_task_id TEXT, account_binding TEXT NOT NULL,
 source_connection_id TEXT, move_to_project_id TEXT,
 PRIMARY KEY(instance_id,intent_id)
);
CREATE TABLE personal_cloud_provider_observed_reopens (
  instance_id TEXT NOT NULL,
  task_id TEXT NOT NULL,
  observation_id TEXT NOT NULL,
  observed_at INTEGER NOT NULL,
  blocked_artifact_version TEXT,
  PRIMARY KEY(instance_id, observation_id)
);
CREATE TABLE personal_cloud_provider_scope_mappings (
 instance_id TEXT NOT NULL, scope_id TEXT NOT NULL, integration_id TEXT NOT NULL,
 source_connection_id TEXT NOT NULL,
 PRIMARY KEY(instance_id,scope_id), UNIQUE(instance_id,source_connection_id)
);
CREATE TABLE personal_cloud_provider_sources (
  instance_id TEXT NOT NULL, task_id TEXT NOT NULL, source_json TEXT NOT NULL,
  PRIMARY KEY(instance_id,task_id)
);
CREATE TABLE personal_cloud_replica_entities (
  instance_id TEXT NOT NULL,
  product TEXT NOT NULL CHECK (product = 'tasks'),
  entity_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
  PRIMARY KEY(instance_id,product,entity_id)
);
INSERT INTO "personal_cloud_replica_entities" VALUES('instance_old_computer_example','tasks','task_replicated');
INSERT INTO "personal_cloud_replica_entities" VALUES('instance_old_computer_example','tasks','task_deleted_later');
CREATE TABLE personal_cloud_route_mappings (
 instance_id TEXT NOT NULL, route_id TEXT NOT NULL, scope_id TEXT NOT NULL, local_rule_id TEXT NOT NULL, last_requested_json TEXT,
 PRIMARY KEY(instance_id,route_id), UNIQUE(instance_id,scope_id,local_rule_id)
);
CREATE TABLE personal_cloud_source_observations (
    instance_id TEXT NOT NULL,
    task_id TEXT NOT NULL,
    integration_kind TEXT NOT NULL,
    external_id_hash TEXT NOT NULL,
    observed_at INTEGER NOT NULL,
    PRIMARY KEY (instance_id, task_id)
);
CREATE TABLE personal_cloud_task_conflicts (
  mutation_id TEXT PRIMARY KEY,
  instance_id TEXT NOT NULL,
  device_id TEXT NOT NULL,
  entity_id TEXT NOT NULL,
  device_sequence INTEGER NOT NULL,
  canonical_json TEXT NOT NULL,
  base_record_json TEXT,
  rejection_code TEXT
);
CREATE TABLE personal_cloud_task_recovery (
    instance_id TEXT NOT NULL,
    task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
    PRIMARY KEY (instance_id, task_id)
);
CREATE TABLE personal_cloud_tombstones (
  instance_id TEXT NOT NULL,
  product TEXT NOT NULL CHECK (product = 'tasks'),
  entity_id TEXT NOT NULL,
  entity_version INTEGER NOT NULL CHECK (entity_version > 0),
  deleted_at INTEGER NOT NULL,
  purge_after INTEGER,
  PRIMARY KEY (instance_id, product, entity_id)
);
CREATE TABLE personal_cloud_workspace_bootstrap_keys (
 bootstrap_id TEXT NOT NULL REFERENCES personal_cloud_workspace_bootstraps(id) ON DELETE CASCADE,
 section TEXT NOT NULL, entity_id TEXT NOT NULL,
 PRIMARY KEY(bootstrap_id,section,entity_id)
);
CREATE TABLE personal_cloud_workspace_bootstrap_pages (
 bootstrap_id TEXT NOT NULL REFERENCES personal_cloud_workspace_bootstraps(id) ON DELETE CASCADE,
 page_number INTEGER NOT NULL, snapshot_json TEXT NOT NULL,
 PRIMARY KEY(bootstrap_id,page_number)
);
CREATE TABLE personal_cloud_workspace_bootstraps (
 id TEXT PRIMARY KEY NOT NULL, instance_id TEXT NOT NULL, device_id TEXT NOT NULL,
 checkpoint INTEGER, page_count INTEGER NOT NULL DEFAULT 0, record_count INTEGER NOT NULL DEFAULT 0,
 json_bytes INTEGER NOT NULL DEFAULT 0, next_cursor TEXT, complete INTEGER NOT NULL DEFAULT 0,
 last_section INTEGER NOT NULL DEFAULT -1
);
CREATE TABLE personal_cloud_workspace_capabilities (
 instance_id TEXT PRIMARY KEY NOT NULL, workspace INTEGER NOT NULL,
 provider_catalog INTEGER NOT NULL, hydrated INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE personal_cloud_workspace_indirect_versions (
 instance_id TEXT NOT NULL, kind TEXT NOT NULL, entity_id TEXT NOT NULL,
 mutation_id TEXT NOT NULL, entity_version INTEGER NOT NULL,
 PRIMARY KEY(instance_id,kind,entity_id,mutation_id)
);
CREATE TABLE personal_cloud_workspace_local_migration(id INTEGER PRIMARY KEY);
INSERT INTO "personal_cloud_workspace_local_migration" VALUES(11);
CREATE TABLE personal_cloud_workspace_records (
 instance_id TEXT NOT NULL, kind TEXT NOT NULL, entity_id TEXT NOT NULL,
 entity_version INTEGER NOT NULL, canonical_json TEXT NOT NULL,
 PRIMARY KEY(instance_id,kind,entity_id)
);
INSERT INTO "personal_cloud_workspace_records" VALUES('instance_old_computer_example','spaces','space_test',1,'{"color":null,"createdAt":"2026-06-13T00:00:00.000Z","deletedAt":null,"entityVersion":1,"icon":"folder","id":"space_test","isArchived":false,"name":"Example","sortOrder":2,"updatedAt":"2026-06-13T00:00:00.000Z"}');
INSERT INTO "personal_cloud_workspace_records" VALUES('instance_old_computer_example','projects','project_test',1,'{"color":"#123456","createdAt":"2026-06-13T00:00:00.000Z","deletedAt":null,"description":"Description","entityVersion":1,"icon":"folder","id":"project_test","isFavorite":true,"name":"Project","parentId":null,"sortOrder":4,"spaceId":"space_test","status":"active","updatedAt":"2026-06-13T00:00:00.000Z"}');
INSERT INTO "personal_cloud_workspace_records" VALUES('instance_old_computer_example','tasks','task_replicated',1,'{"completedAt":null,"completionState":"open","createdAt":"2026-06-13T00:00:00.000Z","deadlineAt":"2026-06-13T00:00:00.000Z","deadlineOn":null,"deletedAt":null,"durationMinutes":30,"entityVersion":1,"id":"task_replicated","labels":[{"id":"label_test","name":"Example label"}],"notes":"Notes","parentId":null,"plannedAt":"2026-06-13T00:00:00.000Z","plannedOn":null,"priority":3,"projectId":"project_test","recurrenceRule":"weekly","scheduledEnd":"2026-06-13T00:00:00.000Z","scheduledStart":"2026-06-13T00:00:00.000Z","source":null,"sourceOwnerDeviceId":null,"spaceId":"space_test","title":"Replicated","workflowStatus":"none"}');
INSERT INTO "personal_cloud_workspace_records" VALUES('instance_old_computer_example','tasks','task_deleted_later',1,'{"completedAt":null,"completionState":"open","createdAt":"2026-06-13T00:00:00.000Z","deadlineAt":"2026-06-13T00:00:00.000Z","deadlineOn":null,"deletedAt":null,"durationMinutes":30,"entityVersion":1,"id":"task_deleted_later","labels":[{"id":"label_test","name":"Example label"}],"notes":"Notes","parentId":null,"plannedAt":"2026-06-13T00:00:00.000Z","plannedOn":null,"priority":3,"projectId":"project_test","recurrenceRule":"weekly","scheduledEnd":"2026-06-13T00:00:00.000Z","scheduledStart":"2026-06-13T00:00:00.000Z","source":null,"sourceOwnerDeviceId":null,"spaceId":"space_test","title":"Deleted later","workflowStatus":"none"}');
CREATE TABLE projects (
  id TEXT PRIMARY KEY NOT NULL,
  external_id TEXT,
  space_id TEXT NOT NULL DEFAULT 'space_default' REFERENCES spaces(id),
  integration_id TEXT NOT NULL DEFAULT 'openza_tasks' REFERENCES integrations(id),
  provider_connection_id TEXT REFERENCES provider_connections(id),
  name TEXT NOT NULL,
  description TEXT,
  color TEXT DEFAULT '#808080',
  icon TEXT,
  parent_id TEXT,
  sort_order INTEGER NOT NULL DEFAULT 0,
  is_favorite INTEGER NOT NULL DEFAULT 0,
  is_archived INTEGER NOT NULL DEFAULT 0,
  status TEXT NOT NULL DEFAULT 'active',
  provider_metadata TEXT,
  created_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now')),
  updated_at INTEGER
);
INSERT INTO "projects" VALUES('project_test',NULL,'space_test','openza_tasks',NULL,'Project','Description','#123456','folder',NULL,4,1,0,'active',NULL,1781308800000,1781308800000);
CREATE TABLE provider_completion_confirmations (
  confirmation_id TEXT PRIMARY KEY NOT NULL,
  instance_id TEXT,
  task_id TEXT NOT NULL,
  requested_change_seq INTEGER,
  confirmed_at INTEGER NOT NULL
);
CREATE TABLE provider_connections (
  id TEXT PRIMARY KEY NOT NULL,
  workspace_id TEXT NOT NULL DEFAULT 'default' REFERENCES workspaces(id),
  integration_id TEXT NOT NULL REFERENCES integrations(id),
  display_name TEXT NOT NULL,
  account_key TEXT,
  status TEXT NOT NULL DEFAULT 'disconnected',
  settings TEXT,
  last_sync_at INTEGER,
  created_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now')),
  updated_at INTEGER
);
INSERT INTO "provider_connections" VALUES('local_default','default','openza_tasks','Openza Tasks',NULL,'connected',NULL,NULL,1798055227,NULL);
INSERT INTO "provider_connections" VALUES('todoist_default','default','todoist','Todoist',NULL,'disconnected',NULL,NULL,1798055227,NULL);
INSERT INTO "provider_connections" VALUES('mstodo_default','default','msToDo','Microsoft To Do',NULL,'disconnected',NULL,NULL,1798055227,NULL);
INSERT INTO "provider_connections" VALUES('github_default','default','github','GitHub',NULL,'disconnected',NULL,NULL,1798055227,NULL);
CREATE TABLE provider_source_items (
  id TEXT PRIMARY KEY NOT NULL,
  integration_id TEXT NOT NULL REFERENCES integrations(id),
  provider_connection_id TEXT NOT NULL REFERENCES provider_connections(id),
  external_id TEXT NOT NULL,
  provider_task_id TEXT NOT NULL,
  title TEXT NOT NULL,
  description TEXT,
  source_project_id TEXT,
  source_project_name TEXT,
  parent_external_id TEXT,
  suggested_space_id TEXT REFERENCES spaces(id),
  priority INTEGER NOT NULL DEFAULT 2,
  completion_state TEXT NOT NULL DEFAULT 'open',
  planned_on TEXT,
  planned_at INTEGER,
  deadline_on TEXT,
  deadline_at INTEGER,
  recurrence_rule TEXT,
  source_url TEXT,
  snapshot_json TEXT,
  adoption_state TEXT NOT NULL DEFAULT 'not_adopted',
  adopted_task_id TEXT REFERENCES tasks(id),
  first_seen_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now')),
  last_seen_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now')),
  updated_at INTEGER,
  UNIQUE(provider_connection_id, external_id)
);
CREATE TABLE spaces (
  id TEXT PRIMARY KEY NOT NULL,
  name TEXT NOT NULL,
  color TEXT DEFAULT '#808080',
  icon TEXT,
  sort_order INTEGER NOT NULL DEFAULT 0,
  is_archived INTEGER NOT NULL DEFAULT 0,
  created_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now')),
  updated_at INTEGER
);
INSERT INTO "spaces" VALUES('space_default','My space','#808080','Folder',0,0,1798055227,NULL);
INSERT INTO "spaces" VALUES('space_test','Example',NULL,'folder',2,0,1781308800000,1781308800000);
CREATE TABLE sync_field_state (
  id TEXT PRIMARY KEY NOT NULL,
  item_link_id TEXT NOT NULL REFERENCES sync_item_links(id) ON DELETE CASCADE,
  field_key TEXT NOT NULL,
  source_hash TEXT,
  target_hash TEXT,
  last_written_hash TEXT,
  authority_policy TEXT NOT NULL DEFAULT 'source_wins',
  conflict_state TEXT NOT NULL DEFAULT 'none',
  updated_at INTEGER
);
CREATE TABLE sync_item_links (
  id TEXT PRIMARY KEY NOT NULL,
  route_id TEXT NOT NULL REFERENCES sync_routes(id) ON DELETE CASCADE,
  source_connection_id TEXT REFERENCES provider_connections(id),
  source_external_id TEXT NOT NULL,
  local_task_id TEXT REFERENCES tasks(id),
  target_connection_id TEXT REFERENCES provider_connections(id),
  target_external_id TEXT,
  target_kind TEXT NOT NULL DEFAULT 'task',
  state TEXT NOT NULL DEFAULT 'active',
  created_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now')),
  updated_at INTEGER
);
CREATE TABLE sync_operations (
  id TEXT PRIMARY KEY NOT NULL,
  route_id TEXT REFERENCES sync_routes(id) ON DELETE CASCADE,
  connection_id TEXT REFERENCES provider_connections(id),
  item_link_id TEXT REFERENCES sync_item_links(id),
  operation_type TEXT NOT NULL,
  payload TEXT,
  status TEXT NOT NULL DEFAULT 'pending',
  retry_count INTEGER NOT NULL DEFAULT 0,
  last_error TEXT,
  created_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now')),
  updated_at INTEGER
);
CREATE TABLE sync_route_mappings (
  id TEXT PRIMARY KEY NOT NULL,
  route_id TEXT NOT NULL REFERENCES sync_routes(id) ON DELETE CASCADE,
  source_field TEXT NOT NULL,
  target_field TEXT NOT NULL,
  policy TEXT NOT NULL DEFAULT 'source_wins',
  transform TEXT
);
CREATE TABLE sync_routes (
  id TEXT PRIMARY KEY NOT NULL,
  workspace_id TEXT NOT NULL DEFAULT 'default' REFERENCES workspaces(id),
  name TEXT NOT NULL,
  source_connection_id TEXT REFERENCES provider_connections(id),
  target_connection_id TEXT REFERENCES provider_connections(id),
  mode TEXT NOT NULL DEFAULT 'one_way',
  visibility TEXT NOT NULL DEFAULT 'optional',
  schedule TEXT,
  is_enabled INTEGER NOT NULL DEFAULT 0,
  settings TEXT,
  created_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now')),
  updated_at INTEGER
);
CREATE TABLE sync_runs (
  id TEXT PRIMARY KEY NOT NULL,
  route_id TEXT REFERENCES sync_routes(id) ON DELETE SET NULL,
  connection_id TEXT REFERENCES provider_connections(id),
  started_at INTEGER NOT NULL,
  finished_at INTEGER,
  status TEXT NOT NULL,
  summary TEXT,
  error TEXT
);
CREATE TABLE task_enhancements (
  id TEXT PRIMARY KEY NOT NULL,
  task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
  type TEXT NOT NULL,
  content TEXT NOT NULL,
  sort_order INTEGER NOT NULL DEFAULT 0,
  completed INTEGER NOT NULL DEFAULT 0,
  created_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now'))
);
CREATE TABLE task_external_links (
  id TEXT PRIMARY KEY NOT NULL,
  task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
  integration_id TEXT NOT NULL REFERENCES integrations(id),
  connection_id TEXT REFERENCES provider_connections(id),
  external_id TEXT NOT NULL,
  kind TEXT NOT NULL DEFAULT 'issue',
  display_name TEXT NOT NULL,
  url TEXT NOT NULL,
  metadata TEXT,
  created_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now')),
  updated_at INTEGER,
  UNIQUE(task_id, integration_id, external_id)
);
CREATE TABLE task_labels (
  task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
  label_id TEXT NOT NULL REFERENCES labels(id) ON DELETE CASCADE,
  PRIMARY KEY (task_id, label_id)
);
INSERT INTO "task_labels" VALUES('task_replicated','label_test');
INSERT INTO "task_labels" VALUES('task_deleted_later','label_test');
CREATE TABLE tasks (
  id TEXT PRIMARY KEY NOT NULL,
  external_id TEXT,
  space_id TEXT NOT NULL DEFAULT 'space_default' REFERENCES spaces(id),
  integration_id TEXT NOT NULL DEFAULT 'openza_tasks' REFERENCES integrations(id),
  provider_connection_id TEXT REFERENCES provider_connections(id),
  title TEXT NOT NULL,
  description TEXT,
  source_description TEXT,
  project_id TEXT REFERENCES projects(id),
  parent_id TEXT,
  priority INTEGER NOT NULL DEFAULT 2,
  source_integration_id TEXT REFERENCES integrations(id),
  source_connection_id TEXT REFERENCES provider_connections(id),
  source_external_id TEXT,
  source_provider_task_id TEXT,
  source_url TEXT,
  completion_state TEXT NOT NULL DEFAULT 'open',
  workflow_status TEXT NOT NULL DEFAULT 'none',
  planned_on TEXT,
  planned_at INTEGER,
  deadline_on TEXT,
  deadline_at INTEGER,
  scheduled_start INTEGER,
  scheduled_end INTEGER,
  duration_minutes INTEGER,
  recurrence_rule TEXT,
  notes TEXT,
  provider_metadata TEXT,
  source_metadata TEXT,
  local_metadata TEXT,
  created_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now')),
  updated_at INTEGER,
  completed_at INTEGER
  , revision INTEGER NOT NULL DEFAULT 0
, reminder_at INTEGER);
INSERT INTO "tasks" VALUES('task_replicated',NULL,'space_test','openza_tasks',NULL,'Replicated',NULL,NULL,'project_test',NULL,3,NULL,NULL,NULL,NULL,NULL,'open','none','2026-06-13',1781308800,'2026-06-13',1781308800,1781308800,1781308800,30,'weekly','Notes',NULL,NULL,NULL,1781308800,NULL,NULL,1,NULL);
INSERT INTO "tasks" VALUES('task_deleted_later',NULL,'space_test','openza_tasks',NULL,'Deleted later',NULL,NULL,'project_test',NULL,3,NULL,NULL,NULL,NULL,NULL,'open','none','2026-06-13',1781308800,'2026-06-13',1781308800,1781308800,1781308800,30,'weekly','Notes',NULL,NULL,NULL,1781308800,NULL,NULL,1,NULL);
INSERT INTO "tasks" VALUES('task_unsent',NULL,'space_test','openza_tasks',NULL,'Never sent',NULL,NULL,NULL,NULL,2,NULL,NULL,NULL,NULL,NULL,'open','inbox',NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,1798055228,NULL,NULL,0,NULL);
CREATE TABLE time_entries (
  id TEXT PRIMARY KEY NOT NULL,
  task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE,
  start_time INTEGER NOT NULL,
  end_time INTEGER,
  duration INTEGER,
  description TEXT,
  energy_used INTEGER,
  focus_quality INTEGER,
  created_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now'))
);
CREATE TABLE workspaces (
  id TEXT PRIMARY KEY NOT NULL,
  name TEXT NOT NULL,
  created_at INTEGER NOT NULL DEFAULT (strftime('%s', 'now'))
);
INSERT INTO "workspaces" VALUES('default','My workspace',1798055227);
CREATE INDEX idx_task_external_links_task ON task_external_links(task_id, integration_id);
CREATE INDEX ix_provider_completion_confirmations_current
  ON provider_completion_confirmations(instance_id,task_id,requested_change_seq);
CREATE INDEX ix_provider_observed_reopens_pending
  ON personal_cloud_provider_observed_reopens(instance_id,blocked_artifact_version,observed_at);
CREATE INDEX ix_deferred_historical_completions_pending
  ON personal_cloud_deferred_historical_completions(instance_id,device_id,blocked_artifact_version,created_at);
CREATE INDEX ix_personal_cloud_task_conflicts_entity
  ON personal_cloud_task_conflicts(instance_id, entity_id);
CREATE INDEX idx_tasks_integration_id ON tasks(integration_id);
CREATE INDEX idx_tasks_provider_connection_id ON tasks(provider_connection_id);
CREATE INDEX idx_tasks_source ON tasks(source_connection_id, source_external_id);
CREATE INDEX idx_tasks_parent_id ON tasks(parent_id);
CREATE INDEX idx_tasks_project_id ON tasks(project_id);
CREATE INDEX idx_tasks_completion_state ON tasks(completion_state);
CREATE INDEX idx_tasks_workflow_status ON tasks(workflow_status);
CREATE INDEX idx_tasks_planned_on ON tasks(planned_on);
CREATE INDEX idx_tasks_planned_at ON tasks(planned_at);
CREATE INDEX idx_tasks_deadline_on ON tasks(deadline_on);
CREATE INDEX idx_tasks_deadline_at ON tasks(deadline_at);
CREATE INDEX idx_tasks_scheduled_start ON tasks(scheduled_start);
CREATE INDEX idx_projects_integration_id ON projects(integration_id);
CREATE INDEX idx_labels_integration_id ON labels(integration_id);
CREATE INDEX idx_provider_source_items_connection ON provider_source_items(provider_connection_id, adoption_state);
CREATE INDEX idx_provider_source_items_parent ON provider_source_items(provider_connection_id, parent_external_id);
CREATE INDEX idx_sync_item_links_route_source ON sync_item_links(route_id, source_external_id);
CREATE INDEX idx_personal_cloud_outbox_pending
  ON personal_cloud_outbox(product, instance_id, device_id, acknowledged_at, device_sequence);
CREATE INDEX idx_personal_cloud_outbox_source_history
    ON personal_cloud_outbox(instance_id, entity_id, operation, local_sequence DESC);
CREATE INDEX ix_provider_command_cancellations_pending
  ON personal_cloud_provider_command_cancellations(instance_id,device_id,mutation_id,blocked_artifact_version);
DELETE FROM "sqlite_sequence";
INSERT INTO "sqlite_sequence" VALUES('personal_cloud_outbox',1);
COMMIT;
PRAGMA user_version=17;
