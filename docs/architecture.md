# Openza Tasks Architecture

## Direction and contract authority

Openza Tasks is a local-first task app with an optional cloud controlled by the user. Avalonia is the cross-platform desktop host using its built-in Fluent theme and controls. Linux Snap and Windows (the Avalonia MSIX replacing the WinUI Store app) are both active development and delivery targets. Shared Core, Application and Desktop code remains Windows-compatible, avoids Linux-only assumptions and delegates OS specifics to platform services. WinUI is frozen at its final Microsoft Store release with no further releases or maintenance. Existing Store users remain on that release until the Avalonia replacement passes the [Windows acceptance gates](windows-transition.md); installing and submitting a Store release need the maintainer's explicit approval. macOS is deferred.

Lightweight [behavior contracts](behavior-contracts.md) are the product source of truth. Avalonia is the practical reference for ordinary desktop interactions. Existing protocol documents retain their detailed wire contracts; historical staged checkpoints are not a complete description of today's UI. Resolve discrepancies explicitly rather than copying behavior between hosts blindly.

| Layer | Responsibility |
| --- | --- |
| Desktop | Complete local task experience, provider connections, offline operation and OS integration |
| Optional Personal Cloud | Sync, secure remote access and selected future background capabilities in the user's Cloudflare account |
| Web companion | Online-first capture, viewing and useful task changes away from desktop; shared semantics without identical screens or assumed desktop offline guarantees |

Keep .NET 10 Core and Application UI-independent. Preserve semantic operations, durable outbox, idempotency, field ownership, tombstones and checkpoints. Keep Cloudflare provisioning/infrastructure separate from task logic where practical, without a generic multi-cloud framework. Future reminders, automation and server visibility need separate designs; task data is currently access-controlled, not end-to-end encrypted, and provider tokens stay on desktop.

After a successful Personal Cloud pull and server checkpoint acknowledgement, Tasks retires local outbox rows with a stored mutation acknowledgement and a known server sequence covered by that checkpoint. The sequence comes from the receipt or a matching applied echo for older receipts. Pending writes, unresolved conflicts and deferred changes are not retired. A create still needs a durable replica or tombstone, and indirect workspace versions must be covered by confirmed records. Completion/reopen evidence stays until superseded or the task is deleted; an initial-seed completion and a provider result remain available for the command they still describe. Sealed initial syncs keep counts of retired seed mutations so progress totals do not drop.

The applied-change journal keeps one full change page (50 changes) behind the acknowledged replica checkpoint, plus sequence evidence still referenced by retained outbox rows. Older replay requests fail closed; routine pulls and same-instance re-pairing already use the durable instance checkpoint, and expired server history still uses the existing bootstrap path. An unchanged linked provider source still sends a freshness heartbeat at most once every six hours; acknowledgement without a pulled echo does not discard the snapshot used to deduplicate observations.

After an upgraded database first retires history, the desktop can reclaim the free pages on its next startup, after the workspace loads and outside cloud sync. It creates a local restore point before running SQLite `VACUUM`, respects the automatic restore-point setting, and retries at a later startup if backup or compaction cannot finish. The database records completion so this does not recur.

Openza Tasks is designed around three capabilities:

- local-first task management
- connected task apps such as Todoist and Microsoft To Do
- future sync routes that can run inside Openza or headlessly

The user-facing SQLite read subset is documented in [Data access for external tools](data-access.md). The rest of the schema is internal to the app. It is not a public plugin contract yet, but it should stay clean enough to support the planner and sync-engine roadmap.

## Application Hosts

Openza Tasks has two application hosts over the same cross-platform Core:

- `Openza.Tasks` retains the frozen final WinUI 3 Store host and continuity reference. Keep the project without further maintenance or releases.
- `Openza.Tasks.Desktop` is the cross-platform Avalonia app, with active delivery to Linux Snap and Windows MSIX. It owns desktop presentation and platform integrations without introducing Avalonia dependencies into Core or Application.
- `Openza.Tasks.Application` owns shared application operations and runtime coordination over Core. Hosts still have direct store call sites; this is not a claim that presentation orchestration is already fully separated.

