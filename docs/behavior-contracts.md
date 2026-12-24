# Task behavior contracts

These contracts state the intended product meanings. Current behavior, exceptions and unresolved decisions are listed separately. Avalonia is the desktop interaction reference; the Web companion is online-first and shares semantics without identical screens or offline guarantees.

## Durable meanings

- Capture and complete tasks locally without connecting a provider or Personal Cloud. Spaces, projects, labels and planning are optional.
- Task-editor label edits that are equivalent under the editor's case-insensitive, order-independent comparison are a no-op: change detection and save requests use the same comparison. The editor never renames shared labels. Deliberate renaming belongs to a future dedicated label list screen, which is not implemented. See [label editing](label-rename.md).
- Project and workflow status are independent. Assigning a project never changes status; choosing a status never changes project. Inbox is the default capture status; None explicitly means no workflow status. Workflow and completion are separate. Workflow statuses stay fixed: none, inbox, next, waiting and someday.
- Spaces are user-owned visibility scopes. Provider identities and personal routing conventions do not define them.
- Completing preserves the task and its recurrence definition; reopening makes it open again. Neither action silently chooses another workflow status.
- Date means intended work; Deadline means the outcome's latest acceptable day/time. Scheduled work, recurrence and reminders need their own explicit meanings.
- Personal Cloud is optional reconciliation. Provider credentials stay on desktop; cloud task data is access-controlled, not end-to-end encrypted.
- Conflicting Personal Cloud task field edits stay on this desktop without holding unrelated uploads. Disjoint changes merge only when the confirmed base proves it safe (or both sides agree). For differing values, Settings → Personal Cloud → Sync conflicts lets the user keep this desktop's edited fields or use the cloud version; unedited cloud fields are preserved.
- Recovery preserves local work and pending intent. Package-local restore points are recovery aids; durable backup means OneDrive app-folder backup or explicit export. Restoring SQLite does not restore credentials or a cloud deployment.

## Current behavior and decided Inbox contract

| Area | Current behavior or limit |
| --- | --- |
| Inbox view | Includes only open tasks whose workflow status is inbox and which have no Openza project. Project absence and workflow status remain separate fields. A subtask brings its parent into this view or Completed only when the parent belongs there, except while searching. |
| No project view | Projects → No project counts and lists all open tasks without an Openza project in the selected Space, including subtasks. Desktop groups them by workflow status, including None. |
| Project status counts | Count open tasks and subtasks assigned to the project by workflow status. Counts are independent of task list search and filters. Desktop shows Inbox and Next on each project row, including zero; CLI JSON reports every workflow status. |
| Inbox badge | Follows workflow status. A project-assigned Inbox-status task is intentionally unprocessed within that project, and its Inbox badge is correct even outside the Inbox view. Project assignment and status selection do not change each other. |
| Capture | A title is required and trimmed; ordinary local capture defaults to inbox and can omit a project. Hosts still have direct store call sites. |
| Automatic sync | Off on new desktop profiles. Existing settings retain their saved choice or, if no choice was stored, the previous effective default of On. CLI sync runs only on explicit command. |
| Delete and undo | Deleting a task moves it and its subtasks to Recently deleted without a confirmation, and Desktop offers Undo in the status message. Provider-linked tasks cannot be deleted. Tasks in Recently deleted stay out of lists, counts and label-scope checks. |
| Recently deleted | Tasks stay restorable for 30 days. After that they leave the list, and the next start removes their rows; a task with an unsent cloud change or an unresolved sync conflict is kept until that is settled, whether the removal comes from the next start, this device or the cloud. A row that cannot be removed never stops the database opening or blocks the other rows: Desktop shows a message, the CLI writes a warning to stderr, and the next start tries again. Delete permanently and Empty remove only the tasks shown and cannot be undone. Delete permanently and `task delete --permanent` refuse such a task, including one whose own deletion has not synced; Empty skips it and reports how many it kept. When the cloud removed the task permanently or rejected its restore, choosing the cloud version of the conflict finishes the deletion here. Removing a row clears its provider links and pending provider writes. |
| Restore placement | Restoring brings back the tasks deleted together. A subtask follows a parent deleted with it, otherwise its original project (including an archived project) in that project's current Space, otherwise a live parent, otherwise its previous Space. If that Space is archived, the default Space or another active Space is used. If the project is gone, the task has no project and its workflow status becomes Inbox. A parent that is gone or in another Space is detached. Live subtasks move with the restored parent, and labels outside the final Space are removed. |
| Provider adoption | New top-level Todoist and Microsoft To Do tasks, including dated repeating tasks, wait in Connected until the user adds them. Adding creates a linked local wrapper. Checklist steps and subtasks still follow an already-added parent under the existing rules. Provider identity, snapshots, description and source context remain provider-owned. Todoist and Microsoft To Do titles refresh from the provider unless a write is pending or failed; then the Openza title is kept until acknowledgement or discard. |
| Reminder | One editable absolute instant per task, stored only on this device. Microsoft To Do imports it once without replacing an existing local value. No notification delivery or Personal Cloud sync. Cloud hydration preserves the local value, including a cleared reminder. |
| Subtask inspector | Shows children oldest-created first, then by ID, without grouping by completion or sorting by priority/date. Completing or reopening does not reorder the checklist; newly added children go at the bottom. Parent-row progress is completed/total. |
| Local enhancements | Notes, labels, local priority, project and workflow generally survive provider refresh. Refresh has explicit date/hierarchy exceptions below. |
| Provider writes | Todoist and Microsoft To Do support completion/reopen and title edits. Title updates send only `content` (Todoist) or `title` (Microsoft Graph); whitespace-only edits are no-ops. For non-recurring linked tasks, setting, changing or clearing **Date** updates the Todoist due date; **Deadline** does the same for Microsoft To Do. A change to another day writes a date only, and leaving the day unchanged preserves any exact time. The separate Openza planning **Date** is not written to Microsoft To Do. Dates and repeat rules on recurring Microsoft To Do tasks stay read-only. Pending and failed title and due date writes protect the local edit through provider pulls. Descriptions, notes, labels and Personal Cloud renames of provider-linked tasks are not provider-writeable. |
| Recurrence | Metadata is stored; local completion does not create another occurrence. A provider can advance and reopen the same wrapper. No universal recurrence engine or reminder service is established. |
| Windows continuity | Active. WinUI stays frozen as the continuity baseline; Avalonia MSIX replaces it under [Windows continuity](windows-transition.md). Installing and submitting a Store release need explicit maintainer approval. Retain the Dev gate. Shared code remains cross-platform. |

