# Design: pairing a computer that already has tasks

Status: proposal for [issue 251](https://github.com/openza/tasks/issues/251). Nothing here is built. The owner's answers to the [open questions](#questions-for-the-owner) come first.

## The problem

Pairing compares nothing today. After pairing, `StagePersonalCloudWorkspaceSeedAsync` queues every local Space, project and task whose ID the cloud does not have.

- **Data built separately** (different IDs): every shared task is added a second time, on every computer.
- **A copied database** (same IDs): this mostly works, and the cloud's version wins. Tasks deleted on the first computer before the cloud was filled come back as open tasks.
- **Todoist tasks:** the Worker refuses a second task with the same Todoist source (`source_identity_conflict`). Tasks imported on the first computer are still offered under Connected on the second one. If the person adds one there, it becomes a conflict.
- **A removed computer** still owns its Todoist and Microsoft To Do sources, because revoking only sets `revoked_at`. No other computer can publish them.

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

**Suggested choice.** The app preselects "Use my Personal Cloud tasks" only when this computer's last change is older than the cloud's. Otherwise nothing is preselected and Continue is off until the user chooses. The dates are shown either way. "Last changed" must come from edits by the user and not from a provider refresh; otherwise an old computer looks recent.

**Cancel** removes the pairing: the computer revokes its own access and forgets the connection. Local tasks stay as they were. Pairing again needs a new code.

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

- The local task takes the cloud task's Openza ID. Its reminders, time entries and GitHub links move with it, in the same transaction.
- The local raw provider ID is stored with the cloud task, so this computer can refresh it.
- If the cloud task is completed or deleted, that state wins. The local copy is not uploaded.
- The local intake item is marked as adopted, so Connected stops offering it. The same matching runs on every later Todoist or Microsoft To Do refresh.

**Old deletions.** With "Combine both", a local task whose ID the cloud has never seen could be new here or deleted elsewhere before the cloud was filled. The data cannot tell these apart. The window therefore gives the count, and "Use my Personal Cloud tasks" is the answer for an old copy.

**Skipped items** are a local decision today. Syncing them needs a cloud field, so that is a later step.

## Taking over Todoist from a removed computer

This also applies to Microsoft To Do. Today the Worker allows a source only when no other computer owns it, whether or not that computer still exists.

Proposed rule: **a computer can take over a source when the owning computer has been revoked.**

1. The new computer connects to Todoist with its own sign-in and refreshes.
2. For sources it can see there, it sends their hashes in small pages to a new `provider.source.takeover` operation.
3. For each hash, one atomic batch in the Worker checks that:
   - the caller is an active `provider_bridge` device;
   - the present owner is revoked, or an older task has no recorded owner;
   - the source has no delivery that is reserved, started or uncertain.
4. It then sets the task's `source_owner_device_id` to the caller. It removes the old device's catalog row for that source, and the caller publishes its own.
5. A source that fails a check keeps its owner. The others continue, and the app shows how many remain.

Sending only the sources it can see matters: a different Todoist account must not take over tasks it cannot refresh.

An active computer never loses its sources. There is no timeout, because a laptop in a drawer is not a removed computer. A lost computer is first revoked in the Web settings. A started delivery still needs the existing manual reconciliation, since only the owner can check what happened in Todoist.

The old device's connection records, intake list, rules and waiting requests cannot be transferred, because a connection is bound to one device. The Worker should retire them when a device is revoked. This is [openza/personal-cloud issue 14](https://github.com/openza/personal-cloud/issues/14). This design depends on it for a clean intake list, but not for the takeover itself.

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

- **Local edits while waiting for the choice** are included, because the comparison runs again when the user continues. If the counts changed, the window shows the new ones before going on.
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
9. Cancel: the device is revoked and local data is byte-for-byte equal in every task table.
10. Takeover: allowed from a revoked owner. Refused from an active owner, for a started delivery, and for a source the caller did not send. Two computers trying at once: exactly one wins.
11. An older Worker without takeover: a clear message and no lost data.
12. 5,000 tasks on each side: the comparison stays within the daily budget and does not block the window.
13. Window tests: both choices, counts, keyboard use, accessible names, nothing preselected when this computer is newer.
14. CLI: refuses without `--yes`, and a dry run changes nothing.

## Pull requests, in order

Each one is small, useful alone and safe to release.

1. **Tasks: make the saved copy restorable.** The `pre-pairing` reason, exemption from pruning, and restore after disconnecting. Shares its check with issue 253.
2. **Tasks: match by provider source.** Link intake items to cloud tasks by hash after a pull and a refresh. This already stops Connected from offering tasks that are in the cloud.
3. **Personal Cloud: takeover from a revoked device.** The Worker operation, its capability flag and D1 tests. Together with, or after, personal-cloud issue 14.
4. **Tasks: use the takeover** when Todoist or Microsoft To Do is connected.
5. **Tasks: compare before uploading.** Staged download, state, counts and resume, without the choice window: until step 6, a computer with unmatched tasks behaves as today.
6. **Tasks: "Use my Personal Cloud tasks"** and the choice window, with "Combine both" doing the ID and source matching of step 2.
7. **Tasks: full "Combine both".** Space and project names, and moving reminders, time entries and links to the matched task.
8. **Tasks: replace later** from Settings and the CLI.
9. **Tasks: first sync completes only without open conflicts**, with the docs and behavior contracts updated.

Steps 3 and 5 change the Worker and the database schema. Both need the owner's approval before release, and the Worker must be updated before step 4 has any effect. `docs/move-to-a-new-computer.md` and the text in the pairing window change with step 6.

## Questions for the owner

1. **Should the app preselect "Use my Personal Cloud tasks" when this computer is older?**

   *Recommendation:* yes, and preselect nothing otherwise.

   *Example:* you take an old laptop out of a drawer. Its last change was in spring and your cloud changed today. The likely wish is to have today's list. If you used both computers this week, only you can know.

2. **What should happen to tasks with the same title but no shared ID or Todoist link?**

   *Recommendation:* keep both, and show how many look alike.

   *Example:* "Buy milk" is on both computers. It may be one task typed twice or two errands. An extra task is easy to delete; one merged by mistake is hard to notice.

3. **May a new computer take over Todoist tasks as soon as the old one is revoked, without another confirmation?**

   *Recommendation:* yes. Revoking is already the owner's clear decision.

   *Example:* you sold the old laptop and revoked it. You connect Todoist on the new one, and your Todoist tasks refresh there. The alternative is a second question on the Web page for each app.

4. **How long should the saved copy stay?**

   *Recommendation:* until the user deletes it, with its size and date shown under Data and recovery.

   *Example:* two months after pairing you miss a packing list that was only on the old laptop's list. With automatic clean-up it could be gone.

5. **Should skipped Connected items follow the user to other computers?**

   *Recommendation:* yes, but as a separate issue after this one, because it needs a new cloud field.

   *Example:* you skipped 30 work items from Todoist on the desktop. On the laptop, all 30 are waiting again.
