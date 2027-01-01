# Changelog

All notable changes to Openza Tasks will be documented in this file.

## [Unreleased]

## [2.2.0] - 2027-01-01

### What's new

**Calendar**
- Your Next Actions now show below today's tasks, beside the timeline, so you can give them a time.

**Personal Cloud sync**
- With automatic sync on, your changes are sent soon after you make them.
- A failed sign-in no longer turns automatic sync off.
- If automatic sync is off and changes are waiting, the main screen tells you.
- A long or slow sync no longer stops while it is still making progress.
- If Personal Cloud refuses your computer, pressing Sync tries again. No restart needed.
- A repeating To Do or Todoist task no longer stays marked done in Personal Cloud while it is still open in Openza.

### Added

- Ready for reminders that follow you between computers. This starts working with the next Personal Cloud update.

### Fixed
- On Windows, a refused Personal Cloud sign-in no longer turns automatic sync off. Sync pauses and the automatic sync setting is kept.
- A long Sync no longer ends with Personal Cloud refusing a computer that is still connected. Openza now renews its sign-in while it works, and tries once more before believing a refusal.
- If Personal Cloud does refuse the sign-in, pressing Sync tries again. You no longer have to restart Openza.
- On a slow connection, Sync no longer gives up after three minutes while changes are still going through. It finishes sending that batch and downloads; anything left is shown as waiting.
- A repeating Todoist or To Do task no longer stays marked done in Personal Cloud after two copies of it are joined while the app still shows it open.

### Changed
- With automatic sync on, a change now goes to Personal Cloud shortly after you make it instead of at the next five-minute sync.
- Unchanged Todoist and To Do tasks are sent to Personal Cloud again once a week instead of every six hours, which leaves more of the daily allowance for your changes.
- When automatic sync is off and changes are waiting to upload, the main screen says so.
- The list beside the Calendar timeline shows Next Actions below today's tasks, so you can give them a time.

## [2.1.0] - 2026-12-26

### What's new

**Reminders**
- Set a reminder on a task and get one notification at that time, with snooze.
- On Windows it appears even when Openza is closed. On Linux it appears while Openza is open.
- Missed reminders are shown in the app, and repeating tasks keep their reminder.
- You can turn notifications off in Settings.

**Microsoft To Do and Todoist**
- Choose which To Do lists to bring in.
- Delete a task in Openza that came from To Do or Todoist. It stays in that app.
- Your To Do repeating tasks keep repeating after you disconnect To Do.
- Your notes from To Do stay with the task.
- Dates from To Do and Todoist no longer show a day early.

**Smaller and faster**
- Openza is much smaller to download, takes far less space and starts faster.

**Easier to use**
- Menus, text boxes and tick boxes have the Windows 11 look.
- A finished task folds away smoothly, and rows stay still under your mouse.
- Error and sync messages are in plain words. "Show details" has the technical text.
- Pressing Enter saves a task's title.

### Changed

- Openza Tasks is much smaller to download and takes far less space once installed, and it starts faster.

### Added

- When you bring in your Microsoft To Do lists, each list has a tick box. Untick a list to leave it out.
- You can delete a task that came from Microsoft To Do or Todoist. It is removed from Openza only and stays in that app.
- When you disconnect Microsoft To Do, your repeating tasks keep repeating in Openza. They are no longer linked to To Do.
- Quiet reminders: one notification at the time you set, with snooze. On Windows it also appears while Openza is closed; on Linux it appears while Openza is running. Turn notifications off in Settings. A reminder you missed shows as one line in the app. Repeating tasks keep their reminder time on the next round.

### Changed

