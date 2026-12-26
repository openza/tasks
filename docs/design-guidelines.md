# Openza Tasks Design Guidelines

Openza Tasks aims for a calm, focused task interface. Its brand palette comes from the Tasks icon: charcoal, slate and white.

## Active Avalonia baseline

Use Avalonia's built-in controls and `Fluent2Theme` (from `Avalonia.Themes.Fluent2`), following its official [theme](https://docs.avaloniaui.net/docs/styling/themes) and [styling guidance](https://docs.avaloniaui.net/docs/styling/style-best-practices). Keep the existing Avalonia resources, bindings and commands; use theme resources for light/dark variants, readable contrast and focus states. Preserve keyboard and accessibility behavior. Another theme library is not selected.

The [behavior contracts](behavior-contracts.md) define task semantics. Avalonia is the cross-platform desktop host; visual cleanup must not choose a new workflow policy. Linux Snap and Windows (Avalonia MSIX) are both active targets. Keep Core, Application and Desktop code Windows-compatible and free of Linux-only assumptions, with OS specifics behind platform services. Retain the Windows Dev gate and follow the transition design.

### Ring

The ring at the start of a task shows its status and completes it. It is `Views/StatusRing`, a check box, so keyboard, toggle state and screen readers work as for any check box; `Views/StatusMark` draws the marks.

| Status | Mark |
|---|---|
| Inbox | Ring with a dot |
| Next | Ring with a bolt |
| Waiting For | Ring with the left half filled |
| Someday | Dashed ring |
| No status | Empty ring |
| Completed | Filled ring with a tick |

- The marks are drawn on a 22 by 22 grid at 20 pixels, inside a pressing area of at least 24 by 24. Statuses differ by shape, never by colour or transparency, so they stay apart in high contrast and in black and white.
- The ring uses secondary text, and primary text while pointed at. The tick in a completed ring uses the open task's background. These come from existing theme resources, so high contrast uses the system text and window colours.
- Pointing at an open ring, or reaching it by keyboard, shows a faint copy of the mark with a tick, so it is clear what pressing does. The tooltip says the status and what pressing does: "Waiting For. Press to complete", or "Completed. Press to reopen".
- Screen readers hear the name "Complete *title*" and the help text "Status: *status*". The row's own name also ends with the status, because the help text is not always read.
- Rows, the Calendar's Today panel and the open task use the ring. Subtasks keep a plain check box. Row text no longer repeats the status, because the ring shows it. Recently deleted rows show no ring but keep its space.

### Open task

The open task is a page about the task, not a form. It is `Views/TaskEditorView` in the side panel, on the slate surface (`OpenzaPanelSurfaceBrush`).

- The ring and title come first, with a line hanging from the ring. On that line, in order: notes, subtasks (`Views/TaskChecklistView`, plain circles, room for "Add item…"), the status row, then the details. Saved and More sit at the bottom.
- The status row (`Views/StatusPicker`) is a radio group of Inbox, Next, Waiting For, Someday and None, with their marks. The chosen one uses the accent surface. Tab reaches the chosen status and the arrow keys choose another. Completion is not a choice here; the ring completes and reopens.
- Each detail is one line: an icon, then its value. Only details that are set show a line; the rest wait behind "Add detail", a menu that adds the line and opens its choice. A line shown while the task is open stays until another task opens, so clearing a value does not make the line jump away. Fields show no box until pointed at or typed in. Pressing a date opens its calendar. Hints that used to be visible text (what a time block is, that reminders stay on this device) are in the icon's tooltip; the reminder note shows once a reminder is set.
- More holds Copy, Go to project, Move to space, the GitHub issue and Delete. The footer says Saved only after something was saved, and Not saved when a save fails.
- The source date message sits under the title and is never hidden. Source details and Task information are closed sections at the bottom.
- When the panel covers the list in a narrow window, it shows Back in place of Close.
- An edit that moves the open task out of the list (a new date, project or status) does not take its row away while it is open; the row updates in place and leaves when the task closes.
- Panel colours are `OpenzaPanelSurfaceBrush`, `OpenzaPanelRailBrush`, `OpenzaPanelHoverBrush`, `OpenzaPanelFieldBrush` and `OpenzaPanelFocusBrush`; high contrast maps them to the system window and text colours.

