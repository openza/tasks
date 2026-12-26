# Openza CLI

The CLI is a first-party interface to the same local task data used by Openza Tasks. Production is the only public channel; source commands always use the maintainer-only Dev channel.

```bash
./dev-cli.sh status
./dev-cli.sh task list --format json
./dev-cli.sh task list --sort created --desc --created-after 2026-08-01 --format json
./dev-cli.sh task add "Prepare release notes" --priority high --label release
./dev-cli.sh task update TASK_ID --status next --date 2026-08-16
./dev-cli.sh task update TASK_ID --title "Updated title"
./dev-cli.sh task add "Write draft" --parent TASK_ID --start 2026-08-16T09:00:00-07:00 --duration 60
./dev-cli.sh task update TASK_ID --clear-parent --clear-schedule
./dev-cli.sh task complete TASK_ID
./dev-cli.sh project create "Release" --space SPACE_ID --color '#6B8AFD'
./dev-cli.sh restore-point create --note "Before bulk edit"
```

Commands:

```text
openza status
openza search <query>
openza task list|show|add|update|complete|reopen|delete
openza space list|create|rename|archive
openza project list|create|rename|update|delete
openza label list|create|update|rename|delete
openza restore-point create|list|restore
openza sync status --provider todoist --direction push --scope pending
openza sync run --provider todoist --direction push --scope pending --yes
openza sync run --provider todoist --direction both --scope all --yes
openza sync failed list
openza sync failed send CHANGE_ID --yes
openza sync failed discard CHANGE_ID --yes
openza personal-cloud status
openza personal-cloud sync --yes
openza personal-cloud conflicts list
openza personal-cloud conflicts resolve TASK_ID --choice keep-desktop --revision REVISION_TOKEN
openza personal-cloud replace-tasks --dry-run
openza personal-cloud replace-tasks --yes --expect-removed 3
openza cloud-budget status
openza cloud-budget allow-once --mutation-id MUTATION_ID --sha256 EXACT_SHA256 --yes
```

Use `--format text|json|tsv` on any leaf command. JSON responses have a stable `schemaVersion` and `data` envelope. Results go to stdout and diagnostics go to stderr.

`cloud-budget` is a maintainer recovery tool for the current channel's saved
Personal Cloud origin. `status` reports the exact FIFO head and its immutable
envelope SHA256 without displaying task contents or credentials. After inspecting
that operation, `allow-once` grants one attempt for that exact ID and SHA256,
expiring after 15 minutes. It makes no network request and changes no outbox row;
use Sync in the app afterward. The permission is durably consumed before sending,
including uncertain outcomes, and charges a full day's estimated write credits.
That charge is added to today's existing spending. This is an explicit exception
to the local upload budget and can take the day's total above its configured
limit. It is excluded from automatic-budget "below 50%" workload claims and does
not guarantee an account-wide quota margin. Review the exact operation and current
usage before granting it. Another attempt requires explicit authorization again.
It does not bypass a
confirmed cloud quota, HTTP-attempt limit, backoff or unavailable local storage.
It cannot target another origin or a later FIFO entry. Source `./dev-cli.sh`
commands affect only Dev; the installed CLI uses its own channel's data.

The current JSON contract is `schemaVersion: 2` for successful results and structured errors. Version 2 reflects the finalized task detail/mutation shape and priority fields; the previously installed 0.1.0 CLI emitted version 1. Consumers must branch on `schemaVersion` rather than treating versions 1 and 2 as interchangeable. Successful responses use `data`; failures write an `error` object with the same schema version to stderr.

`task list --sort created` sorts from oldest to newest; add `--desc` for newest
to oldest. Tasks with equal creation timestamps are ordered by task ID ascending
in either direction. `--created-after DATE` and `--created-before DATE` accept
inclusive UTC calendar dates in `YYYY-MM-DD` form and can be combined. A stored
creation timestamp is normalized to UTC before its date is compared. If both
bounds are supplied, the after date must not be later than the before date.
Without `--sort`, task list keeps its existing ordering.

Single-task commands (`task show`, `add`, `update`, `complete`, and `reopen`)
return one object in `data`; list and search commands return arrays. With
`--format json`, failures use the same versioned envelope on stderr with an
`error` object containing `code`, `message`, `exitCode`, and `details`.

Exit codes are `0` success, `1` unexpected failure, `2` invalid arguments, `3` missing or ambiguous reference, `4` concurrent-edit conflict, `5` missing destructive confirmation, `6` an operation restricted by a provider link or Personal Cloud safety boundary (including an unsafe Keep Desktop replay), or a restore point that can't be read or was made by a newer version, and `7` a sync or connection operation already in progress, or another program using the database during a restore. A missing conflict ID returns `3` even when a revision is supplied; a stale revision returns `4`. Task update, complete, reopen, and delete accept `--revision` for optimistic concurrency; task deletion also requires `--yes`. Space, project, and label records have no revision field in the shared models, so their management commands do not accept `--revision`.

## Versioned TSV schemas