The hosts do not share UI code. Data models, SQLite storage, provider synchronization, import/export, and backup behavior belong in `Openza.Tasks.Core` when they are platform-neutral. Credentials, notifications, launch behavior, packaging, and other OS integrations remain host-specific.

[TaskListProjection](../src/Openza.Tasks.Core/Data/TaskListProjection.cs) owns SQL-free list membership, ordering, hierarchy and snapshot counts. [SqliteTaskReadQueries](../src/Openza.Tasks.Core/Data/SqliteTaskReadQueries.cs) owns task/label hydration and direct SQL counts on the caller's existing connection; [SqliteReadValues](../src/Openza.Tasks.Core/Data/SqliteReadValues.cs) keeps common null/date/epoch and schema-read conventions. [TaskSearchProjection](../src/Openza.Tasks.Core/Data/TaskSearchProjection.cs) owns SQL-free search matching, ranking and snippets. `SqliteTaskStore` retains connection lifetime, the injected query-day capture and all write/transaction/outbox/checkpoint boundaries. Readers neither open a replacement connection nor commit a caller's transaction.

Application [ConnectedSyncApplicationService](../src/Openza.Tasks.Application/Sync/ConnectedSyncApplicationService.cs) owns the connected-provider pass followed by Personal Cloud reconciliation, optional provider bridge and final reconciliation. The first reconciliation sends one pass of the upload queue; the final one sends the rest and also runs when the bridge fails. It retains per-provider fault isolation and runtime leases. [DesktopSyncProviderResolver](../src/Openza.Tasks.Desktop/Services/DesktopSyncProviderResolver.cs) supplies host account/credential resolution and provider construction. The view model keeps the sync gate, save-before-sync, UI busy/navigation separation, presentation and refresh publication. The existing Application provider push service remains the CLI's narrower push-only operation. Desktop Personal Cloud setup remains a host metadata/browser/credential composition adapter; provisioning and protocol behavior stay in Core.

In Dev Windows builds, the Desktop session gate precedes the application operation and supplies guarded resolved credentials/cloud services. Cloud contract error-code metadata survives the extracted result so the host can preserve its existing unauthorized-identity recovery policy without treating transient vault unavailability as a persisted sync-off. This does not move Windows platform types into Application or change the cloud protocol.

Desktop [TaskDetailEditPlanner](../src/Openza.Tasks.Desktop/ViewModels/Editing/TaskDetailEditPlanner.cs) and [TaskSourceDateChoice](../src/Openza.Tasks.Desktop/ViewModels/Editing/TaskSourceDateChoice.cs) own draft comparison, selective requests/rebase and acknowledgement metadata. [TaskViewContext](../src/Openza.Tasks.Desktop/ViewModels/Navigation/TaskViewContext.cs) owns existing scope/settings keys and group defaults; [TaskSelectionState](../src/Openza.Tasks.Desktop/ViewModels/Navigation/TaskSelectionState.cs) remembers selection against the displayed context rather than an already-bound destination. Persisted key formats remain unchanged. The view model retains async navigation, save/version checks and editor capture/publication timing.

On Linux, `Openza.Tasks.Desktop` stores application data below the platform local-data directory, uses the freedesktop Secret Service through `secret-tool` for provider credentials, and creates daily SQLite restore points. The public Linux distribution is one strict `openza-tasks` Snap containing the Avalonia host and CLI. Inside the Snap, both hosts share `$SNAP_USER_COMMON/tasks`, which survives automatic refreshes, while credentials remain in the desktop Secret Portal. Snap packaging is validated independently from the Windows Store lane.

## Personal Cloud infrastructure boundary

Task semantics and account provisioning have separate responsibilities. Keep
Cloudflare management and provisioning calls out of Application task operations
and Core Models/Data/Sync.