### Charcoal sidebar

The sidebar is charcoal in both themes: `#1E293B` in light and `#0B1019` in dark. It has its own named colours, `OpenzaSidebar*Brush` in `Styles/DesignTokens.axaml` (background, hover, selected, selected hover, separator, text, selected text, count and focus), so nothing meant for the light page lands on it. Its styles are scoped to `Border.sidebar` in `App.axaml` and change no shared colour.

- Text is white. Counts use a quieter grey-blue and turn white on the chosen list. The chosen list is a lighter charcoal and semibold.
- Inbox, Next Actions, Waiting For and Someday show the same `StatusMark` as their tasks, so the sidebar teaches the marks. Lists that are not one status keep line icons, because a ring there would look like a status that does not exist.
- Text and counts keep at least 4.5:1 contrast on every sidebar surface, and the light blue focus outline at least 3:1. `DesktopThemeTests` checks this.
- From the top: the collapse button, Add task, Search, then three groups. Statuses (Inbox, Next Actions, Waiting For, Someday), dates (Today, Calendar, Overdue), then everything else (Projects, Completed, Recently deleted). A line starts each group. It belongs to the first row of the group, so the arrow keys never stop on it. Sync, the space picker and Settings stay at the bottom.
- The space picker shows only when there are two or more spaces, because switching is rare and one space has nothing to switch. Then the list title is followed by the shown space's name in secondary text. Spaces are added in Settings.
- Counts show only on Inbox, Next Actions, Waiting For, Today and Overdue (see the behaviour contracts).
- Hover, the chosen list and the keyboard focus outline are drawn on the row itself, never on a group's line.
- Menus opened from the sidebar, such as the space list, open over the page and keep the page colours.
- In high contrast the sidebar uses the system window and text colours, and the chosen list uses the system highlight.

## Historical WinUI design reference

WinUI is frozen: its last Microsoft Store release is final, with no further releases or maintenance. Keep its project and retain existing Store installations until a future Avalonia replacement passes acceptance. The remaining sections describe the frozen **Openza Calm Fluent** WinUI baseline for historical and continuity reference. WinUI control names, XAML resource keys, Mica and Windows-specific examples describe that baseline; they do not prescribe Avalonia APIs or a screen-by-screen port. Apply the active Avalonia baseline above to all new UI work.

## Product Personality

- **Native**: Prefer WinUI 3 and Fluent controls, typography, spacing, focus, and accessibility behavior.
- **Calm**: Keep the interface quiet. Do not turn the task list into a dashboard.
- **Focused**: The task title is the strongest element. Metadata, source, labels, and counts stay secondary.
- **Trustworthy**: Status, sync, and source ownership must be clear without alarm-like visual noise.
- **Flexible**: Avoid opinionated workflow judgments. Show user-owned fields and filters; let users decide meaning.

## Color

- Use the Openza Tasks icon palette as the brand anchor: charcoal `#1E293B`, slate `#475569`, and white.
- Reserve the charcoal/slate accent for primary actions, selected project indicators, and focus/selection moments.
- Selected navigation should stay readable and mostly neutral; avoid making the whole sidebar feel blue or over-accented.
- Use semantic colors only for meaning:
  - danger/critical for destructive states or overdue alerts
  - success for confirmed completion/sync success
  - warning for attention-needed states
  - info for neutral application feedback
- Sidebar counts are neutral by default. Do not use brand color for every count.
- Provider/source names are quiet text or neutral chips. Do not color the app by Todoist, Microsoft, or future provider brands.
- All app colors must come through semantic resources in `Styles/DesignTokens.xaml`, with Light, Dark, and High Contrast coverage.

Current palette anchors:

| Role | Light | Dark |
| --- | --- | --- |
| App canvas | `#F6F8FA` | `#0F172A` |
| Pane surface | `#F8FAFC` | `#111827` |
| Detail surface | `#FFFFFF` | `#182030` |
| Elevated surface | `#FFFFFF` | `#1E293B` |
| Row hover | `#F0F3F6` | `#172033` |
| Row selected | `#E9EDF2` | `#223044` |
| Accent | `#1E293B` | `#CBD5E1` |

## Typography