Every leaf command that accepts `--format tsv` writes a header even when there are no result rows. The first column is always `schema_version`, and every v1 record contains `1` in that column. Consumers should select a parser by that value and field names rather than relying on display text.

Additive columns may be appended to a v1 header and its rows without changing the version. Readers should ignore columns they do not recognize. The label commands append `space_id` after their existing columns; an empty value means All spaces.

TSV v1 uses reversible backslash escaping for every string field. Decode fields from left to right after splitting on literal tab characters:

- `\\` represents one backslash.
- `\t` represents a tab.
- `\r` represents a carriage return.
- `\n` represents a line feed.

The encoder always escapes backslashes first, so the sequences are unambiguous. The `labels` field is a JSON array of label-name strings before TSV escaping; decode TSV escaping and then parse that field as JSON. This preserves commas and other punctuation inside individual label names. Text and JSON formats do not use the TSV escaping rules.

The current v1 columns are:

| Command | Columns after `schema_version` |
| --- | --- |
| `status` | `channel`, `data_directory`, `database_path`, `open`, `completed` |
| `search` | `kind`, `id`, `space_id`, `title`, `subtitle`, `snippet` |
| `task list` | `id`, `title`, `status`, `priority`, `planned_on`, `completed` |
| `task show` | `id`, `title`, `space_id`, `project_id`, `status`, `completed`, `priority`, `planned_on`, `deadline_on`, `notes`, `labels`, `revision` |
| `task add`, `task update`, `task complete`, `task reopen` | same as `task show` |
| `task delete` | `deleted`, `id` |
| `task restore` | `id`, `restored` |
| `task to-project` | `dry_run`, `task_id`, `project_id`, `project_name`, `moved_count`, `kept_count`, `original_deleted`, `restore_point`, `not_carried_over` |
| `space list`, `project list` | `id`, `name`, `detail` |
| `label list` | `id`, `name`, `detail`, `space_id` |
| `space create`, `space rename`, `space archive` | `id`, `name`, `color`, `icon`, `sort_order`, `is_archived` |
| `project create`, `project rename`, `project update` | `id`, `space_id`, `name`, `description`, `color`, `icon`, `status`, `is_archived`, `is_favorite` |
| `project update --space` | `project_id`, `space_id`, `task_count`, `completed_task_count`, `subtask_count`, `child_project_count`, `label_count` |
| `project delete`, `label delete` | `deleted`, `id` |
| `label create`, `label update`, `label rename` | `id`, `name`, `color`, `description`, `space_id` |
| `restore-point create`, `restore-point list` | `file_name`, `created_at`, `size_bytes`, `reason`, `note`, `task_count`, `project_count`, `space_count`, `integrity_status` |
| `restore-point restore` | `restored`, `file_name` |
| `sync status` | `provider`, `direction`, `scope`, `configured`, `active`, `credential_available`, `pending_completions`, `pending_reopens`, `pending_date_updates`, `total_pending`, `last_full_sync_at` |
| `sync run` | `provider`, `direction`, `scope`, `planned`, `applied`, `remaining`, `success` |
| `personal-cloud status` | `connected`, `last_sync_at`, `checkpoint_sequence`, `pending_changes`, `pending_provider_commands`, `initial_sync_phase`, `dispatch_error`, `persisted_failures`, `errors` |
| `personal-cloud sync` | `success`, `provider_count`, `cloud_pushed`, `cloud_pulled`, `checkpoint`, `bridge_confirmed`, `bridge_rejected`, `bridge_uncertain`, `bridge_pending`, `error` |
| `personal-cloud conflicts list` | `task_id`, `title`, `field_count`, `revision_token` |
| `personal-cloud conflicts resolve` | `task_id`, `choice`, `resolved` |
| `personal-cloud replace-tasks` | `replaced`, `tasks_here`, `tasks_in_cloud`, `removed`, `removed_from_recently_deleted`, `added`, `kept` |

For example, `task show --format tsv` begins with:

```text
schema_version  id  title  space_id  project_id  status  completed  priority  planned_on  deadline_on  notes  labels  revision
```

The text form exposes the same fields as key/value rows. JSON uses the versioned envelope and corresponding camel-case properties. Label arguments resolve an exact label ID first, then a unique case-insensitive name. An unmatched label value intentionally creates a local label; an ambiguous name must be replaced with an exact ID.

Task JSON renders `priority` as `highest`, `high`, `normal`, or `low`, and also
includes `priorityValue` as `1`, `2`, `3`, or `4` respectively. Workflow status
accepts `none`, `inbox`, `next`, `waiting`, or `someday`. `none` means no workflow
status is assigned; it does not change the task's project. Defaults remain unchanged.
Open None tasks appear in Projects > All tasks, in their project or No project, and in applicable date views, but not Inbox.
Task-list views accept `open`,
`no-project`, `inbox`, `next` (`next-actions` is an alias), `waiting`, `someday`, `today`,
`calendar`, `overdue`, `completed`, or `all`. The default `open` view matches
**Projects > All tasks** on desktop. `no-project` lists open top-level tasks
without a project, regardless of workflow status; checklist items (subtasks)
count as part of their task. Add `--include-subtasks` to list items too. Use `--space` to scope the
list to one space. Dates use `YYYY-MM-DD`.