| Responsibility | Owner and extension rule |
| --- | --- |
| Task operations and persistence | Application task requests and Core store/projections own task fields, transactions and semantic outbox intents. Add task behavior here and in the versioned protocol. |
| Replica and transport | Personal Cloud sync/protocol adapters own connection identity, health/capabilities, receipts and checkpoints. Connection metadata is a sync contract, not account provisioning. |
| Cloudflare infrastructure | Core `Cloudflare*` adapters own OAuth/control-plane HTTP, Worker/D1 resources, artifact deployment and migrations. Keep resource lifecycle out of task operations, queries and projections. |
| Host composition and setup UI | Desktop setup factories/services compose browser, credential, artifact and gateway dependencies. Personal Cloud setup/status/export callbacks belong to this lifecycle UI. |

New screens and features use these existing boundaries; account management does
not belong in a task mutation, and a task mutation does not acquire a separate
deployment path. The optional setup facade can coordinate infrastructure and sync
without a generic multi-cloud framework. The [compatibility matrix and upgrade
contract](cloud-upgrade-compatibility.md) distinguish runtime negotiation from
artifact provenance. The companion repository's `docs/architecture.md` records Web
module/state/API owners and its new-screen extension rule.

## Spaces

Spaces are Openza-owned scopes for separating a person's work contexts, such as Work and Personal. A space is not a provider account, not a workspace account, and not a Todoist/Microsoft list. It is the boundary for what the app shows.

V1 defaults task and project discovery to the selected space. The selected space scopes:

- smart lists and task counts
- projects
- task search and filters
- connected-app intake
- import/export surfaces

Global search is available as a temporary navigation overlay. It starts in Current Space and only searches across spaces when the user explicitly switches the scope to All Spaces. This keeps Openza safe for practical use cases such as screen sharing at work without accidentally showing personal tasks. User-specific routing, such as mapping Todoist labels to spaces, belongs in import/setup scripts or future configurable rules, not hardcoded app behavior.

For a clean new database, Openza creates one default space. If setup/import tooling creates spaces first, the app does not add an extra empty default space.

The fresh-start Store rule excludes automatic import of legacy Flutter-era stores. Guarded WinUI-to-Avalonia continuity stays behind its Dev gate and Production; installing and submitting a Store release need explicit maintainer approval. The frozen WinUI Store release remains installed for existing users until the replacement is accepted. Other legacy app stores are excluded from that transition.

## Task Model

Tasks separate completion from workflow:

- `completion_state`: whether the task is open, completed, or cancelled
- `workflow_status`: whether an open task is in Inbox, Next, Waiting For, Someday, or no workflow list

Projects are task lists/projects owned by Openza; local tasks can have no project. Project and workflow status are independent: assigning a project never changes status, and choosing status never changes project. Inbox is the default; None explicitly means no workflow status. The Inbox view requires an open Inbox-status task without a project. A project task can intentionally remain Inbox-status, unprocessed within that project, and its Inbox badge is correct. This is decided behavior, not a discrepancy to resolve. Provider project/list names are source context. Statuses remain fixed at `none`, `inbox`, `next`, `waiting`, `someday`.

Planner-ready fields are present even when the UI only exposes part of them:

- `planned_on` / `planned_at`
- `deadline_on` / `deadline_at`
- `scheduled_start` / `scheduled_end`
- `duration_minutes`
- `recurrence_rule`

## Dated Work Facets

Openza treats dates, deadlines, scheduled blocks, and repeating work as facets on the same task model. They are not separate task stores and they are not copied from any one external workflow implementation.

The [scheduling contract](scheduling-and-recurrence.md) separates intended meanings, current behavior and decisions before expansion. Stored metadata does not imply a recurrence engine or reminders.

- `planned_on` is the user-facing **Date**: the day the user intends to work on or see the task.
- `planned_at` is the optional exact time for that Date, when the user adds one.
- `deadline_on` is the user-facing **Deadline**: the last acceptable day for the outcome.
- `deadline_at` is the optional exact time for that Deadline, when the user adds one.
- `recurrence_rule` marks repeating/routine work.
- `scheduled_start` and `scheduled_end` are reserved for stronger time-block/calendar semantics.