- Use WinUI text styles whenever possible.
- Page titles use `TitleTextBlockStyle`.
- Section titles use `BodyStrongTextBlockStyle` or the shared Openza section styles.
- Task titles use semibold body text and may wrap when useful.
- Metadata uses `OpenzaMetadataTextBlockStyle`.
- Captions, badges, and small chips use `OpenzaCaptionTextBlockStyle`.
- Avoid oversized labels inside dense panes and rows.

## Spacing And Surfaces

- Follow the 4px grid: 4, 8, 12, 16, 24, 32, 48.
- Keep pane padding stable and generous enough for repeated work.
- Use row separators and subtle hover/selection surfaces instead of per-task cards.
- Use elevated/card surfaces only for settings, empty states, intake panels, and source/provider detail groups.
- Avoid nested cards and dashboard-style color blocks.

## Task Rows

Default row anatomy:

```text
ring  Task title that wraps when it is long        ! High   Tomorrow   @label   Project
```

On pointer or focus, the details on the right give way to the Date and More (…) buttons.

Rules:

- No card border per row by default.
- Row hover is subtle; selected state is a soft surface.
- Title is the only strong text.
- Do not show notes or source-description previews in default task rows. Keep long context in the details pane.
- Do not render subtasks as inline rows by default; show only the parent row with quiet progress text such as `2/7 subtasks`.
- When search matches a subtask, surface the parent row with a quiet matching-subtask metadata hint.
- Show only useful metadata:
  - hide normal priority
  - hide redundant project in project views
  - show status only when it helps the current view
  - show at most the useful label subset
- Subtasks are source structure only in V1 and should live in task details, visually subordinate to the parent.
- Subtask rows should look like a compact checklist. Do not repeat the provider name on every child when the parent/source section already establishes the source.

## Details Pane

The details pane is a task inspector, not a form.

- Header: completion checkbox, title, quiet source line, close action.
- On wide panes, split content into two internal zones:
  - main content: local title editor when needed, subtasks, notes
  - property rail: status, project, date, deadline, priority, labels, source
- On narrow panes, stack the property rail below the main content instead of squeezing controls.
- Organize fields should appear as compact property rows: icon, label, current value, and chevron/plus. Do not show a visible grid of ComboBoxes and DatePickers by default.
- Project gets readable room because names are often long. Priority remains compact because values are short.
- Labels are a compact property section: selected chips plus a small add action. Do not use a full-width "Add label" field surface.
- The checklist is plain lines with square tick boxes (round marks are task status rings); show completed/total progress on the row and every item in the pane. An empty checklist waits behind Add detail.
- Notes are Openza-owned user text and belong in the main content area.
- Openza-owned fields autosave quietly. Show local `Saving...` / `Saved` state in the pane instead of a toast for every edit.
- Source section:
  - use a collapsed disclosure by default, titled by source, for example `Source: Todoist`
  - auto-expand only when source description or warning content needs attention
  - show provider-owned title/list/date/deadline/priority/source as read-only
  - show source description when available
- Bottom actions:
  - Delete is quiet/destructive
  - Complete/Reopen is explicit and separate from field edits

## Inbox And Intake

- Inbox is the clarify workspace.
- Connected-app tasks enter through review/intake, not directly into daily execution.
- Intake rows show source, source list/project, title, and a short preview when useful.
- Review actions must be close to the intake content and should not shift the main layout.

## Settings And Sync

- Use WinUI Gallery-style settings layouts: grouped sections, SettingsCard, SettingsExpander, icons, descriptions, and right-aligned controls.
- Keep integration language plain:
  - connected apps are source systems
  - Openza owns local planning fields
  - V1 writes back completion/reopen only where supported
- Avoid loose forms and raw technical fields unless unavoidable.

## Feedback And Motion

- Use floating in-app feedback for normal success/info/warning/error messages so the workspace does not move.
- Success/info auto-dismiss; warning/error stay until dismissed.
- Completion from a visible row should feel immediate: checkbox checks, row fades/slides out, list refreshes.
- Avoid celebratory or distracting animation.

## Theme Resources

- Add new visual decisions as semantic resources in `Styles/DesignTokens.xaml`.
- Usage sites should prefer `{ThemeResource Openza...Brush}` for theme-aware resources.
- Do not hardcode colors in XAML or code-behind unless the value is user data or a stored project/label color.
- High Contrast must use system brushes and remain readable without relying on opacity or accent color.