`project list --format json` includes an `openStatusCounts` object for every
project, with integer counts for `none`, `inbox`, `next`, `waiting`, and
`someday` (zero when there are no matches). These counts cover open top-level tasks;
checklist items (subtasks) count as part of their task. Text and TSV project list columns are unchanged.

Each project also has a `status`: `active` or `completed`. A completed project
stays in the list, so check `status` before treating a project as open. Archived
projects are not listed.

Workflow status is independent of completion and project assignment. `none`
means no workflow status; `inbox` is the default and is not the same as `none`.
Supported statuses are `none`, `inbox`, `next`, `waiting`, and `someday`.

### Statuses and fields

Workflow status is independent of completion and project assignment:

| Status | Meaning |
| --- | --- |
| `none` | No workflow status is assigned. |
| `inbox` | Default capture status; Inbox view includes open Inbox tasks without a project. |
| `next` | Selected as a next action. |
| `waiting` | Waiting on an external event or person. |
| `someday` | Deferred for possible later action. |

Completion is separate from workflow status. `task show --format json` exposes
these fields; nullable values are `null`, and `labels` is an array:

| Field | Meaning and mutability |
| --- | --- |
| `id` | Stable task ID; read-only. |
| `title` | Task title; editable for local tasks and writable Todoist- or Microsoft To Do-linked tasks. Linked title edits queue a title-only write; pending or failed writes protect the Openza title through provider pulls. Provider descriptions are read-only. |
| `spaceId` | Space ID; editable except a provider-linked subtask cannot change space independently. |
| `projectId` | Optional project ID; editable when listed in `editableFields`. |
| `status` | Workflow status (`none`, `inbox`, `next`, `waiting`, `someday`); editable as a local enhancement when listed in `editableFields`, independent of completion. |
| `completed` | Completion flag; editable when listed in `editableFields`, independent of workflow status. |
| `priority` | `highest`, `high`, `normal`, or `low`; editable when listed in `editableFields`. |
| `priorityValue` | Numeric priority: `1` highest through `4` low; read-only representation of `priority`. |
| `plannedOn` | Optional planned date (`YYYY-MM-DD`); editable when listed in `editableFields`. |
| `plannedAt` | Optional planned instant; read-only through the CLI (`--date` changes `plannedOn`). |
| `deadlineOn` | Optional deadline date (`YYYY-MM-DD`); editable when listed in `editableFields`. For non-recurring Microsoft To Do tasks this maps to the provider due date. For recurring Microsoft To Do tasks it stays read-only. |
| `deadlineAt` | Optional deadline instant; read-only through the CLI (`--deadline` changes `deadlineOn`). |
| `notes` | Optional task notes; editable when listed in `editableFields`. |
| `labels` | Label names attached to the task; editable when listed in `editableFields`. |
| `isRecurring` | True when the effective recurrence rule is non-empty; read-only derived value. |
| `recurrenceRule` | Effective recurrence rule. Local unlinked tasks list it in `editableFields` and set it with `--repeat`; provider rules are source-owned. |
| `revision` | Optimistic-concurrency revision; read-only. |
| `reminderAt` | Optional reminder instant with an explicit UTC offset; editable when listed in `editableFields`. |
| `parentId` | Optional parent task ID; editable for local tasks and source-owned for provider-linked tasks. |
| `childCount` | Number of direct subtasks; read-only. |
| `scheduledStart` | Optional scheduled start instant; editable when listed in `editableFields`. |
| `scheduledEnd` | Optional scheduled end instant; read-only and calculated from `scheduledStart` and `durationMinutes`. |
| `durationMinutes` | Optional scheduled duration; editable when listed in `editableFields`. |
| `source` | `local` or the stable provider integration ID (for example, `todoist`); read-only. |
| `editableFields` | Read-only list of task JSON field names that the CLI currently supports mutating for this task. Writable Todoist and Microsoft To Do links include `title`. Recurring Microsoft To Do tasks omit `plannedOn` and `deadlineOn`. Provider-linked tasks omit `parentId`, and linked subtasks also omit `spaceId`. |
| `createdAt` | Stored creation timestamp; read-only. Local tasks use when they entered Openza. Linked tasks use the provider's creation time when stored, otherwise when they entered Openza. |
| `updatedAt` | Nullable timestamp of the last stored task update; read-only. |
| `completedAt` | Nullable Openza-stored completion timestamp; for provider-linked tasks it may record when sync observed completion, not the provider's original completion time; null when unset. Read-only. |
| `recurrenceOwner` | `local`, the stable provider integration ID, or `null` when not recurring; read-only. |
| `repeat` | Everyday description of an Openza repeat, such as `Every weekday`; `null` for provider or no repeat. Read-only. |
| `nextRepeatOn` | Date the next round would get if this open Openza repeating task were finished today; `null` otherwise or when the repeat ends with this round. Read-only. |

