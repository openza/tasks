# Repository Guidelines

Also follow the shared Openza guidance in `../AGENTS.md`. Keep this file limited to Tasks-specific constraints and commands.

## Platforms
- Active targets: Linux (Snap, .deb, .rpm) and Windows Avalonia MSIX; the Microsoft Store currently serves the Avalonia host. Windows is validated in CI only; the required Windows job blocks merges on smoke-test failures but is not package acceptance.
- WinUI stays frozen: `src/Openza.Tasks/` (WinUI 3) gets no changes, releases or removal. Use it only as historical reference; build all UI in Avalonia.
- Keep Core, Application and Desktop cross-platform and Windows-compatible; put OS-specific behaviour behind platform services.
- Package continuity supports Dev and Production only; Preview is rejected. No automatic import of legacy Flutter-era stores. Details: `docs/windows-transition.md`.
- Store submission, package installs and package replacement always need the owner's explicit approval.

## Project Structure & Module Organization
- `src/Openza.Tasks.Desktop/` holds the cross-platform Avalonia desktop app. Keep platform services under `Services/`, window composition under `Shell/`, and testable presentation state under `ViewModels/`.
- `src/Openza.Tasks.Application/` holds UI-independent application operations and runtime coordination over Core.
- `src/Openza.Tasks.Core/` holds SQLite data access, migration, import/export, provider sync, credentials abstractions, and testable business logic.
- `src/Openza.Tasks.Tests/` holds xUnit tests for Core and both application hosts.
- The legacy Flutter app remains on the `legacy-flutter-app` branch only. Historical Rust sync work is preserved in git history and older releases; do not add its binary to the app.
- `assets/` stores icons, images, and bundled resources used at runtime.
- `docs/` and `scripts/` provide developer documentation and tooling. The user guide lives in the [openza/website](https://github.com/openza/website) repository and is published at [openza.org/tasks](https://openza.org/tasks/).

## Build, Test, and Development Commands
- `dotnet test src/Openza.Tasks.Tests/Openza.Tasks.Tests.csproj -c Release` runs the shared test suite.
- From `src/Openza.Tasks.Desktop`, `dotnet restore` and `dotnet build -c Release --no-restore` validate Avalonia on Linux with its desktop SDK selection. Restore and run the shared tests from that directory as well.
- CI requires `build-test-linux`, `build-snap` and the Windows `build-test` job. `build-test` builds Avalonia and runs `Category=WindowsSmoke` on code PRs and merge groups; the full Windows suite runs after every push to main, weekly and on manual dispatch.
- On Linux, `./dev.sh` launches the Avalonia app.
- `./dev-cli.sh` runs the CLI against the isolated Dev channel; never override it to use Production during development.
- `snapcraft pack` builds the strict Production Snap containing the Avalonia app and CLI. Snap artifacts belong under ignored `artifacts/snap/`; do not publish or install them without explicit approval.

## Coding Style & Naming Conventions
- Follow existing C# naming and nullable annotations.
- Use Avalonia's built-in controls and its Fluent 2 theme (`Fluent2Theme`). Follow the official [themes](https://docs.avaloniaui.net/docs/styling/themes) and [styling guidance](https://docs.avaloniaui.net/docs/styling/style-best-practices), existing Avalonia bindings/commands and accessibility patterns. Do not copy WinUI-specific control/resource APIs into Avalonia or add another theme library without approval. See `docs/design-guidelines.md` for scope.
- Keep sync provider code in `Openza.Tasks.Core`; keep UI code out of provider adapters and repositories.
- Keep shared models, storage, sync, import/export, and backup behavior in Core; do not couple Core to either UI framework.
- For syncable tasks, update only local-enhancement fields unless the sync engine explicitly owns the provider field.

## Product Principles
- Keep Openza Tasks flexible, not opinionated. The app may expose factual fields, counts, labels, statuses, dates, sources, and filters, but it should not interpret those facts for the user with judgmental workflow labels such as "needs action".
- Prefer user-defined labels, filters, and saved views over hardcoded concepts such as context, area, energy, person, or review ritual.
- Do not add a separate methodology-specific page or signal when the same outcome can be achieved through transparent data, project selection, labels, filters, and custom views.
- Treat Spaces as user-owned visibility scopes, not provider-specific concepts. Do not hardcode Work/Personal or any user's routing logic in app code; put one-off routing in explicit import/setup scripts or future user-configurable rules.
- Lightweight documented behavior contracts are the source of truth; Avalonia is the implementation reference for ordinary desktop interactions. Follow `docs/behavior-contracts.md` and `docs/architecture.md`; resolve contract discrepancies before changing behavior. Web is an online-first companion with shared product semantics, not identical desktop UI or offline guarantees.
- Keep workflow statuses fixed (`none`, `inbox`, `next`, `waiting`, `someday`). Project and workflow status are independent: assigning a project never changes status; choosing a status never changes project. Inbox is the default; None explicitly means no workflow status. The Inbox view shows open Inbox-status tasks without a project. A project task can intentionally remain Inbox-status (unprocessed within that project), and its Inbox badge is correct. This is a decided contract, not an unresolved discrepancy; preserve it during cleanup. Completion is separate from workflow status.
- Preserve reconnect notices and initially disabled automatic sync/OneDrive upload.
- Package-local SQLite copies are restore points, not durable backups. Durable backup means OneDrive app-folder backup or explicit user export.
- Do not fight MSIX AppData virtualization to place automatic restore points under `%LOCALAPPDATA%\Openza`; use package `LocalState` for restore points.
- Preserve channel identities and version lanes: Dev `Openza.OpenzaTasks.Dev` / `0.1.N.0` from `0.1.1.0`, Preview `Openza.OpenzaTasks.Preview` / `0.N.B.0`, Production `Openza.OpenzaTasks` / `1.N.P.0`. Dev uses this lane so Avalonia package updates do not lower the installed package version.

## Release status in docs
- Release status (version numbers, Snap revisions or channels per version, "prepared", "submitted", "live", "checked on <date>") is recorded only in `CHANGELOG.md` and GitHub Releases. The Snap Store and Microsoft Store pages are the live source.
- `README.md`, `AGENTS.md`, `CONTRIBUTING.md`, `docs/architecture.md`, `docs/behavior-contracts.md`, `docs/scheduling-and-recurrence.md`, `docs/TODO.md` and other permanent docs state only lasting facts: supported platforms, where to install, policies and approval gates. Do not put specific version numbers or release states in them.
- Release runbooks (`docs/snap-release.md`, `docs/store-submission.md`, `docs/windows-transition.md`, `docs/personal-cloud-desktop-publish.md`) describe steps for any version; use placeholders such as `<version>` instead of a specific release.
- A release should change only `CHANGELOG.md` and GitHub Releases, plus version fields in code or packaging files.
- Real constraints are not release status and may stay: minimum OS versions, .NET/SDK/Avalonia versions, schema or API versions, and compatibility rules.

## Testing Guidelines
- Prefer unit tests for repositories, migration, backup/restore, import/export, provider mappers, and sync jobs.
- Build Avalonia directly after `.axaml` changes; library tests alone are not enough.
- Continuity validation uses equivalent isolated data copies; never point two app builds at the same writable live database.

## Commit & Pull Request Guidelines
- Follow conventional commits (e.g., `feat: add project filter`, `fix: handle sync timeout`).
- Include release/changelog updates when shipping versions.
- PRs should describe changes, reference issues, and include screenshots for UI changes.

## Security & Configuration
- This is a public open-source repo. Do not commit local SQLite databases, personal task data, provider cache snapshots, screenshots with private tasks, generated certificates, MSIX/AppPackages outputs, Store-private metadata, or machine-specific files.
- Never commit secrets; use `.env.example` for templates and keep `.env.local` gitignored.
- Use Secret Service through `secret-tool` on Linux and Windows Credential Locker on Windows; never store provider credentials as plaintext or log them.
- Before committing, run `gitleaks detect --source . --verbose`.
- Enable the repo pre-commit hook once per clone: `git config core.hooksPath .githooks`. Don't bypass it with `--no-verify`.
- Schema changes go in code as a versioned migration (bump `user_version`) with tests. Never hand-edit a real user database. Personal Cloud D1 migrations run only through its deploy path, with the owner's OK.

## Agent-Specific Instructions
- Never work on `main`; follow the root file's "Checkouts and Worktrees" rules.
- Obsidian is out of scope unless explicitly brought back into scope.
- Treat the installed Linux app (Snap, .deb or .rpm) and its data as the owner's live daily driver. Don't stop, build over, install, update or relaunch it without explicit OK. Source runs use the Dev channel only (`./dev.sh`, `./dev-cli.sh`); use `OPENZA_TASKS_DEV_DATA_DIR` only for throwaway Dev data.