- Text boxes, menus, check boxes and arrows follow the Windows 11 style (Avalonia's Fluent 2 theme). Lists, the status rings, the sidebar and colours stay as they were.

### Fixed
- "Bring in my To Do lists as projects" says it is reading your lists when it has to sync first, instead of seeming to do nothing.
- A repeating Microsoft To Do task shows its repeat in words, such as "Every day", instead of codes such as "absoluteYearly".
- Finished tasks that stayed "waiting for Todoist" through Personal Cloud are now confirmed, when Todoist completed them more than about three months ago. Nothing is sent to Todoist for them.
- A date or time from Todoist or Microsoft To Do no longer shows a day early in the task's source details.
- Pressing Enter after editing a task's title saves it.
- The details from Todoist or Microsoft To Do show the priority the way Openza shows it on the task: an ordinary task reads "Normal", not "High" or "Low".
- The sync result for Microsoft To Do and Todoist says how many tasks were "checked" instead of "updated", because unchanged tasks are counted too.
- The Windows taskbar shows the Openza icon by itself, without a blue square behind it.
- After a Personal Cloud update, adding a Todoist or Microsoft To Do task no longer fails because another of your computers only listed it. A task that was held back for that reason is sent again, with what you did to it since.
- A task you added and then deleted, which Personal Cloud had refused, no longer asks you to decide anything, and it stays deleted. Before, "Use cloud version" brought it back.
- When two copies of a Todoist or Microsoft To Do task differ only because one still has an old date or priority from that app, Openza uses the current one without asking.
- With Personal Cloud, completing a task soon after adding it from Microsoft To Do or Todoist, before the next sync, now completes it in that app too.
- Notes on a Microsoft To Do task you add are now copied into the task's notes, so they stay even if the task is later removed in Microsoft To Do.
- Notes too long to copy (over about 4,000 characters) stay readable on your computer under "Notes from Microsoft To Do" after the task is removed there.
- `openza project list --format json` now includes each project's `status`, so completed projects can be told apart from active ones.
- The note after moving from the old Windows app is in plain words and says only what still needs you. Each part leaves once you have done it, closing the note keeps it closed, and a first install no longer shows it.
- Error and sync messages are in plain words. The technical text waits behind "Show details", and "this desktop" and "provider" wording is gone from the Personal Cloud screens.

## [2.0.0] - 2026-12-25

### What's new

**A fresh look**
- A calmer design. Every task has one circle: it shows the task's status, and clicking it finishes the task.
- A task opens in a panel beside the list that reads like a page. Your notes show as formatted text.
- Long titles wrap instead of being cut off, and switching between lists is faster.

**Plan your way**
- Repeating tasks: daily, weekly, monthly or yearly, on the days you choose, or a set time after you finish.
- Add a checklist inside a task. When it grows, turn the task into a project.
- Plan your week in Calendar by dragging tasks onto a day.
- The Projects page shows all your tasks, the ones with no project, and how many each project has. Projects can have notes too.

**Quicker**
- Press F1 to see every keyboard shortcut.
- Add a task from any app with one key. Turn it on in Settings.
- Select several tasks at once to change them together.

**Safer**
- Deleted tasks stay in Recently deleted for 30 days, and Undo brings back what you just deleted.
- Restore any backup from one list, even a backup from another computer.

**Sync**
- The Sync page says in plain words what is waiting and what needs you. Sync problems no longer cover your list.
- Connecting a computer that already has tasks to Personal Cloud no longer makes duplicates.
- Bring in Microsoft To Do lists, with their reminders and steps.
- Many fixes that keep Todoist and Openza in step.

### Added
- Tasks that Todoist no longer has are listed on the Sync page. Keep them in Openza or delete them; they are no longer unlinked without telling you.
- Dismiss a waiting request to a connected app on the Sync page.
- Pairing with an existing Personal Cloud lists what comes over to this computer and what doesn't. Afterwards, Settings shows a short list of what is left to set up, with a button for each setting.
- A guide for moving to a new computer, with or without Personal Cloud.
- `task to-project` in the command line turns a task with checklist items into a project, after making a restore point. The task goes to Recently deleted; a task linked to Todoist or Microsoft To Do stays linked. No app screen yet.
- A checklist in the open task: add items with "Add item…", tick, rename, move and delete them (with Undo). An empty checklist waits behind Add detail. Todoist subtasks stay read-only.
- Turn into project in the open task's More menu, for a task whose checklist grew. It says what will happen first.

### Changed
- A repeating Todoist or Microsoft To Do task with a date that you add to Openza now starts with no status instead of Someday. It shows in Calendar, in Today on its day and in Overdue if missed, and stays out of Inbox, Next Actions and Someday. Tasks you already added keep their status.
- One Sync now uploads every waiting Personal Cloud change, unless a daily limit is reached or the cloud blocks a change. Previously each Sync sent at most 100 ordinary changes. A single Sync with many changes can therefore use the whole daily upload allowance. Changes for Todoist and Microsoft To Do are sent before the rest of a long queue, and a very long upload continues with the next Sync instead of timing out.
- Settings and Sync show how many changes wait to upload and how many wait for Todoist or Microsoft To Do, or are stopped and need a look in Sync. Settings also says when automatic sync is off on a computer connected to Personal Cloud.

### Fixed
- A task completed in Todoist is also completed in Personal Cloud, on your other computers and on the web. Finishing one occurrence of a repeating task still only moves its date.
- After a long time offline, tasks completed in Todoist are completed in Openza instead of losing their link.
- Requests for a task that Todoist already completed, or no longer has, are settled instead of waiting forever, and they no longer block restoring a backup after Personal Cloud is disconnected.
- After you dismiss a request to reopen a task, or Todoist refuses it, the task stays open instead of being completed again.
- Signing in to another Todoist account no longer makes tasks of the first account look deleted.
- Personal Cloud uploads continue after the cloud refuses a connected task's details or a label. When a label's name or Space had to change, the Sync page tells you.
- Personal Cloud no longer says "Connected" while changes still wait to upload, or while conflicting edits need a decision. Reaching a daily limit shows when uploads resume instead of an error code.
- Backups from a computer that used Personal Cloud can be restored on a new computer. Openza restores the data without the old computer's cloud connection and says what to connect again.
- A backup from another computer can be restored when it has changes waiting for Todoist or Microsoft To Do. Openza keeps those changes under Failed provider changes in Sync and never sends them by itself. Use Send or Discard for each one, or `openza sync failed send` and `discard`.
- A failed or cancelled restore leaves the current database unchanged. Restore stops if another program is still using it. A backup that Openza can't open, or that a newer version of Openza Tasks made, is refused before anything is replaced.
- Restoring an old backup keeps its Recently deleted tasks for at least another week instead of erasing them.
- A cloud task restored from Recently deleted while Personal Cloud is disconnected no longer disappears. Connecting to the same cloud again restores it there too. If you finished or reopened it in the meantime, that is sent too, so a repeating task doesn't come back next to its next round.
- Read-only backup files can be restored on Windows. Private copies left by a restore that stopped unexpectedly are removed at the next restore.

## [1.8.1] - 2026-12-19

### Changed
- Sync shows progress and results separately for connected apps, Personal Cloud preview, the provider bridge, and the Personal Cloud follow-up. Each phase has a three-minute timeout. Sync notices dismiss automatically, while sync errors remain visible.

### Fixed
- The desktop task list refreshes after connected app sync, Personal Cloud changes, or detected CLI writes, without clearing the selection when the task is still in the list.
- Edits, completions, and deletions can continue when a task changed elsewhere and the changes don't overlap. When the same field changed, the desktop keeps the newer value and explains that the task was refreshed. Unrelated draft edits are kept when an open task refreshes.
- If the connected app phase times out, sync skips the provider bridge and the Personal Cloud follow-up instead of marking unchecked providers unavailable.

## [1.8.0] - 2026-12-14

### Added
- Plan your week in Calendar and drag tasks onto the Day or Week timeline to schedule time for them.
- The Projects sidebar has an All tasks view, a No project list grouped by status, and Inbox and Next counts for each project. Open a project from a task row and use Back to return to your previous view. In the CLI, use `task list --view no-project` to list tasks without a project; the JSON project list includes workflow counts.
- Read and edit project notes on the desktop. The CLI includes those notes in the JSON project list.
- Bring Microsoft To Do lists into new or existing Openza projects and add their open tasks.
- See progress when adding multiple tasks from Connected. You can stop the batch without removing tasks already added.
- A dismissible What's new banner links to release notes after major and minor updates. Settings → About also links to the installed version's notes.
- Settings → About links to documentation, support, and other project resources, and lists hello@openza.org as the contact address.

### Changed
- The desktop app opens faster and stays responsive while loading tasks and syncing.
- Restore local and OneDrive backups from one list in Settings. Review the selected backup before restoring, see progress during restore, and retry if your OneDrive backup passphrase is incorrect.
- Automatic sync is off by default in new desktop profiles. Existing profiles keep their current behavior.

### Fixed
- Task titles and header controls stay readable in narrow Projects windows.
- The selected Calendar view is easier to see in light, dark, and high-contrast themes.
- Title and deadline edits made in Openza now sync back to linked Microsoft To Do tasks.
- New repeating tasks from connected apps wait in Connected until you choose Add.
- New imports from Todoist and Microsoft To Do use Openza's priority scale consistently. Priorities on previously imported tasks are unchanged.
- Personal Cloud preview clears old sync history once it is no longer needed, helping keep the local database smaller.

## [1.7.2] - Unreleased

### Added
- Native `.deb` and `.rpm` Linux packages for 64-bit Intel/AMD (`amd64` / `x86_64`), bundling both the desktop app and the `openza` CLI.
- Signed APT and RPM update repositories at `https://packages.openza.org`. Installing the `.deb` or `.rpm` registers the repository automatically so Openza Tasks receives updates through standard OS package updates.
- Native `.deb`/`.rpm` installs can coexist alongside the Snap package (they use separate local data directories, and Personal Cloud syncs tasks between them).

## [1.7.1] - 2026-12-05

### Fixed
- Provider sync clears outdated authorization warnings when the corresponding write is no longer queued. Pending writes remain queued after an authorization error without using a retry, and writes that have exhausted their retries still protect local edits.
- The task editor saves whitespace-only cleanup of existing titles.

## [1.7.0] - 2026-12-01

### Added
- Improved CLI support for task and workspace workflows; failed provider writes can be viewed and discarded in Desktop and CLI.

### Fixed
- Improved provider sync and backup/restore reliability, including restore-point retention.
- Renaming a Todoist-linked task in Desktop or CLI now also renames it in Todoist.

## [1.6.0] - Unreleased

### Added
- CLI support for subtasks, calendar blocks, project, label and space management, and restore points.
- CLI full Todoist sync uses existing Windows credentials; CLI also supports Personal Cloud status, sync, and conflict handling.

### Changed
- Desktop/Snap version: `1.6.0`; Windows package version: `1.6.0.0`.
- Updated third-party dependencies.

### Fixed
- Repeating Todoist tasks reopen when Todoist advances them to the next occurrence.
- New Calendar Day blocks start at the correct snapped quarter-hour.

## [1.5.0] - Unreleased

### Added
- Editable task blocks in the desktop Day timeline: create from the timeline or Add block, move or resize in 15-minute increments, and set exact intervals.
- Microsoft To Do reminders import once as editable, device-local reminder instants. Desktop and CLI can set or clear them. Reminders are not synced through Personal Cloud and no notifications are sent yet.
- Microsoft To Do checklist items import once as local subtasks in Graph order, including mixed checked state and completion time, with upgrade backfill and Personal Cloud publication. Later syncs and source reconnection preserve local subtask edits and deletions.

### Changed
- Desktop and Snap release version is `1.5.0`; the Windows Production MSIX version is `1.5.0.0`, with manifest-derived runtime assembly/file version `1.5.0.0` and product version `1.5.0`.

### Fixed
- Microsoft To Do categories become local labels on adoption, retaining category colors and existing local labels. Previously adopted tasks receive categories once on their next sync; later provider changes do not overwrite user label edits. Microsoft list and category catalogs now follow all Graph pages.
- Published-task category backfill waits for Personal Cloud to pull current versions, including after reconnecting. Category adoption ignores provider-catalog matches and skips already-attached names. Removed categories stay removed after provider relinking, and category imports respect the 32-label task limit.

## [1.4.0] - 2026-11-22

### Added
- Personal Cloud task conflict resolution in Settings: keep Desktop or Cloud edits while unrelated changes continue syncing.
- Windows Avalonia MSIX packaging and guarded upgrades for Dev and Production, with single-instance activation and Windows high-contrast support. The Production package version advances to `1.4.1.0` to exceed the previously prepared Avalonia `1.4.0.0` package; manifest-derived runtime versions are assembly/file `1.4.1.0` and product `1.4.1`. Preview remains rejected.

### Changed
- Quick capture keeps planning fields optional, task details show existing notes in a compact layout, and Add Task actions stay within the monitor work area.
- Clearer Inbox and search scope, direct access to App connections from first-use setup, and initial-sync progress when pairing Personal Cloud.

### Fixed
- Markdown export/import preserves task titles, notes, dates, deadlines, priorities, workflow and completion states, projects, and labels, while honoring edited checkboxes and recording Personal Cloud changes.
- Personal Cloud deadlines use Gregorian dates regardless of the system calendar.
- Keyboard navigation and selection in desktop pickers, and validation of Personal Cloud settings and pairing codes.
- Long space names, task status labels, and completed-task badges display correctly.
- Snap keyring failures explain Secret Portal and fallback access requirements and retain error details.

## [1.3.0] - 2026-10-26

### Added
- Personal Cloud updates without a Desktop release: Desktop downloads signed Personal Cloud releases from GitHub, verifies the signature, archive and every file, and installs the newest compatible one from Personal Cloud → Manage → Update, which now shows whether an update is available.

### Changed
- Desktop no longer bundles a Personal Cloud copy. First setup installs the newest signed release.
- Desktop accepts a newer Personal Cloud that only adds fields, capabilities or schema versions. It refuses to install a release that needs a newer Desktop or is older than the one already installed, and stops syncing with a message if a cloud reports that it needs a newer Desktop.
- Built with .NET 10.0.13, which includes upstream security fixes.

## [1.2.0] - 2026-10-20

### Added
- Personal Cloud preview: an optional, user-owned Cloudflare deployment for sync and a web companion, bundling cloud artifact `0.1.0-preview.10`.
- Daily quota protection: sync pauses when Cloudflare's daily limit is reached, with per-day upload budgets so a large first sync spreads over several days.
- "Check unfinished change" recovery in the web companion for changes whose result was uncertain.

### Changed
- Avalonia is the only active desktop UI; the WinUI app is frozen at its final Store release.
- Cloud compatibility checks now stop sync safely when the cloud is not ready or incompatible.
- Internal cleanup of task reading, sync coordination and navigation state, with consistent exact-date handling.

### Fixed
- Unrelated edits no longer drop a task's exact time.
- Capital-only label edits in the task editor are a consistent no-op.

## [1.1.0] - 2026-09-12

### Added
- Added the first public Linux package through a strict Snap. Windows availability remains on its existing release until the updated Windows host is validated separately.
- Avalonia Microsoft To Do sign-in and sync, OneDrive backup and recovery, and GitHub issue workflows.
- Project sorting and color editing, clipboard actions, historical backup export, and session restoration.

### Fixed
- Task status presentation, shared project grouping, project context commands, and project assignment preservation.
- UI responsiveness during sync and navigation from focused task editors.
- Inbox selection restoration, first-run guidance, and preference-write error recovery.
- Bundled CLI ICU library discovery under Snap confinement.

## [1.0.2] - 2026-08-09

### Fixed
- Automatically file newly imported recurring Todoist tasks with dates or deadlines into the configured post-import project.
- Retry Todoist post-import filing after transient move failures and avoid repeating moves for tasks already known locally or already in the target project.

### Changed
- Updated the bundled SQLite runtime through `SQLitePCLRaw.bundle_e_sqlite3` 3.0.5.
- Updated GitHub build, Pages, maintenance, and release actions to current pinned releases.
- Bumped the production MSIX version to `1.0.2.0`.

## [1.0.1] - 2026-06-27

### Fixed
- Bundled the .NET runtime in the Microsoft Store package and bumped the production MSIX version to `1.0.1.0`.

### Changed
- Expanded Microsoft Store submission notes with validation, Partner Center handoff, listing copy, asset checks, and release checklist.
- Clarified public backup wording so local package restore points are not described as durable backups.

### Removed
- Removed the legacy Rust sync reference crate from `main`; historical Rust work remains available in git history and older releases.

## [1.0.0] - 2026-05-17

### Changed
- Rebuilt the active app as a Windows-native WinUI 3/.NET 10 application.
- Replaced the Rust FFI sync path with a C# sync engine in `Openza.Tasks.Core`.
- Switched active release validation from Flutter-era artifacts to WinUI build and tests.
- Marked Flutter-era packages as legacy release artifacts.
- Microsoft To Do and OneDrive backup now keep separate Microsoft account selections.
- Cleaned `main` so the WinUI app is the only active app codebase; Flutter-era code is preserved on the `legacy-flutter-app` branch.
- Started the WinUI production release line at MSIX package version `1.0.0.0`.

### Added
- Windows Credential Locker abstraction for Todoist tokens and OneDrive backup passphrases.
- Durable local backups outside package `LocalState`, with daily/event retention and stale backup migration.
- Optional OneDrive cloud backup for restorable backup snapshots, including optional passphrase encryption.
- Safety behavior for provider-linked tasks, including clearer linked-delete handling and local title overrides.
- Unit tests for Markdown parsing, SQLite storage, backup/export, sync behavior, and cloud backup bundles.

### Removed
- Removed legacy Flutter/Dart app sources, platform runners, legacy package tooling, and Flutter build scripts from `main`.

## [0.5.0] - 2026-01-25

### Added
- **Obsidian vault import**: Extract tasks from markdown checkboxes with settings integration
- **OSS automation**: CI workflow, issue/PR templates, CODEOWNERS, Dependabot, security policy, and local hook docs

### Changed
- Wrapper sync semantics: imported tasks are locally authoritative and no longer removed by remote deletes
- Obsidian grouping now uses top-level folder buckets with stable ID reuse

## [0.4.0] - 2025-01-17

### Added
- **Quick Move to Project**: Right-click context menu on tasks to quickly move them between projects
- **Virtual Todoist Projects**: Todoist projects now appear in the projects pane for easier navigation
- **Dynamic Filters**: Filter options change based on sort criteria (priority filter when sorting by priority, date filter when sorting by date, etc.)
- **UI State Persistence**: Selected task, search query, sort options, and filters now survive data refreshes and sync operations

### Changed
- Simplified import workflow with direct restore and typing confirmation for better UX
- Refactored task view state management from StatefulWidget to Riverpod providers for better state persistence
- Improved dropdown styling with consistent white backgrounds and proper vertical alignment

### Fixed
- Dropdown menu overflow on narrow screens
- Missing onTaskMoveToProject parameter causing build errors

## [0.3.1] - 2025-01-04

### Fixed
- Dialogs no longer disappear during background sync - Navigator is now preserved when data refreshes
- Legacy desktop file dialogs now work correctly for backup download/import and markdown export/import

## [0.3.0] - 2025-12-28

### Added
- **Windows Platform Support**: Native Windows desktop app with Inno Setup installer
- **Automatic Backup System**: Configurable backup frequency (hourly/daily/weekly) with daily auto-backup enabled by default for new users
- **Manual Backup Controls**: Create, restore, download, and import backups from the settings modal
- **Markdown Export**: Export all tasks grouped by project with preview dialog before saving
- **Markdown Import**: Import tasks from markdown files or pasted text with GFM checkbox syntax support
- **4-Pane GTD Layout**: New dashboard layout with NavRail | ProjectsPane | TasksList | TaskDetails
- **Dark Theme**: Complete dark theme support with improved visual consistency across all screens
- **Settings Modal**: Reorganized settings as a modal dialog with separate Backup, Import, and Export pages
- **Project Search**: Search functionality in the projects pane

### Fixed
- Theme switch crash caused by TextStyle interpolation during animation (#15)
- Local task persistence in legacy release builds (#18) - SQLite WAL mode conflict between Dart and Rust
- Use `deleteSync()` instead of async `delete()` in isolate functions for proper cleanup

### Changed
- Projects promoted to first-class citizens with dedicated navigation pane
- Simplified Add Task modal optimized for desktop usage
- Improved task detail screen with better project display
- New tasks default to Inbox when no project is selected
- About screen now displays version dynamically from pubspec.yaml
- Standardized branding to "Openza Tasks" throughout the application
- Renamed internal package from `openza_flutter` to `openza_tasks`

## [0.2.1] - 2025-12-20

### Fixed
- **Add Task button** in sidebar now works correctly
- **Task completion** in Next Actions screen now properly updates state
- **Navigation** in profile screen uses GoRouter instead of deprecated Navigator API
- **Null callback crash** prevented in task detail close button
- **API error logging** added (previously failed silently)
- **Cache clear button** now shows "Coming soon" instead of fake success message
- **TextField reactivity** in settings - clear icon updates as user types
- **Platform detection** uses actual Platform API instead of hard-coded value
- **Error display** in Next Actions shows user-friendly messages
- **DateTime parsing** in API clients handles malformed dates gracefully

### Changed
- Release workflow now creates draft releases for manual testing before publish

## [0.2.0] - 2025-12-18

### Added
- **Rust-based sync engine** for Todoist integration with FFI bindings
- **Outbox pattern** for offline-first task completion and reopening
- **Sync status badges** showing task source and sync state
- **Completed tasks screen** for viewing finished tasks
- **Default integrations** seeded on first launch (Openza Tasks, Todoist, Microsoft To-Do)

### Changed
- **Database architecture redesign** with proper foreign key relationships
- Tasks, projects, and labels now use `integration_id` FK instead of ID prefixing
- Added `external_id` column to store provider's original IDs
- Renamed `integrations` JSON column to `provider_metadata`
- **App identity** changed from `com.openza.openza_flutter` to `com.openza.tasks`
- **Database location** moved to platform-appropriate Application Support directory:
  - Legacy desktop: platform application data folder
  - macOS: `~/Library/Application Support/com.openza.tasks/openza_tasks.db`
  - Windows: `%APPDATA%\com.openza.tasks\openza_tasks.db`

### Removed
- Deprecated task fields: `energyLevel`, `focusTime`, `estimatedDuration`, `actualDuration`, `context`
- `TaskProvider` and `TaskContext` enums (replaced with `integrationId` string)

### Migration
- Automatic schema migration from v1 to v2 for existing users
- Automatic database file location migration

## [0.1.4] - 2025-12-13

### Fixed
- Legacy package metadata and screenshots
- Flutter version compatibility in CI

## [0.1.3] - 2025-12-13

### Fixed
- Use latest stable Flutter in CI for Dart 3.7+ compatibility

## [0.1.0] - 2025-12-13

### Added
- Initial release
- Todoist integration via API key
- Microsoft To-Do integration via OAuth
- Local task storage with SQLite
- Unified task view across all providers