`editableFields` is authoritative for the particular task and uses the same
field names as task JSON (`status`, not `workflowStatus`). It lists fields the
CLI exposes through `task update`, `task complete`, and `task reopen`; it does
not promise that a provider accepts or stores every edit. Fields such as
`status` and `notes` are Openza-owned local data. For Todoist-linked tasks, the
editable list includes `title` and can include `projectId`, `status`, `completed`, `priority`,
`plannedOn`, `deadlineOn`, `notes`, `labels`, `reminderAt`, `scheduledStart`, and
`durationMinutes`. A top-level linked task can also edit `spaceId`; a linked
subtask cannot change space independently. Linked providers own `parentId`
and their recurrence. CLI help on
`task show` and `task update` summarizes these boundaries.

Task JSON remains `schemaVersion: 2` and adds `source` (`local` or the stable
provider integration ID, such as `todoist`), `editableFields`, `createdAt`,
nullable `updatedAt` and `completedAt`, and nullable `recurrenceOwner`.
Title edits for Todoist and Microsoft To Do queue provider write-back.
`isRecurring` reflects the effective rule; `recurrenceOwner` identifies whether
that rule is local or provider-owned. Task search entries retain `kind` and
`snippet` and include a full `task` object with the same shape as `task show`;
project hits include the complete `project` object. Previous summary fields
remain for compatibility.

Provider-linked subtasks cannot be moved to another space on their own; move
their parent and subtasks together. This restricted operation returns exit code
6. Personal Cloud itself still refuses renames of provider-linked tasks.

For non-recurring linked tasks, set or clear a Todoist due date with
`--date` or `--clear-date`, and a Microsoft To Do due date with
`--deadline` or `--clear-deadline`. A different day queues a date-only
update; leaving the day unchanged preserves an existing exact time. The
separate Openza planning date is never written to Microsoft To Do. Dates on
recurring Microsoft To Do tasks stay read-only; attempting to change them
returns exit code 6.

Repeats for local tasks use `task update <id> --repeat "<phrase>"`, for example
`every day`, `every 3 days`, `every weekday`, `every mon, thu`,
`every 2 weeks on mon, wed`, `every month on the 31st`,
`every month on the third saturday`, `every month on the last friday` or
`every year on 24 dec`. The rule text (`openza-repeat/1;...`) is accepted too.
`--repeat-after-completion` counts a plain interval (`every 3 days`) from the day
the task is finished instead of following a calendar pattern. `--repeat-until
YYYY-MM-DD` or `--repeat-times N` ends the repeat. A task without a Date or
Deadline gets the first matching day. `--clear-repeat` stops repeating and keeps
the task. `task complete` keeps the task in Completed and creates the next round;
`task reopen` takes back that next round while it is unchanged. `task skip <id>`
moves an open repeating task to its next date without finishing it, and is
refused on the last counted round. Setting a repeat on a provider-linked task
returns exit code 6. JSON adds nullable `repeat` and `nextRepeatOn`; text details
add `repeat` and `next_repeat_on` lines for repeating tasks. TSV v1 columns are
unchanged.

Reminders use `--reminder 2027-07-01T09:30:00-07:00` on `task add` or
`task update`; `task update --clear-reminder` clears the value. The instant
must include `Z` or an explicit UTC offset. JSON task output adds nullable
`reminderAt`; text task details add `reminder_at`. TSV v1 columns are unchanged.
Reminders sync between computers through a Personal Cloud that supports them.
The CLI only stores the time; the desktop app shows the notification.

`task checklist ID` lists a task's checklist items (its direct subtasks) in their
shared order. `task move-item ID` moves one item among the items of its task with
exactly one of `--first`, `--last`, `--up`, `--down`, `--before OTHER` or
`--after OTHER`, and prints the checklist in its new order. Use `--revision N`
to refuse the move if the item changed. Exit codes: 2 for a task that is not an
item, a missing choice or an item of another task, 3 not found, 4 changed
meanwhile. With Personal Cloud connected, the new order syncs to your other
computers; a cloud too old for it keeps the change waiting on this computer.

`task delete ID --dry-run` reports the task title and count of all subtasks
(descendants, including nested levels) without changing data and does not
require `--yes`. `task delete ID` moves the task and its descendants to Recently
deleted. With descendants, confirm with `--yes`. Use `--permanent --yes`
to skip Recently deleted. Deletion reports the task ID, title, and
deleted descendant count. Personal Cloud represents each task deletion with
one `task.delete` mutation for that entity, so subtree deletion stages one per
task. JSON uses `title`,
`subtaskCount` for previews and `deletedSubtaskCount` for completed deletions;
the TSV v1 `deleted`, `id` columns remain frozen.

