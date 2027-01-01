# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this app is

A WPF (.NET 10, Windows) tray application that scans `~/.claude/projects`, parses each
Claude Code session transcript (`.jsonl`), and presents the conversations as searchable,
project-grouped tiles. Clicking a tile opens Windows Terminal in that conversation's
original working directory and runs `claude --resume <sessionId>`.

## Commands

```powershell
dotnet build                                   # Debug build
dotnet build -c Release                        # Release (DebugType=none)
dotnet run                                      # build + launch (starts hidden in the tray)
dotnet publish -p:PublishProfile=FolderProfile  # single-file, self-contained, win-x64, R2R
```

There is no test project and no linter configured — build is the only gate.

## Architecture

MVVM, but hand-rolled (no MVVM framework). The single window binds to `MainViewModel`;
all real work lives in stateless `static` service classes under `Services/`.

**Data flow (read path):**
`ProjectScanner.Scan` enumerates `~/.claude/projects/<encoded-path>/*.jsonl` →
for each file, `CacheService.TryGet` returns a cached `ConversationInfo` if the file's
last-write-time-ticks **and** size are unchanged, otherwise `JsonlParser.Parse` reads it →
results sorted by `PinOrder` asc, then `LastActivityUtc` desc → surfaced through
`MainViewModel.ConversationsView` (an `ICollectionView` that filters by `SearchBlob` and groups by
`GroupKey`: the `WorkingDirectory`, or `"<pin>" + category` for pinned conversations).

**Pin categories:** user-defined, ordered categories (`PinCategory`, each a name + session ids) live
in their own `pins.json` (`PinService`) — *not* in the parse cache (a cache entry is replaced
whenever its `.jsonl` changes) and *not* in `settings.json`, because older builds rewrite that file
with only the fields they know. Backward compatibility with the single-favorites build runs through
`settings.json`'s `FavoriteSessionIds`: every save mirrors all pinned ids into it, every load folds
favorites not pinned yet into "Favorites" — never remove or rename that field. `AppSettings` keeps
unknown fields via `[JsonExtensionData]`. "Favorites" (`PinService.FavoritesCategory`, reserved
name) is a built-in category: the tile's star toggles it in one click, it is always first and
can't be renamed/moved/deleted. The tile's tag button opens a menu of the user's own categories,
built in `MainWindow.xaml.cs` because its entries are dynamic. A session sits in at most one
category (Favorites included); a category left empty is dropped. `ApplyPins` stamps
`PinCategory` / `PinOrder` on every conversation after each scan and change (Favorites 0, user
categories after it in list order); sorting by `PinOrder` is what stacks the pin groups on top
(groups follow the order of their first item). Pinned conversations are exempt from the search
result cap. Pin group headers detect themselves via `Items[0].IsPinned` / `Items[0].IsInCustomCategory`.

Scanning runs on a background thread (`Task.Run`) and parses files in parallel
(`Parallel.ForEach`). The parse result cache is persisted to
`%LOCALAPPDATA%\ClaudeCodeExplorer\cache.json`; `ConversationInfo` must stay
System.Text.Json-serializable because it *is* the cache record (note the `[JsonIgnore]`
`SearchBlob`).

**Data flow (actions):** `MainViewModel` commands delegate to `TerminalLauncher`
(resume / open terminal / open in Explorer), to `SessionTransfer` (export/import session
bundles as zip: raw `.jsonl` + `manifest.json` with each session's original working
directory — import restores under `ProjectsRoot/EncodeFolder(cwd)` so `claude --resume`
resolves on the receiving machine; source folders that exist there are restored
as-is and never asked for, missing ones go through `BuildFolderMapping` → the
`FolderMappingDialog` grid where the user can pick a destination per folder or
leave a row unmapped (warning before OK, then those sessions are skipped); a
remapped session is stored under `EncodeFolder(dest)` with every `cwd` field in
the transcript rewritten — no history of old paths; pins/settings stay
machine-local) and to local
`Delete`. Everything the user triggers is wrapped in `Run(...)` which shows exceptions
as a `MessageBox`.

**Transcript parsing (`JsonlParser`) — the domain-specific core:**
- Each `.jsonl` line is an independent JSON object; malformed / half-written lines are
  skipped, never fatal (files may be mid-write by a live Claude Code session).
- Only `type == "user" | "assistant"` lines count as messages; `type == "summary"` lines
  carry Claude's own conversation titles, keyed by `leafUuid`.
- **Title precedence:** summary matching the final message's `uuid` → most recent summary →
  first "real" user message → `"(no messages)"`. First-user-message detection skips `isMeta`
  lines and text starting with `<command-`, `<local-command`, or `Caveat:`.
- `WorkingDirectory` / `GitBranch` come from the `cwd` / `gitBranch` fields inside the
  transcript, not from the folder name. The `~/.claude/projects` folder name is a *flattened
  encoding* of the path and is only a fallback.

**Resume mechanics (`TerminalLauncher`):** `claude --resume <id>` only resolves a session
when launched from its original working directory (the path is encoded into the storage
folder name). If that directory was deleted, `Resume` recreates it (empty) so the path
matches again; if even that fails it opens a terminal in the home folder and explains why.
`wt.exe` is preferred, with a plain `powershell.exe` fallback.

**Delete:** removes the `.jsonl` from disk, then `TryRemoveEmptyProjectFolder` deletes the
now-empty storage folder — but *only* if it sits directly under `ProjectScanner.ProjectsRoot`
(guard against deleting anything else).

## Tray & lifecycle (`App.xaml.cs`)

App.xaml has **no `StartupUri`** — `App.OnStartup` builds the window manually and the app
lives in the system tray:
- `ShutdownMode = OnExplicitShutdown`; closing or minimizing the window **hides to tray**
  rather than exiting (`OnWindowClosing` cancels close, `_exiting` flag gates real shutdown).
- Autostart is a per-user `...\CurrentVersion\Run` registry value (`StartupService`),
  offered once via `SettingsService` first-run flags; the `--tray` arg is passed on autostart.
- `ThemeManager` picks Light/Dark from `AppsUseLightTheme` in the registry and swaps the
  merged `Themes/Light.xaml` / `Themes/Dark.xaml` dictionary live on `UserPreferenceChanged`.
  All colors in XAML are `DynamicResource` brush keys defined in those two dictionaries.

## Gotchas

- **WinForms is enabled only for the tray icon** (`NotifyIcon`). The `.csproj` deliberately
  removes the `System.Windows.Forms` and `System.Drawing` implicit usings so bare names like
  `Application`, `MessageBox`, `WindowState` resolve to **WPF**. Reference WinForms via the
  `WinForms` alias (`using WinForms = System.Windows.Forms;`) and fully-qualified
  `System.Drawing.*` types — do not add those namespaces to global usings.
- Nullable and ImplicitUsings are both `enable`.