Smart lists such as Today, Overdue, and Calendar show all dated work together. The everyday UI does not expose a schema-shaped picker for Date versus Deadline versus scheduled blocks; users should not need to know the database fields to trust the list.

- Today includes open work with a Date, Deadline or scheduled start on today's local day.
- Calendar includes open work with any Date, Deadline or scheduled start.
- Overdue includes open work with a Date or Deadline before today. A passed scheduled start or end never makes work Overdue.

Repeating work is an independent facet. Users can choose whether a smart list includes repeating tasks:

- Include repeating
- Exclude repeating
- Only repeating

This lets Todoist, Microsoft To Do, Notion, Obsidian, and local Openza tasks flow into one task model while still letting users separate hard commitments from routines when they need to. For example, a user who treats recurring Todoist dates as real calendar work can include them, while a user who separates hard landscape from routines can filter repeating tasks out.

## List Grouping

Grouping is a display preference, not a workflow rule. It does not change tasks, projects, labels, statuses, spaces, or provider links.

Users can group the current task list by:

- date
- project
- status
- priority
- label
- source
- repeating
- created date
- completed date

Sorting still applies inside each group. A task with multiple labels can appear in multiple label groups, because labels are flexible user-owned facets rather than a single hierarchy.

Default grouping stays light:

- Calendar and Overdue group by date.
- Tasks groups by project.
- Completed groups by completed date.
- Inbox, Next Actions, Today, Waiting For, and Someday start ungrouped.

The user can override grouping per smart list. These preferences live in app settings rather than the SQLite task schema.

## Wrapper Pattern

Connected tasks use a wrapper pattern:

- provider sync writes `provider_source_items`
- users add selected source items to Inbox
- adding creates a local Openza task wrapper linked back to the source item
- source items are shown only in their suggested/current space intake

Provider-owned source fields are refreshed into source snapshots and the wrapper's source context. Provider titles normally overwrite drifted wrapper titles on refresh or relink. A pending or failed Todoist title update protects the queued Openza title until Todoist acknowledges it; afterward, provider renames flow into the wrapper again. This does not permit overwriting every similarly named local field:

- source identity: `source_integration_id`, `source_connection_id`, `source_external_id`, `source_provider_task_id`
- provider task content: title (with Todoist write-back through a pending local intent), description (read-only), source project/list name, source priority, source Date/Deadline and completion state (subject to pending local intent)
- provider snapshot data in `provider_source_items.snapshot_json` and task `source_metadata`

Openza enhancements generally survive provider refresh, subject to the explicit date/hierarchy exceptions in the [behavior baseline](behavior-contracts.md):

- `workflow_status`
- local Openza `project_id`
- local Openza `priority`
- planner fields: `planned_on`, `planned_at`, `deadline_on`, `deadline_at`, `scheduled_start`, `scheduled_end`, `duration_minutes`
- local notes and local metadata
- local labels

This keeps Todoist and Microsoft To Do useful as sources while preserving Openza enhancements. Current write-back includes completion/reopen, bounded Todoist Date updates for non-recurring source tasks, and Todoist title updates sent as a content-only task patch; see `ProviderWriteBackPlanner` and the [behavior contracts](behavior-contracts.md). Microsoft To Do titles and provider descriptions remain read-only. Do not generalize this into arbitrary provider field editing.

## Sync Routes

The V3 schema already includes route-level sync tables:

- `provider_connections`
- `provider_source_items`
- `sync_routes`
- `sync_route_mappings`
- `sync_item_links`
- `sync_field_state`
- `sync_operations`
- `sync_runs`

The current Todoist and Microsoft To Do integrations do not yet populate the full route ledger. They use source snapshots, explicit add-to-Inbox, and the completion/reopen outbox. [Microsoft categories](microsoft-to-do-integration.md) become local labels once on adoption or the first refresh of an older adoption; Todoist labels remain source metadata. Future routes such as Todoist to Obsidian should use `sync_item_links`, `sync_field_state`, and `sync_operations` instead of adding provider-specific columns to `tasks`.