`task to-project ID [--dry-run] [--revision N]` turns a task with checklist
items (its subtasks) into a project. It first makes a restore point; if that
fails, nothing else happens. Then, in one local transaction, it creates an
active project in the task's Space, named with the task's title and with the
task's notes as the project's notes, moves the items into it and moves the task
to Recently deleted, where it can be restored. Unfinished items become project
tasks with status Inbox and no parent; finished items keep their status. Items
keep their dates, labels, priority and notes, and deeper items stay under their
item and move with it, keeping their status. The new project is never nested,
even when the task was in a project, and its name may repeat an existing one.
The task's own Date, Deadline, labels, priority, repeat, reminder and time block
stay on it in Recently deleted and are listed as not carried over; no next
round of a repeating task is made. A task linked to Todoist or Microsoft To Do
stays, still linked; its Openza items and copied Microsoft steps move. Items
that are Todoist subtasks stay under the task and are reported as kept. Nothing
is written to Todoist or Microsoft To Do. With Personal Cloud, the transaction
queues the project, then one change per moved task (project, status and parent
together), then the task's deletion.

`--dry-run` lists the project name, the items that move with their new status,
the items that stay and what is not carried over, without writing or making a
restore point. Exit codes: 2 when the task has no items, 3 when it is not found,
4 with "This task changed. Try again." when `--revision` does not match or the
task or an item changed while it ran (nothing changes), and 6 when every item
is a Todoist subtask. JSON reports `dryRun`, `taskId`, `projectId` (null for a
dry run), `projectName`, `spaceId`, `movedTaskIds`, `keptTaskIds`, `moves`
(`id`, `title`, `parentId`, `status`, `completed`), `kept` (`id`, `title`,
`linkedTo`), `originalDeleted`, `restorePoint` (the restore point's file name,
null for a dry run), `notCarriedOver` and `linkedTo`.

`task update`, `task complete`, `task reopen`, and `task delete` accept multiple
IDs. Multi-ID results are in input order, and the first failed result determines
the exit code. If an operation includes descendants, a selected descendant is
covered by its selected ancestor rather than edited twice. `--revision` is
single-ID only; multi-ID deletion requires `--yes` unless previewing.

Multi-ID JSON returns an array of results with `id`, `exitCode`, `code`,
`message`, `coveredBy`, `title`, and `subtaskCount`. TSV columns are
`id`, `exit_code`, `code`, `message`, `covered_by`, `title`, and
`subtask_count`. Single-ID output is unchanged.

`task list --view deleted` lists tasks in Recently deleted. `task restore ID`
restores the task and the subtasks deleted with it within 30 days and reports
the ID and number of restored tasks. If their original project is gone, the
affected tasks are restored to Inbox.

Safety restore points created before restore, import, or migration retain the
newest ten independently of event-backup retention. A `pre-pairing` restore point,
saved by the desktop app before it pairs with Personal Cloud, is never removed by
retention; only deleting it removes it. Failed provider writes are
separate from active pending intent. Completion, date, and title updates are
retried up to five counted attempts; HTTP 404/410 drops the obsolete write. HTTP 401/403
errors appear in `sync status` and `sync failed list` without consuming retries;
those writes remain queued until a successful retry or manual discard. `sync failed list` shows failed writes and
`sync failed discard ID --yes` removes the error record and any exact matching
pending intent; a newer replacement intent is preserved. Processing continues
after a failed provider write.

Subtasks can be created with `task add --parent TASK_ID`. When `--space` is
omitted, the new subtask uses its parent's space; an explicit different space
is rejected. `task update TASK_ID --parent PARENT_ID` moves a task beneath that
parent, and `--clear-parent` returns it to the top level. Parent and child must
be in the same space, and updates that would create a hierarchy cycle are
rejected. Parent changes are refused for provider-linked tasks because their
provider may overwrite local parent changes on the next sync. Changing a task's
space moves the whole task tree, including subtasks, to match Desktop behavior.
Task lists contain top-level tasks by default; use `--include-subtasks` to
include nested tasks. The `no-project` view always includes matching subtasks.

Task JSON from `task list` and single-task commands add `parentId` (null for a
top-level task) and `childCount` (the number of direct children). They also add
nullable `scheduledStart`, `scheduledEnd`, and `durationMinutes` fields.
Scheduled instants are ISO 8601 values with an explicit `Z` or UTC offset;
duration is a positive whole number of minutes. `task add` and `task update`
accept `--start` and `--duration`; duration requires a scheduled start, and the
end is calculated from the start and duration. Updating only `--start` reuses
an existing duration to recalculate the end. Calendar edits that submit both
interval endpoints recalculate duration from that interval; schedule edits do
not change the planned date. `task update --clear-schedule`
clears the start, end, and duration. Text task details add `parent_id`,
`child_count`, `scheduled_start`, `scheduled_end`, and `duration_minutes`.
These JSON fields are additive to schema version 2; TSV v1 task columns above
remain unchanged.

Scheduled start, end, and duration are local task fields on older Personal Cloud
schemas that do not support workspace task patches. Workspace-capable schemas
queue schedule edits for Personal Cloud synchronization.