## Changing list

- The heading, rows, row actions and empty message always belong to the same list. The sidebar highlight moves as soon as a list, project or space is chosen; the previous list stays on screen until the new one has been read, and a thin progress line shows if that takes more than about half a second.
- An empty message never shows before the list has been read. If a list cannot be read, the previous list stays, the highlight moves back and the error is shown.
- Picks made while something is still loading are not queued: the last space, list and project asked for is what opens, and choosing the same one again does nothing. A project outside the wanted space opens as All tasks. Connected tasks always belong to the space shown.

## Multi-select and bulk actions

- Ctrl-click, Shift-click, the row checkbox, Shift+Up/Down and Ctrl+A select several tasks. Escape clears the selection. With two or more selected, the details pane is hidden and the bulk action bar shows; when the selection drops back to one, by clicking or because a refresh removed the others, the details show that task.
- A bulk action applies to each task separately, so one failure never discards the others. The result counts every selected task. Cancellation and unexpected errors are reported per task, and Undo is still offered for what was saved.
- Bulk Labels shows whether each label is on all, some or none of the selected tasks. Ticking a label adds it to every selected task and unticking removes only that label; a label left alone stays as it is on each task. Each task's labels are read when they are written, and a task whose labels would not change is not written.
- Deleting several tasks asks first, then moves each one with its subtasks to Recently deleted. One Undo restores the whole batch. Recently deleted offers no bulk actions, and a selected task that is already there is reported by name.
- Undo for one deleted task and Undo for a batch replace each other; only the one for the latest status message is offered.
- Deleting or moving to another space includes subtasks. A selected subtask of a selected task is not acted on twice; it reports its ancestor's result.
- Running the same action again while it is running does nothing.
- Undo restores the fields that batch changed, including exact date times. A task changed since the batch is not undone and is reported; entries that were not undone are kept. Undo never creates a label: a task whose earlier label was deleted or limited to another space is not undone and is reported.
- The result names the action, for example "2 tasks deleted", "Labels changed on 2 tasks" or "Change undone on 2 tasks". Tasks skipped or already set are mentioned only when there are any.
- A status message that offers Undo stays for 10 seconds, and does not time out while the pointer or keyboard focus is on it. Other messages stay for 4 seconds. An expired message does not return.
- Bulk Undo is offered, here and in Global Search, only while the status line shows that batch's result. Once that message is dismissed or replaced the Undo is discarded. A batch that changes nothing offers no Undo. A result with failures stays until dismissed or replaced.

## Implementation and preservation rules

The [scheduling contract](scheduling-and-recurrence.md) details current day/instant, scheduled-start, recurrence and completion behavior.

[Application operations](../src/Openza.Tasks.Application/Tasks/TaskApplicationService.cs) and [requests](../src/Openza.Tasks.Application/Tasks/TaskRequests.cs) implement local capture and selective edits. [List-row state](../src/Openza.Tasks.Desktop/ViewModels/TaskListItemViewModel.cs) derives badges from workflow status; [SQLite queries](../src/Openza.Tasks.Core/Data/SqliteTaskStore.cs) implement Inbox membership. [Models](../src/Openza.Tasks.Core/Models/TaskStatus.cs) distinguish workflow from open/completed/cancelled completion state.

Provider refresh in SqliteTaskStore.RefreshAdoptedTaskFromSourceAsync may update local planning when enabled and no Date write is pending or failed. Recurring source deadlines and Microsoft To Do due dates can refresh local deadlines, except when a Microsoft To Do due date write is pending or failed. Adopted children can inherit parent space/project/workflow under existing conditions. Preserve these conditions during refactoring rather than replacing a whole task with provider data.

[Provider write-back planning](../src/Openza.Tasks.Core/Sync/ProviderWriteBackPlanner.cs) and the store retain atomic local completion plus pending provider intent. Pending local/cloud/provider completion intent protects against conflicting refresh. A local acknowledgement is not proof of external delivery.

[Cloud sync](../src/Openza.Tasks.Core/PersonalCloud/PersonalCloudSyncClient.cs) and the [protocol](personal-cloud-protocol.md) retain semantic mutations, durable outbox, idempotency, base versions, tombstones and checkpoints. Stale versions can conflict; do not silently overwrite accepted data. Pulled state and checkpoint persist atomically. Initial upload completion accounts for frozen seed, catch-up and deferred changes.

Use the [initial-sync notes](personal-cloud-initial-sync.md) for recovery mechanics and the [Windows continuity requirements](windows-transition.md) for package/vault acceptance. Test offline restart, delayed acknowledgement, duplicate/stale replay, crash recovery, tombstones, restore with pending intent and missing/revoked pairing in isolated stores. Tests and source compilation do not establish live-provider or packaged acceptance.
