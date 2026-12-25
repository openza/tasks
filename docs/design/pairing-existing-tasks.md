# Design: pairing a computer that already has tasks

Status: agreed for [issue 251](https://github.com/openza/tasks/issues/251). The owner answered all five [questions](#questions-for-the-owner) on 25 December 2026, each as recommended. Step 2 is the first one built.

## The problem

Pairing compares nothing today. After pairing, `StagePersonalCloudWorkspaceSeedAsync` queues every local Space, project and task whose ID the cloud does not have.

- **Data built separately** (different IDs): every shared task is added a second time, on every computer.
- **A copied database** (same IDs): this mostly works, and the cloud's version wins. Tasks deleted on the first computer before the cloud was filled come back as open tasks.
- **Todoist tasks:** the Worker refuses a second task with the same Todoist source (`source_identity_conflict`). Tasks imported on the first computer are still offered under Connected on the second one. If the person adds one there, it becomes a conflict.
- **A removed computer** keeps the Todoist and Microsoft To Do sources of tasks that still exist. The owner can [release a revoked computer](https://github.com/openza/personal-cloud/blob/main/docs/provider-bridge.md#releasing-a-revoked-computer), which frees its open requests, routes, scopes and items that nobody added. A source behind a live task stays with its old owner, so no other computer can refresh that task.

## Goals

- Nothing is uploaded from a computer with tasks until the user has chosen.
- No choice deletes the only copy of a task.
- The same Todoist or Microsoft To Do task is never added twice.
- Closing the app at any moment leaves either the old state or the new state, never a mix.

Not included: merging two edited versions of one task field by field, and syncing settings, reminders or time entries.

## What the user sees

Pairing with the code works as now. The app then downloads the cloud's tasks into a separate staging area and compares. The choice is skipped when there is nothing to decide:

- this computer has no tasks; or
- the cloud has no tasks (this computer fills it, as today); or
- every local task is already in the cloud under the same ID.

Otherwise the pairing window shows:

> **This computer already has tasks**
>
> This computer: 42 tasks, last changed 3 March.
> Personal Cloud: 118 tasks, last changed today.
> 35 tasks look the same in both places.
>
> ○ **Use my Personal Cloud tasks**
> The tasks on this computer are replaced. A copy is saved on this computer first. Nothing changes on your other computers.
>
> ○ **Combine both**
> The 7 tasks that are only on this computer are added to your Personal Cloud and your other computers.
>
> [Cancel] [Continue]

The numbers are examples. Counts cover open and completed tasks, but not deleted ones.

**Suggested choice.** An older computer alone is not a reason to suggest replacing its tasks: a task written here yesterday is easy to lose when the cloud changed today. The app preselects "Use my Personal Cloud tasks" only in one of these cases:

- **a clear gap:** the last change here is at least 30 days older than the last change in the cloud; or
- **nothing recent exists only here:** no task that is only on this computer was added or changed in the last 30 days.

Nothing is preselected if the user edited anything here after pairing, or if a date is unknown. Continue is then off until the user chooses. The dates are shown either way, and so is the number of recent tasks that are only here. "Last changed" must come from edits by the user and not from a provider refresh; otherwise an old computer looks recent.

**Edits before the choice.** The app stays usable while the choice is open. The first upload is not prepared yet, so an edit is saved only in the local tasks, as on a computer without Personal Cloud. No upload is queued for it. The app also notes the task and the changed fields in a small list, because what happens next depends on the choice:

- **Use my Personal Cloud tasks:** the edits are replaced with the other local tasks. They are in the saved copy, which is made after Continue. The window first says how many edits were made since pairing.
- **Combine both, task only here:** the task is uploaded as it is now.
- **Combine both, task in both places:** the cloud version is taken first, then the noted edits are applied to it as ordinary edits. Without this step the cloud version would silently undo them. If the cloud changed the same field after the download, the usual conflict appears.

**Cancel** is possible until Continue. It deletes the staged download and the list of noted edits, revokes this computer's own access and forgets the connection. Tasks stay exactly as they are now, *including* edits made after pairing, and nothing has to be taken back from the cloud because nothing was sent. If the cloud can't be reached, the computer stays in the waiting state, still uploads nothing, and offers Cancel again. Pairing again needs a new code. After Continue there is no Cancel; the saved copy is the way back.

**Later.** The same replacement is available as **Settings → Manage Personal Cloud → Replace this computer's tasks**, and in the CLI. The CLI command needs `--yes`, prints the same counts first, and supports a dry run.

## What each choice does

| | Use my Personal Cloud tasks | Combine both |
| --- | --- | --- |
| Tasks in both places | Cloud version | Cloud version, linked to the local task |
| Tasks only on this computer | Removed here, kept in the saved copy | Added to the cloud |
| Tasks only in the cloud | Added here | Added here |
| Spaces and projects only here | Removed here, kept in the saved copy | Added only when a remaining local task needs them, or when the user made them and they are not empty provider mirrors |
| Reminders, time entries and GitHub links | Kept on tasks that remain, matched by ID or source | Kept |
| App connections, rules, theme and views | Unchanged | Unchanged |
| Uploads caused by the choice | None | Only the unmatched local items |

"Use my Personal Cloud tasks" does not sign out of Todoist or finish anything there.

## Matching

Tasks are matched in this order. The first match wins, and a cloud task can match only one local task.

1. **Same Openza ID.** The copied database case.
2. **Same provider source.** Compare `integrationKind` and `externalIdHash`. The hash is SHA-256 of `"{integrationId}:{externalId}"`, so the desktop can calculate it for its own tasks and never sends a raw provider ID.
3. **No match.** The task counts as "only on this computer".

Tasks with only the same title are never matched automatically. "Call the bank" can be two real tasks. The window may say how many have the same title, project and date, so the user can judge ([question 2](#questions-for-the-owner)).

Spaces and projects match by ID, then by exact name. A project must also have the same matched Space and parent. If a name fits more than one, there is no match. Without the name step, combining would create a second "Home" project for its unmatched tasks.

For a provider match under "Combine both":

- The local task takes the cloud task's Openza ID. Everything that refers to the old ID changes in the same transaction ([list below](#changing-a-tasks-id)).
- The local raw provider ID is stored with the cloud task, so this computer can refresh it.
- If the cloud task is completed or deleted, that state wins. The local copy is not uploaded.
- The local intake item is marked as adopted, so Connected stops offering it. The same matching runs on every later Todoist or Microsoft To Do refresh.

### Changing a task's ID

An ID that is changed in only some places loses data without an error. The step therefore covers every reference, and stops without changes if one is left:

- **Subtasks:** the parent link of each local subtask. A subtask that has its own match gets its own new ID as well, so parents are changed before the links are checked. If the cloud has the subtask under another parent, the cloud's parent wins.
- **Adopted-task links:** the intake item in Connected that names the task as already added, and the provider link that a refresh uses to find it. Otherwise Connected offers the task again, or a refresh writes to an ID that no longer exists.
- **Queued Todoist and Microsoft To Do changes:** waiting completions, date changes and title changes. They keep their own identity and attempt count, so a change that may already have reached the app is not sent as a new one.
- **Failed Todoist and Microsoft To Do changes:** they stay listed under Sync with the right task, and can still be tried again or discarded.
- **Details that exist only here:** reminders, time entries, labels, GitHub links and other enhancements.
- **Noted edits** made since pairing.

A change that is being sent at that moment, or has an unknown outcome, blocks the ID change for that task. The app finishes or shows that change first. If both IDs already have rows here, for example labels, the rows are merged and never dropped because of a duplicate key.

**Old deletions.** With "Combine both", a local task whose ID the cloud has never seen could be new here or deleted elsewhere before the cloud was filled. The data cannot tell these apart. The window therefore gives the count, and "Use my Personal Cloud tasks" is the answer for an old copy.

**Skipped items** follow the user to every computer (answer 5, its own pull request). No cloud field is needed: the catalog record of the owning computer already carries `isSkipped`, and the web app already asks the owner to skip or restore an item. Another computer that sees the same item takes over a skip made elsewhere, and asks the owner for a skip or unskip made there. On first contact, skipped wins.

## Taking over Todoist from a removed computer

This also applies to Microsoft To Do.

Part of this exists. When the owner revokes a computer in the Web settings and releases it, the Worker cancels its open requests, removes its routes and scopes, and frees the items that nobody added. Another computer can then offer and add those items. A computer that disconnects itself is only revoked; the owner can release it later.

What is left is **sources with a live task**. The Worker keeps them with the old owner on purpose, so that nobody adds the same item twice. Takeover is needed only for those.

Proposed rule: **a computer can take over the source of a live task when the owning computer has been revoked.**

1. The new computer connects to Todoist with its own sign-in and refreshes.
2. For sources it can see there, and that the cloud lists as candidates, it sends one `source.takeover` per task (built as `source.takeover` in openza/personal-cloud#22).
3. For each hash, one atomic batch in the Worker checks that:
   - the caller is an active `provider_bridge` device;
   - the recorded owner is revoked (a task without a recorded owner needs [more](#tasks-without-a-recorded-owner));
   - the source has no delivery that is reserved, started or uncertain.
4. It then sets the task's `source_owner_device_id` to the caller. If the old device's catalog row for that source still exists, it is retired in the way that a release does it, and the caller publishes its own.
5. A source that fails a check keeps its owner. The others continue, and the app shows how many remain.

Sending only the sources it can see matters: a different Todoist account must not take over tasks it cannot refresh.

An active computer never loses its sources. There is no timeout, because a laptop in a drawer is not a removed computer. A lost computer is first revoked in the Web settings. A started delivery still needs the existing manual reconciliation, since only the owner can check what happened in Todoist.

### Tasks without a recorded owner

Older tasks can have no recorded owner. That does not mean that nobody refreshes them: an active computer may do so without the cloud knowing. Taking them over automatically would break the promise above. The Worker allows it only with one of these:

- **Proof that no other active computer handles that app.** Every other computer that is not revoked was paired without provider delivery, or has reported that this app is not connected there. A computer that has reported nothing counts as handling the app.
- **The owner's decision.** The Web settings show how many tasks have no recorded owner and which active computers could be refreshing them. The owner chooses one computer. The choice covers one app and only the tasks counted at that moment.

Without either, the tasks stay as they are and the app says how many wait for a decision.

### What does not move

The old device's connection, rules and waiting requests are not transferred, because a connection is bound to one device. A release cancels them. The new computer has its own connection, and the user adds the rules again.

An older Worker does not offer takeover. The capability is advertised in the health response, and without it the desktop keeps today's behaviour.

## The restore point

Before either choice changes anything, the app saves a checked restore point with the new reason `pre-pairing`. If that fails, for example because the disk is full, nothing is changed.

Two present limits must be fixed first, or the promise "a copy is saved" is not useful:

- **It cannot be restored.** Restore is refused while Personal Cloud is connected. After disconnecting it is still refused, because the copy has no cloud identity and the live database does (`identity_mismatch`). [Issue 253](https://github.com/openza/tasks/issues/253) covers the same check. The fix must allow a `pre-pairing` copy to be restored after disconnecting. It must keep the device sequence numbers, as `PreservePersonalCloudSequenceStateAsync` does now.
- **It can be cleaned up.** Safety restore points are pruned to a fixed number. A `pre-pairing` copy must be exempt until the user deletes it.

A restore point stays inside the app's own data, so it is not a durable backup. The window offers **Export backup file** for people who want one.

Restoring the copy changes only this computer. It does not take tasks back out of the cloud after "Combine both", and the window says so before the choice.

## Failure and interruption

The state is stored in the database next to the initial sync state, through a versioned migration. Sync, automatic sync and the CLI refuse to upload until it is `complete`.

| State | If the app closes or the network fails here |
| --- | --- |
| `downloading` | Local tasks are untouched. The download continues or starts again. The pairing code is not needed again. |
| `awaiting_choice` | Local tasks are untouched. The app still works locally, and Settings shows "Choose what to do with the tasks on this computer". The comparison is made again before it is applied. |
| `saving_copy` | An unfinished copy is discarded and made again. |
| `applying` | One SQLite transaction. After a crash the database is as it was before, and the user can continue. |
| `uploading` | Only for "Combine both". The normal outbox continues with stable mutation IDs, so a retry adds nothing twice. |
| `complete` | Normal sync. |

Other cases:

- **Local edits while waiting for the choice** are kept as described under [What the user sees](#what-the-user-sees). The comparison runs again when the user continues. If the counts changed, the window shows the new ones before going on.
- **The app closes during Cancel:** the connection is forgotten only after the cloud confirmed the revocation, so Cancel can be repeated.
- **The cloud changes meanwhile:** the staged download has a checkpoint. Changes after it arrive through the normal pull. A baseline that has expired is downloaded again.
- **Waiting provider changes** (a completion not yet sent to Todoist) stop "Use my Personal Cloud tasks". The app asks the user to sync that app first. It never drops them silently.
- **The device is revoked while waiting:** the app shows the usual reconnect state. Local tasks stay.
- **The daily Cloudflare budget runs out:** the state stays, and the app says when it can continue.
- **Conflicts:** the first sync is complete only when none are open. Until then the status gives the number and leads to them.

## Tests

All tests use made-up data, two temporary databases and a fake Worker. The Worker rules are also tested in openza/personal-cloud against local D1.

1. Separate databases with the same tasks from Todoist, then "Combine both": no duplicates, no conflicts, and the first computer's task count grows only by the unmatched tasks.
2. "Use my Personal Cloud tasks": no upload is queued, the result equals the cloud, and reminders on matching tasks remain.
3. The restore point opens, holds every earlier task, survives pruning, and restores after disconnecting.
4. A copied database: matched by ID, and no choice is shown when nothing differs. A task deleted before the cloud was filled is counted as "only on this computer".
5. A provider match against a completed and a deleted cloud task: neither comes back.
6. Two tasks with the same title and no source: both stay.
7. Equal Space and project names: matched once; an ambiguous name is not matched.
8. The app is stopped in each state of the table: it continues, and no upload happens before the choice.
9. Cancel without edits: the device is revoked and every task table is equal to before pairing. Cancel after an edit, a new task and a completion: all three stay, nothing was queued for upload. Cancel without a connection: still waiting, and it can be repeated.
10. Edits before the choice: replaced but present in the saved copy with "Use my Personal Cloud tasks"; applied on top of the cloud version with "Combine both"; a conflict if the cloud changed the same field.
11. Changing an ID: subtasks at two levels with and without their own match, an adopted intake item, and a waiting, a failed and an uncertain Todoist change. No table still contains the old ID, a refresh finds the task, and nothing is sent twice. The test lists the tables from the schema, so a new table with a task ID fails until it is covered.
12. Takeover: allowed from a revoked owner, before and after a release. Refused from an active owner, for a started delivery, and for a source the caller did not send. Without a recorded owner: refused while another active computer handles the app or has reported nothing, and allowed with proof or the owner's decision. Two computers trying at once: exactly one wins.
13. An older Worker without takeover: a clear message and no lost data.
14. 5,000 tasks on each side: the comparison stays within the daily budget and does not block the window.
15. Window tests: both choices, counts, keyboard use and accessible names. Preselection: only after a 30-day gap or when nothing recent is only here. Nothing is preselected when this computer is one day older, was edited after pairing, or has an unknown date.
16. CLI: refuses without `--yes`, and a dry run changes nothing.

## Pull requests, in order

Each one is small, useful alone and safe to release.

1. **Tasks: make the saved copy restorable.** The `pre-pairing` reason, exemption from pruning, and restore after disconnecting. Shares its check with issue 253. Since #269 a copy without a cloud identity already restores after disconnecting, so this step adds the reason, the exemption, and a copy saved before every pairing of a computer that has tasks (pairing stops if it can't be saved).
2. **Tasks: match by provider source.** Connected stops offering, and refuses to add, an item whose app and hashed item ID match a task that Personal Cloud brought here. The item is not marked as added, so this computer does not start refreshing a task that another computer keeps up to date; linking the raw provider ID to the cloud task comes with "Combine both" in step 8.
3. **Personal Cloud: takeover from a revoked device.** The Worker operation for sources with a live task, its capability flag and D1 tests. It builds on the existing release of a revoked computer. Tasks without a recorded owner stay refused in this step.
4. **Tasks: use the takeover** when Todoist or Microsoft To Do is connected. Each sync with a connected app reads the cloud's takeover candidates (`GET /v1/provider/takeover-candidates`, same rule as the operation), sends `source.takeover` only for those whose item this computer sees in its own app, and links a task to its Connected item once the cloud names this computer as the owner. The link stores only the app's item ID on the task and uploads nothing.
5. **Personal Cloud: tasks without a recorded owner.** The owner's decision in the Web settings, and the report of which apps a computer handles.
6. **Tasks: compare before uploading.** Staged download, state, counts and resume, without the choice window: until step 8, a computer with unmatched tasks behaves as today. Built: pairing a computer that has tasks records a `downloading` comparison (`personal_cloud_pairing_comparison`, migration 0026). The transaction that applies the first full download compares first, by ID and then by provider source, and stores the counts, both last-changed dates and the number of recent tasks only here. A restart before that compares with the next download. When the first sync cannot compare (an older Personal Cloud, or an upload already waiting) the comparison ends with unknown counts. The choice window, holding uploads in `awaiting_choice` and the noted edits come with step 8.
7. **Tasks: change a task's ID safely.** The full list of references with its tests, not used by the app yet. Built: `SqliteTaskStore.ChangeTaskIdsAsync` moves a set of local tasks to new IDs in one transaction, subtasks included, with every reference in `TaskIdChangeMovedColumns`. A task named in any Personal Cloud table (`TaskIdChangeBlockingColumns`) keeps its ID: it is not only on this computer, or a change for it is on its way. A test reads the task columns from the schema and fails until a new one is listed, and another checks that no column still holds the old ID. Noted edits join the list with step 8.
8. **Tasks: the choice window** with "Use my Personal Cloud tasks", edits before the choice and Cancel. "Combine both" does the ID and source matching of step 2 with step 7. Built: when the comparison of a paged first download needs a choice, the download stays staged, the comparison moves to `awaiting_choice` (migration 0027 adds its `transfer_id` and `personal_cloud_pairing_base`, a copy of every task here at pairing) and no intent is queued until the choice. The page in the setup window shows the counts and the two choices, with "Suggested" only under question 1's rule, plus Cancel and Export backup file. Before applying, a second `pre-pairing` copy is saved. "Use my Personal Cloud tasks" refuses while changes still wait for Todoist or Microsoft To Do, then removes the tasks and empty folders that are not in the cloud and applies the download. "Combine both" moves same-source tasks to the cloud's IDs (step 7), applies the download, and re-applies, as ordinary edits on the cloud's revision, the fields of tasks in both places that changed here after pairing (found by comparing with the copy at pairing). If the counts changed since they were shown, nothing is applied and the window shows the new ones. Cancel revokes this computer and forgets the staged download. An older Personal Cloud without paged downloads never holds and behaves as before.
9. **Tasks: full "Combine both".** Matching of Space and project names. Built: before the task matching, a Space here, or a project made in Openza here, that the cloud has no record of takes the ID of the cloud Space or project with the exact same name; a project must also be in the same matched Space and under the same matched parent, so children match after their parents. A name that fits more than one, here or in the cloud, is not matched; deleted cloud records and the default Space are never matched by name; projects mirrored from Todoist or Microsoft To Do are not uploaded and are not matched. Every column with a Space or project ID moves in the same transaction (`SpaceIdColumns`, `ProjectIdColumns`, checked against the schema by a test), and the cloud's values replace the local ones when the download is applied. Only unmatched Spaces and projects are uploaded.
10. **Tasks: replace later** from Settings and the CLI. Built: **Settings → Manage Personal Cloud → Replace this computer's tasks** and `openza personal-cloud replace-tasks` download the cloud's tasks into staging (`StageWorkspaceBaselineAsync`; a Personal Cloud without paged downloads must be updated first), compare them and show how many tasks only here will be removed, how many will be added and how many are in both places. Replacing downloads again, saves a `pre-replace` restore point (kept like `pre-pairing`) with no sync running, and in one transaction removes the tasks the cloud never had (Recently deleted included, counted separately) and applies the download, which keeps the local-only rows of every task the cloud knows; if the counts changed, it shows the new ones instead. An empty download is refused. It is refused, as the owner decided, until the first sync has finished and while a conflict is open, a change waits to be uploaded or deferred, a completion is held for a cloud update, a Todoist or Microsoft To Do observation waits, or a change waits for Todoist or Microsoft To Do (named in the message), so no change is dropped and nothing is sent twice. The CLI needs `--yes`, prints the counts first, has `--dry-run`, and `--expect-removed N` ties `--yes` to the counts that were read.
11. **Tasks: first sync completes only without open conflicts**, with the docs and behavior contracts updated. Built: when every change is uploaded and nothing is deferred but a task conflict is still open, the first sync stays blocked with `task_conflicts_open` instead of completing; the next sync after the last conflict is settled completes it. `docs/personal-cloud-initial-sync.md` describes it.

Steps 3 and 5 change the Worker, and step 6 changes the local database schema. All three need the owner's approval before release, and the Worker must be updated before step 4 has any effect. `docs/move-to-a-new-computer.md` and the text in the pairing window change with step 8.

## Questions for the owner

Answered on 25 December 2026:

1. Preselect "Use my Personal Cloud tasks" only after a clear 30-day gap, or when nothing recent exists only on this computer.
2. Tasks with only the same title are kept apart, and the window shows how many look alike.
3. A new computer takes over the sources of a live task as soon as the owning computer is revoked, without another confirmation.
4. The `pre-pairing` copy stays until the user deletes it.
5. Skipped Connected items follow the user to every computer, in a separate pull request right after this work.

The questions as they were asked:

1. **When should the app preselect "Use my Personal Cloud tasks"?**

   *Recommendation:* only after a clear gap of 30 days, or when nothing recent exists only on this computer. Preselect nothing otherwise, even if this computer is a little older.

   *Example:* you take an old laptop out of a drawer. Its last change was in spring and your cloud changed today. The likely wish is to have today's list. But if you wrote a packing list on the laptop yesterday and ticked off a task on the web today, the laptop is also "older", and replacing its tasks would remove the packing list.

2. **What should happen to tasks with the same title but no shared ID or Todoist link?**

   *Recommendation:* keep both, and show how many look alike.

   *Example:* "Buy milk" is on both computers. It may be one task typed twice or two errands. An extra task is easy to delete; one merged by mistake is hard to notice.

3. **May a new computer take over Todoist tasks as soon as the old one is revoked, without another confirmation?**

   *Recommendation:* yes. Revoking is already the owner's clear decision.

   This does not cover tasks without a recorded owner; those always need proof or a decision.

   *Example:* you sold the old laptop and revoked it. You connect Todoist on the new one, and your Todoist tasks refresh there. The alternative is a second question on the Web page for each app.

4. **How long should the saved copy stay?**

   *Recommendation:* until the user deletes it, with its size and date shown under Data and recovery.

   *Example:* two months after pairing you miss a packing list that was only on the old laptop's list. With automatic clean-up it could be gone.

5. **Should skipped Connected items follow the user to other computers?**

   *Recommendation:* yes, but as a separate issue after this one, because it needs a new cloud field.

   *Example:* you skipped 30 work items from Todoist on the desktop. On the laptop, all 30 are waiting again.