Spaces, projects, and labels can be managed from the CLI as well as listed.
`space create NAME` accepts optional `--color` and `--icon`; `space rename ID
NAME` renames a space, and `space archive ID --yes` archives one. The final
active space cannot be archived. Space create/rename/archive results contain
`id`, `name`, `color`, `icon`, `sortOrder`, and `isArchived` in JSON.
Space, project, and label colors accept `#RRGGBB` hexadecimal values or standard
named colors such as `red`. Space, project, and label create, rename, update,
and archive commands use labeled text fields; their list commands retain one
unlabelled row per reference. JSON and versioned TSV columns are unchanged.

`project create NAME --space SPACE_ID_OR_UNIQUE_NAME` creates a local project;
`--description`, `--color`, and `--icon` are optional. `project rename ID NAME`
renames one. `project update ID` accepts `--name`, `--description`,
`--clear-description`, `--color`, `--icon`, `--clear-icon`, `--status
active|completed|archived`, `--favorite`, and `--unfavorite`; specify at least
one field. Non-local projects retain Desktop's local rename behavior; changing
other project fields remains restricted to local projects. `project delete ID
--yes` deletes a local project and moves its
tasks to Inbox. Create/rename/update results contain `id`, `spaceId`, `name`,
`description`, `color`, `icon`, `status`, `isArchived`, and `isFavorite`.

`project update ID --space SPACE_ID_OR_UNIQUE_NAME [--name NEW_NAME] [--dry-run]`
moves a project, its child projects, and its open and completed tasks and
subtasks. A real move creates a restore point before writing. Use
`--dry-run --format json` to preview the task, completed task, subtask,
child project, and label counts, affected label names, and name clashes
without writing or creating a restore point. Exit `0` means success;
exit `4` means a name clash or a subtask with a parent outside the move.
JSON lists these subtasks in `blockedTasks`; move or detach them before
retrying. Use `--name` to resolve a clash for the
project itself; rename conflicting children before retrying. No provider
writes are made.

`label list --space SPACE` lists labels visible in that Space, including
All-spaces labels. Without a flag it uses the default Space; use `--all` to
list labels in every Space. `label create NAME` accepts `--space SPACE` or
`--all-spaces` (the default), plus optional `--color` and `--description`.
Label names are case-insensitive within a Space. Task add and update resolve
label names in the task’s destination Space and create new names in that Space.

`label update ID --space SPACE` and `label update ID --all-spaces` change a
label’s scope. If the new scope removes the label from tasks in other Spaces,
the command lists the counts and exits 5 unless you pass `--force`.
Label output uses `spaceId` in JSON and `space_id` in TSV; All spaces is
represented by JSON `null` or an empty TSV field. `label rename ID NAME`
renames a local label. `label delete ID --yes` deletes a local label and removes
it from its tasks. Both operations are refused for provider-owned labels and
while Personal Cloud is connected; local-only setups continue to support them.
Delete results for projects and labels contain `deleted` and
`id`. All delete subcommands and `space archive` require `--yes`; without it
they exit 5 and make no requested change.

Restore points are local database snapshots in the current channel's restore
directory. `restore-point create [--note TEXT]` saves one; `restore-point list`
lists snapshots newest first; `restore-point restore FILE_NAME --yes` restores
the exact filename returned by the list. Restore creates a pre-restore safety
point automatically. Create/list JSON entries contain `fileName`, `createdAt`,
`sizeBytes`, `reason`, `note`, `taskCount`, `projectCount`, `spaceCount`, and
`integrityStatus`; restore returns `restored` and `fileName`. Listing is
read-only. Creating a restore point and restoring one do not contact a provider.
Restore is refused while Personal Cloud is connected because rollback isn't
supported with the cloud on yet. It is also refused before replacing the
database if the live database contains pending provider writes (including Todoist
completions and planned-date updates), if the selected snapshot contains them and
its Personal Cloud identity doesn't show that it came from another computer, or if
the live database contains unresolved Personal Cloud edits, conflicts, deferred
changes, provider commands, or incomplete sync. The same Personal Cloud check
applies to a snapshot from this computer's current cloud connection. Sync or
resolve those changes first. An unfinished initial-sync
record remains blocking if its device is disconnected or the sync is abandoned,
because restore cannot safely distinguish it from active incomplete sync. Restore
preserves the live device-sequence and initial-report high-water marks.

A snapshot from another computer or another Personal Cloud connection is restored
as local data, also when the live database is missing. Tasks, projects, Spaces
and labels are kept. The snapshot's cloud device identity, sequence numbers,
unsent-change queue, conflicts and provider commands are removed from the
restored copy, so nothing is sent as the old computer. The snapshot file is not
changed. A notice on standard error says what to reconnect, how many items had
changes that never reached the cloud, how many deletions never reached it, and how
many tasks brought back from Recently deleted the cloud still has as deleted. After pairing, the cloud version replaces
restored items it also has, items since deleted in the cloud are removed, and
tasks the cloud never had are uploaded.

