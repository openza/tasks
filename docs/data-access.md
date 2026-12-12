# Data access for external tools

Openza Tasks keeps its working data in a local SQLite database. Other tools may read that database directly, and this document defines the small user-facing read contract. It is not a plugin API, and it does not make the internal sync schema stable.

Use the first-party CLI for writes whenever possible. It implements the same validation, transactions, revision handling, provider-write queues, and Personal Cloud intents as the desktop app.

## Database locations

The database file name is `openza-tasks.db` on Linux and `openza_tasks.db` in the Windows MSIX package. Restore points are stored in a `restore-points` directory beside the database.

| Platform and package | Production database | Dev database |
| --- | --- | --- |
| Linux `.deb` or `.rpm` | `$XDG_DATA_HOME/Openza/Tasks/openza-tasks.db` when `XDG_DATA_HOME` is set; otherwise `~/.local/share/Openza/Tasks/openza-tasks.db` | Not applicable; these packages are Production builds. |
| Linux Snap | `$SNAP_USER_COMMON/tasks/openza-tasks.db` inside the Snap environment, normally `~/snap/openza-tasks/common/tasks/openza-tasks.db` on the host | Not applicable; the distributed Snap is a Production build. |
| Linux source run | Not applicable; source runs do not use the Production profile | `$XDG_DATA_HOME/Openza/Tasks Dev/openza-tasks.db` when `XDG_DATA_HOME` is set; otherwise `~/.local/share/Openza/Tasks Dev/openza-tasks.db`; `$OPENZA_TASKS_DEV_DATA_DIR/openza-tasks.db` when that Dev-only override is set |
| Windows MSIX | `%LOCALAPPDATA%\Packages\Openza.OpenzaTasks_<publisher-hash>\LocalState\openza_tasks.db` | `%LOCALAPPDATA%\Packages\Openza.OpenzaTasks.Dev_<publisher-hash>\LocalState\openza_tasks.db` |

The `<publisher-hash>` portion is part of the Windows package family name. Do not derive it from another machine; inspect the installed package on the same machine if exact scripting is required. Packaged Windows CLI data commands are available only after the desktop package has completed its first package setup.

Linux Production data in a Snap and in a native `.deb`/`.rpm` installation are separate profiles, not two views of one file.

## Reading

Direct reads are allowed at any time. Open the database read-only, keep the connection short-lived, and do not use SQLite immutable mode on the live file. With the SQLite URI form, use `mode=ro`:

```python
import sqlite3
from pathlib import Path

database_path = Path(r"<database-path>").expanduser().resolve()
connection = sqlite3.connect(f"{database_path.as_uri()}?mode=ro", uri=True)
```

Replace `<database-path>` with the appropriate path above. Resolving the path before `Path.as_uri()` makes it absolute, and `as_uri()` percent-encodes reserved characters such as `#`; do not concatenate a raw database path into the URI. For example, a synthetic open-task query is:

```sql
SELECT t.id,
       t.title,
       p.name AS project,
       t.planned_on,
       t.deadline_on,
       t.completion_state,
       t.workflow_status
FROM tasks AS t
LEFT JOIN projects AS p ON p.id = t.project_id
WHERE t.completion_state = 'open'
LIMIT 10;
```

### Documented tables and columns

Only the following subset is documented for external reads. Other columns in these tables, and all other tables, are internal implementation details for external tools, even when architecture documents their role.

| Table | Documented columns |
| --- | --- |
| `spaces` | `id`, `name`, `color`, `icon`, `sort_order`, `is_archived`, `created_at`, `updated_at` |
| `projects` | `id`, `space_id`, `parent_id`, `name`, `description`, `color`, `icon`, `sort_order`, `is_favorite`, `is_archived`, `status`, `created_at`, `updated_at` |
| `tasks` | `id`, `space_id`, `project_id`, `parent_id`, `title`, `notes`, `priority`, `completion_state`, `workflow_status`, `planned_on`, `planned_at`, `deadline_on`, `deadline_at`, `reminder_at`, `scheduled_start`, `scheduled_end`, `duration_minutes`, `recurrence_rule`, `created_at`, `updated_at`, `completed_at`, `revision` |
| `labels` | `id`, `name`, `color`, `description`, `sort_order`, `is_favorite`, `created_at` |
| `task_labels` | `task_id`, `label_id` |

Important value conventions:

- IDs are opaque text. `tasks.project_id`, `tasks.parent_id`, `task_labels.task_id`, and `task_labels.label_id` are relationships using those IDs.
- `completion_state` is `open`, `completed`, or `cancelled`; completion is independent of workflow.
- `workflow_status` is `none`, `inbox`, `next`, `waiting`, or `someday`.
- `priority` is `1` highest, `2` high, `3` normal, or `4` low.
- Project `status` is `active`, `completed`, or `archived`. Current writes keep the integer `is_archived` flag consistent with that status, and a project is effectively archived when either it is nonzero or `status` is `archived`.
- Integer boolean columns use `0` for false and `1` for true.
- `planned_on` and `deadline_on` are local civil dates stored as `YYYY-MM-DD` text. `planned_at` and `deadline_at` are optional exact instants associated with those dates. `scheduled_start`, `scheduled_end`, and `reminder_at` are exact instants. `duration_minutes` is a whole number of minutes. Treat `recurrence_rule` as opaque text rather than assuming one provider's recurrence format.
- Timestamp columns can contain integer Unix seconds, integer Unix milliseconds, or a REAL number of Unix seconds with a fractional part. Openza's reader treats REAL values as seconds, integers greater than `100000000000` as milliseconds, and other integers as seconds. External readers should do the same rather than assuming one storage unit.
- `revision` is Openza's optimistic-conflict counter for normal task edits. It is useful as a change hint, not as a global ordering or sync token.

