# Scheduling, recurrence and completion

This contract separates intended meanings from current behavior. It does not add a planner, recurrence engine or reminder service. See the [task behavior contracts](behavior-contracts.md).

## Local reminder definition

Each task can store one nullable `ReminderAt` absolute instant independently of its
Date, Deadline and scheduled interval. Desktop edits use the device's local date
and time; CLI edits require an explicit UTC offset or `Z`. Microsoft To Do reminder
imports convert the provider's time zone to UTC once, preserving later local edits.
Reminder definitions stay on this device, survive cloud baseline replacement and
are included in task export/import and database backups. They sync through
Personal Cloud between computers, with a cloud that supports reminders (schema 33).
Snoozing or dismissing on one computer reaches the others at their next sync.

The desktop app shows one notification at the reminder time, with snooze, and a
Settings switch turns notifications off. Windows holds the schedule, so it shows
them while Openza is closed. Linux shows them only while Openza is running. There
is no repeated alerting, overdue alert or summary. A reminder that passed without a
notification appears as one line in the app until it is opened or dismissed.
A notified reminder is not listed again: `reminder_shown_at` records on each
computer the time that was notified there. Windows can confirm a notification it
showed while Openza was closed only while it is still in the notification list,
so one that was cleared from there is listed.
`reminder_handled_at` records the reminder time that was already dealt with; a time
that is already past when saved counts as handled. Finishing or deleting a task
cancels its reminder, taking that back arms it again if it is still ahead, and the
next round of a repeating task keeps the same time of day on its new date.

The editor rejects local times skipped by a daylight-saving clock change rather
than shifting them silently. Repeated fall-back times use the standard-time
occurrence. Reminder edits must be no later than November 16, 5138 at 09:46:40 UTC,
the upper bound of the existing instant storage convention.

## Intended meanings

| Concept | Durable meaning |
| --- | --- |
| Date | Intended day/time for doing or seeing a task. |
| Deadline | Latest acceptable day/time for the outcome; independent of Date. |
| Scheduled work | A work interval on the task, distinct from its intended Date and Deadline. |
| Duration | Duration metadata; storing it does not imply a session or completed work. |
| Recurrence | A repeating definition, separate from completing a task or occurrence. |
| Reminder | One optional device-local absolute instant, announced once by the desktop app. |

## Current behavior

- Today, Calendar and Overdue contain open tasks whatever their workflow status, so a Someday or None task with a date still shows there. They use Date, Deadline and scheduled **start**; scheduled end, overlap and duration alone do not determine membership. Today and Calendar include a task by its scheduled start, but Overdue uses only a past Date or Deadline: a passed scheduled start or end never makes a task Overdue, and passing it never moves or clears the scheduled time.
- There is one optional start/end pair per task, no multi-session editor, conflict detection, inferred duration or session-completion workflow. Overlapping blocks are shown side by side.
- Desktop Calendar Day and Week views support adding a time block from the timeline, dragging a task from the Today task list or Week all-day row onto the timeline (default 30 minutes, starting in the 15-minute slot under the pointer), dropping a task on another day's Week all-day row, moving a block across times or days, resizing its end in 15-minute increments, editing its start date, start time, and duration in the block menu or Task Details pane, and unscheduling it. Week view shows seven day columns starting on the system locale's first day of the week, with an all-day row for open dated tasks without a scheduled time. These edits set or clear the Openza-local start/end pair and duration, which never go to Todoist or Microsoft To Do. Giving a dated task time on a day other than its Date also moves its Date to that day, and dropping it on another day's all-day row moves only its Date, so a task is never dated one day and scheduled on another. An undated task stays undated. A Date change is an ordinary Date edit: it syncs like one, and a Date Openza can't edit (a recurring Microsoft To Do task) stays unchanged. These edits never change workflow status, Deadline or other blocks. An end requires a start and must be after it. An edit that omits start/end leaves them unchanged, so editing other fields never wipes a scheduled time. Startup never copies a scheduled start into an empty Date; that copy happens only once, when upgrading a store that predates Date.
- Date-only values are calendar days. Exact values retain their instant and use the computer's local day for desktop display and dated views.
- Date pickers show the stored day, or the instant's local day for exact-only records. Loading, refreshing and saving an unchanged displayed day do not create a date mutation. Unrelated edits preserve exact time. Explicit clear/replacement drops the corresponding instant, including from the save baseline so a later edit cannot restore it.
- A local explicit same-day edit of an already paired day/instant can preserve matching time. An explicitly submitted cloud Date/Deadline mutation replaces its exact time; the desktop editor suppresses it when the displayed day is unchanged. Web date-only edits also replace time. Schedule/recurrence metadata has no editable workflow on Web.
- Local completion retains dates, schedule and recurrence. For an Openza repeat it also creates the next round (below); other recurrence creates no next occurrence. Reopen clears completion time and retains planning. A provider may advance and reopen the same wrapper with its next source date. Pending local/cloud/provider intent protects against conflicting refresh.
- Recurrence other than an Openza repeat is opaque metadata. A non-null local value takes precedence over source recurrence; an empty/whitespace local value masks the source, while null falls back. Repeat filters test for non-whitespace and parse no rule grammar.
- Todoist Date and Microsoft To Do Deadline write-back are limited to non-recurring source tasks. Dates on recurring Microsoft To Do tasks stay read-only in Openza. New top-level dated repeating provider tasks wait in Connected; when explicitly added, an open dated repeating task starts with no workflow status (None), because it is tied to its day rather than undecided: its date shows it in Calendar, in Today on its day and in Overdue once missed, while it stays out of Inbox, Next Actions, Waiting For and Someday. The user can still give it a status. A project with an open task that has a Date, Deadline or scheduled start, whatever its status, does not get the "Nothing in Next, Waiting For or planned" mark in Projects. Tasks added before this rule keep the status they have. A store upgraded from schema 3 or earlier moves such tasks out of Inbox to None once. Ordinary local capture still defaults to Inbox.