Completion, date and title changes in that snapshot that were still waiting for a
connected app are moved to `sync failed list`. Sync never sends them, and provider
pulls keep the local value. The restore notice says how many there were and how
many can't be sent as things are. `sync failed send ID --yes` queues one for the next
sync. The CLI can sync only Todoist, so a Microsoft To Do change waits for the
app's next sync. `sync failed discard ID --yes` drops it, and the next pull then
takes the provider's value. Sending is refused with `change_not_sendable` (exit code `6`)
until a sync after the restore has seen the task in the connected app; restoring
again needs another sync. It is also refused
when the task is gone, is no longer linked, or has a different value now, when
Personal Cloud handles the completion, and for completion or date changes on a
repeating task.

Restoring any snapshot keeps its Recently deleted tasks. Their deletion dates move
forward together, so each one stays restorable for at least another week.

Restore prepares and checks a private copy, then replaces the live database in one
step. If it fails or is cancelled before that step, the live database is unchanged.
If another program is still using the live database, restore is refused with
`database_in_use` (exit code `7`); close it and try again.
A snapshot from a newer version of Openza Tasks is refused with `backup_too_new`;
update Openza Tasks first. A snapshot that can't be read is refused with
`backup_unreadable`. If its waiting changes can't all be kept, it is refused with
`waiting_changes_conflict`. All three return exit code `6`.
Provider date-update rows that fail to apply (for example, when the referenced
remote task has been deleted) remain queued and continue to block restore; Phase A
does not discard them.
Manual restore points cannot evict pre-restore, pre-import, or pre-migration
safety points. Restore points replace local data only; they do not undo Personal Cloud changes, and later sync may reapply remote state.

Task JSON from both `task list` and single-task commands includes
`isRecurring` and `recurrenceRule`. `isRecurring` is `true` exactly when the
canonical domain `recurrence_rule` contains a non-blank pattern;
`recurrenceRule` contains that provider pattern or Openza rule, or is `null` for a one-time
task. Openza has no separate canonical next-occurrence field: the current
occurrence date remains available through the existing `plannedOn` and
`deadlineOn` fields. This is an additive JSON v2 field extension. TSV v1 stays
unchanged for compatibility; agents that need recurrence metadata should use
JSON.

Task lists contain top-level tasks by default so their totals match `status`.
Use `--include-subtasks` to return nested tasks too. `search --limit` caps the
combined task and project result set, rather than applying separately to each
kind. Label filters accept the exact ID returned by `label list` or a unique
case-insensitive name; matching by the resolved name also keeps legacy/provider
label records logically grouped.

Provider connection and disconnection remain desktop workflows. CLI provider
sync supports Linux Secret Service and Windows credential reads using the same
channel-specific key as the desktop. The Windows MSIX exposes the CLI as
`openza-dev` in Dev and `openza` in Production; it uses the package's Desktop
LocalState and PasswordVault. Unpackaged Windows CLI runs use Windows Credential
Manager. The CLI reads credentials only; the package vault resource is
`Openza.Tasks.Desktop/{packageFamily}/{credentialNamespace}`. It does not prompt
for, print, save, or remove provider tokens.
Packaged CLI data commands are restricted until the Desktop app has completed
Windows continuity setup. Open Openza Tasks Desktop once before using the
packaged CLI; it never performs or repairs that transition itself.

The existing queue-only contract remains available:

```text
--provider todoist --direction push --scope pending
```

`sync status` reads local integration state, credential availability, last
full-sync time, aggregate pending counts, and provider-write error summaries;
`total_pending` includes queued title updates in both JSON and TSV. JSON also
exposes `data.pending.titleUpdates`; the TSV v1 columns remain unchanged and do
not add a per-title count. It reveals no task IDs, titles, or tokens and makes
no provider request. Status
errors are sanitized to authentication/permission categories or a generic
failure summary; use `sync failed list` for recorded error details. Errors are
included in text and JSON output; the TSV v1 schema remains unchanged. `sync run`
requires `--yes` when queued work exists; a zero-work push succeeds without
confirmation and makes no provider request. The flag authorizes all pending writes present when the command acquires
the provider-sync lease. A prior status or confirmation count is advisory because
new local changes may be queued later. A provider that is not already configured,
active, and credentialed exits `6`.

For a full Todoist fetch/apply cycle, use:

```text
--provider todoist --direction both --scope all
```

This calls the shared `TaskSyncEngine` used by Desktop. It pushes queued date,
title, and completion writes, fetches the provider snapshot, updates source items, and
applies the saved routing rules. Full sync always requires `--yes`; it can also
send provider writes or perform routing-driven remote project moves. The JSON
result adds a `fullSync` summary while the existing TSV v1 `sync run` columns
remain unchanged. Both sync modes serialize with Desktop's provider-sync lease.
Neither command configures or activates a provider implicitly.

## Personal Cloud

`personal-cloud status` is local-only. It reports whether a connection profile is
saved, the timestamp and sequence of the last recorded cloud checkpoint, pending
Personal Cloud outbox changes, pending provider-bridge commands, initial-sync
progress, and durable dispatch/error codes. It does not contact the cloud or
display credentials. `errors` includes initial-sync, dispatch, rejected outbox,
and rejected provider-command codes; `persisted_failures` groups durable
rejections by source and code. The status path does not repair or write dispatch
state.