Columns added by later migrations, such as `tasks.reminder_at`, are absent in databases that have not yet been migrated to a schema containing them. Use `PRAGMA table_info(tasks)` when a tool needs to support older databases.

These are raw storage rows, not a complete implementation of smart-list membership or user-visible deletion semantics. In particular, Personal Cloud tombstones, space selection, hierarchy, sorting, and smart-list rules are applied by app projections. Use the CLI (`task list`, `task show`, or `search`) when application projection behavior matters. CLI scope differs from the selected Desktop space: `search` searches all active spaces, and `task list` covers all spaces unless `--space` is supplied, so those results can include tasks hidden by the current Desktop selection.

### Internal storage

Everything outside the documented subset is internal and may change without notice. This includes provider snapshots in `provider_source_items`; provider connection and sync state in tables such as `integrations`, `provider_connections`, `sync_routes`, `sync_item_links`, and `sync_operations`; provider write queues and failures such as `pending_completions`, `pending_task_date_updates`, `pending_task_title_updates`, and `failed_provider_writes`; and all `personal_cloud_*` tables, including `personal_cloud_outbox`, `personal_cloud_checkpoints`, and `personal_cloud_tombstones`.

Application preferences are also internal. On current hosts they are stored in a JSON settings file beside the database (`settings.json` outside the Windows package continuity host and `settings.avalonia.json` inside it) rather than in a public settings table.

## Writing

The supported write path is the Openza Tasks CLI documented in [docs/cli.md](cli.md). The command name depends on the package:

| Installation | CLI command |
| --- | --- |
| Linux `.deb` or `.rpm` | `openza` |
| Linux Snap | `openza-tasks.openza` (or `openza` when the Snap alias is enabled) |
| Windows Production MSIX | `openza` |
| Windows Dev MSIX | `openza-dev` |
| Source Dev checkout | `./dev-cli.sh` |

Replace `<cli>` in the following examples with the command for your installation. Representative synthetic commands are:

```bash
<cli> task add "Example task" --date 2027-01-20 --label example
<cli> task update TASK_ID --status next --priority high
<cli> task complete TASK_ID
<cli> project create "Example project" --space SPACE_ID
<cli> restore-point create --note "Before external edit"
```

Use the real task, project, or space IDs returned by CLI list/show commands in place of `TASK_ID` and `SPACE_ID`. The CLI applies local edits immediately and records the correct synchronization intent in the same write path. When the desktop is not running, queued Todoist writes are sent only by an explicit command such as `<cli> sync run --provider todoist --direction push --scope pending --yes`; queued Personal Cloud changes are sent by `<cli> personal-cloud sync --yes`. Those sync commands can contact external services, so run them only when that is intended. The CLI's explicit provider sync command is Todoist-only. Microsoft To Do connected accounts need Desktop sync for provider reconciliation. If Microsoft To Do is configured and active, `personal-cloud sync --yes` returns `bridge_upgrade_required` before sending Personal Cloud changes, so that cloud-sync case also requires Desktop sync.

Direct SQL writes are **unsupported while the app or another Openza operation is running**. If the app is fully closed, direct SQL writes remain at the user's own risk rather than a supported interface. The reasons are not cosmetic:

- Openza connections set `PRAGMA busy_timeout = 5000`, and first-party operations also coordinate through runtime file leases. An external SQLite client does not take those leases; it can encounter `SQLITE_BUSY`, be serialized between statements of a multi-step app operation, or overlap a coordinated database replacement.
- Supported writes update the task row together with revision and timestamp invariants and, as needed, provider-write rows such as pending completions/date/title updates and Personal Cloud outbox/device-sequence state in one transaction. Direct SQL does not know those rules.
- Personal Cloud pull checkpoints, entity versions, tombstones, and conflict state determine whether later cloud changes are applied. A direct row edit can be invisible to sync, create a conflict, or be overwritten.
- Provider-owned fields can be replaced by the next provider sync even when the local SQL write initially succeeds.
- Migrations assume the invariants produced by the application write paths. External clients also need `PRAGMA foreign_keys = ON`; otherwise SQLite does not enforce the schema's relationships.
- Changing migration or sync tables manually, including `PRAGMA user_version`, can make a database impossible to upgrade or reconcile safely.

If direct SQL is nevertheless used while the app is closed, limit changes to documented user-facing columns in existing rows, preserve relationships and value formats, use one explicit transaction, enable foreign keys, and never edit internal sync or migration state. Creating rows is riskier still because IDs, integration ownership, revision, and cloud/version state must be coherent. This does not make the write supported.

## Schema versioning

`PRAGMA user_version` is the database schema generation understood by the local Openza store. Writable app/CLI startup migrates an older database forward and records the resulting version in that pragma. Read-only CLI commands do not migrate the database; they open an existing compatible schema read-only.

The value is a schema version, not an app release number, and external tools must not change it. When a schema migration changes the meaning or shape of a table or column documented here, the release notes must call that out in `CHANGELOG.md`. Internal-only schema changes do not have the same documentation guarantee.

## Backups before external writes

Before any outside write, create a restore point with the CLI:

```bash
<cli> restore-point create --note "Before external edit"
```

The restore point is written below the channel's `restore-points` directory and uses SQLite's online backup path, so it is safer than copying a live file byte by byte. If making a manual copy instead, close Openza first and copy the database together with any present SQLite sidecar files (`-journal`, `-wal`, or `-shm`) or use SQLite's backup API.

Restore points are rollback copies inside the app's local data profile. They are not durable backups: keep durable protection in the app's OneDrive backup or an explicit exported copy outside the package data directory.