## Implementation boundaries

[Task/date models](../src/Openza.Tasks.Core/Models/TaskDateValues.cs) implement day/instant precedence: a stored day wins a mismatched instant; matching/absent day permits exact time. Ordinary SQLite upsert normalizes an exact-only pair, but reads retain stored values. Cloud wire records require date-only/exact alternatives to be exclusive.

[Application edits](../src/Openza.Tasks.Application/Tasks/TaskApplicationService.cs), [detail edit planning](../src/Openza.Tasks.Desktop/ViewModels/Editing/TaskDetailEditPlanner.cs) and [source-date choices](../src/Openza.Tasks.Desktop/ViewModels/Editing/TaskSourceDateChoice.cs) preserve omission versus explicit edits, current revision, rebase and acknowledgement metadata. The view model retains async gates, edit-version loops, selection and publication. [Provider write-back](../src/Openza.Tasks.Core/Sync/ProviderWriteBackPlanner.cs) owns bounded provider intent.

[List projection](../src/Openza.Tasks.Core/Data/TaskListProjection.cs) owns SQL-free membership, ordering, hierarchy and snapshot counts. [SQLite storage](../src/Openza.Tasks.Core/Data/SqliteTaskStore.cs) captures its injected clock's local day once at the start of each task-list, refresh-snapshot or SQL-count read. All projections within that read share the captured day, including workspace/sidebar counts; write timestamps are unchanged. SQL midnight bounds resolve each local date's offset independently. Synthetic frozen-clock tests exercise real store lists, refresh snapshots and sidebar navigation across previous-day, midnight, repeated-hour, last-second and next-midnight instants. Process-local America/New_York checks cover 23/25-hour days without changing the machine timezone.

[Workspace validation](../src/Openza.Tasks.Core/PersonalCloud/WorkspaceContracts.cs) accepts nullable duration integers from 0 through 525600 and bounded recurrence text, not a shared recurrence grammar. Local model storage is not a universal validation API. Provider recurrence stays source-owned; it is not silently promoted into a local rule.

[Openza repeats](../src/Openza.Tasks.Core/Models/RepeatRule.cs) are a versioned rule stored in the existing recurrence text, prefixed `openza-repeat/1;`. Only text with that prefix parses; provider and older values stay opaque. A rule repeats every N days, weeks on chosen weekdays, months on a day (a day past the month's end uses its last day) or on the first to fourth or last weekday, or years on a date (29 February uses 28 February in other years), with an optional end date or count of rounds left. On a schedule, the next date is the first pattern day after both the current round's date and the day it was finished, so finishing late never builds a backlog; a round moved earlier or later still counts for its own week, month or year. After finishing, the next date is counted from the day it was finished. A rule set on a task without a date uses the first matching day from today. Rules use calendar days only; times are not repeated.

The next round's ID is derived from the finished round's ID, so finishing the same round again finds the round it already made instead of adding another. Reopening a round removes its next round only while that round is unchanged and has no subtasks; locally it is removed outright, and with Personal Cloud it goes to Recently deleted because an unsynced task cannot be purged. An ID in Recently deleted or already used by Personal Cloud is never reused; the next derived ID is taken instead. Setting a rule on a task without Date or Deadline gives it the first matching day from today. Skip uses the same next-date rules with today as the finish day and is refused on the last counted round.

On desktop, Task Details has a Repeat field for local tasks: daily, weekly on chosen days, monthly on a day or a weekday of the month, yearly on a date, or after finishing, each every N, with an optional end date or number of times. Each change saves at once, and Skip this time and Stop repeating appear while an open task repeats. A provider repeat is shown read-only. The picker is a separate control (`Views/RepeatPicker`) bound to its own view model, so other task panels can host it.

## Decisions before expansion

A schedule editor needs timezone, partial/reversed interval, overlap and multi-session rules. A recurrence engine needs grammar, occurrence identity, missed/skip/completion behavior, ownership and multi-device idempotency. Reminder delivery records the notified and the handled time, not delivery attempts. Windows is an active target; retain the [continuity requirements](windows-transition.md) and Dev gate for that work.