`personal-cloud sync --yes` runs the shared connected-sync orchestration: active
Todoist sync, Personal Cloud sync with initial-sync staging and outbox draining,
the provider bridge, and the follow-up cloud pass. This keeps the Desktop
orchestration and its bridge guards; Microsoft To Do and account setup are not
configured by the CLI. If Microsoft To Do is active, CLI cloud sync refuses to
run rather than publishing its provider scope as unavailable; use Desktop sync.
Confirmation is required because the command may send
queued cloud changes and provider commands. If the desktop is not running, this
explicit command is how queued Personal Cloud changes are sent. No background
sync occurs from the CLI between invocations.

`personal-cloud conflicts list` uses the shared task application service and
returns unresolved task conflicts with revision tokens. Resolve one with
`personal-cloud conflicts resolve TASK_ID --choice keep-desktop|keep-cloud
--revision REVISION_TOKEN`; the revision token prevents resolving a card that
changed after it was listed. Connect and disconnect remain desktop-only.

`personal-cloud replace-tasks` replaces the tasks on this computer with the
Personal Cloud's, like Settings → Manage Personal Cloud → Replace this
computer's tasks. It downloads the cloud's tasks and prints how many tasks here
will be removed (only here, or deleted in the cloud), how many in Recently
deleted will be removed, how many will be added and how many are in both
places. `--dry-run` stops there and changes nothing; without `--yes` it also
stops, with exit code `5`. Pass the removed count you read as
`--expect-removed N` (tasks plus Recently deleted): if the counts changed since,
nothing is replaced and it exits with `counts_changed` (code `4`). With `--yes`
it downloads again, saves a restore point marked "Before replacing tasks" that
is kept until you delete it, then replaces the tasks. Nothing is uploaded and
other computers don't change. To get the earlier tasks back, disconnect
Personal Cloud in the app, restore that point, then pair again and choose
"Combine both". It is refused, with exit code `6`, until the first sync has
finished, and while a conflict is open or changes wait to be sent to Personal
Cloud, Todoist or Microsoft To Do (`first_sync_not_finished`,
`conflicts_open`, `changes_waiting`, `provider_changes_waiting`), and when the
download has no task at all (`cloud_empty`).

When only the CLI is used, task edits are local immediately. Queued Todoist
completions, reopens, title edits, and date updates reach Todoist on explicit
`sync run --direction push --scope pending --yes` (or the full `both/all` sync).
Queued Microsoft To Do edits are sent by the desktop app's connected sync.
With Personal Cloud connected, queued cloud edits reach the cloud on explicit
`personal-cloud sync --yes`; that command also runs eligible Todoist sync and
provider-bridge work. Without those commands, the CLI does not sync in the
background. When Desktop is running, its normal connected-sync flow remains
unchanged.

If a sync step fails, the CLI writes one JSON error envelope; its additive
`data` object retains provider, cloud, and bridge results completed before the
failure. A concurrent sync is reported as `sync_busy` with exit code `7`.

## Linux installation

The public Linux distribution is the single strict `openza-tasks` Snap. It
contains the desktop app and CLI over the same refresh-stable Production data
directory. Install it from the [Snap Store](https://snapcraft.io/openza-tasks) or
a [GitHub release](https://github.com/openza/tasks/releases). A Snap installed directly from GitHub uses
the namespaced `openza-tasks.openza` command and requires `--dangerous` only
because it has no Snap Store assertion; strict confinement remains enabled.
The normal `openza` alias is subject to Snap Store approval.

Follow the [Linux download, checksum, and installation steps](../README.md#download)
for the exact commands. Those user installation steps are separate from the
maintainer build command below.

Maintainers can build the ignored local Snap with:

```bash
snapcraft pack --output artifacts/snap/
```

Registration, installation, alias creation, upload, and channel promotion are
separate maintainer actions and are never performed by a source run.

Read-only commands (`status`, `search`, task/reference `list`, and `task show`)
open an existing database in SQLite read-only mode and do not run schema
migrations. They accept the current schema and the immediately preceding
schema when it contains the fields those commands require, so installing a new
CLI does not force a desktop migration merely to keep reading existing data.
`sync status`, `sync run` without `--yes`, and `personal-cloud sync` without
`--yes` use the read-only path; sync commands check only local counts/connection
state before returning confirmation and do not access credentials or construct
a provider.
All commands take a shared coordination lease stored outside the
data directory, so a read cannot overlap a coordinated database replacement and a
read-only data directory remains usable. Linux always uses the same hardened
`/tmp/openza-runtime-<uid>` coordination root for an OS user, independent of
`XDG_RUNTIME_DIR`, `TMPDIR`, or sandbox visibility, so the GUI and an agent CLI
cannot select different locks. Mutating commands retain the normal writable
store. Snap launchers use separate private extraction caches below
`$SNAP_USER_COMMON` for the single-file desktop and CLI bundles.
