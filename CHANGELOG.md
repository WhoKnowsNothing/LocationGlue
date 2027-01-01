# Changelog

All notable changes to LocationGlue are documented here.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

---

## [1.2.1] — 2027-01-02

### Fixed

- **No more Explorer restart on uninstall/reinstall.** Removed the forced `explorer.exe` kill/restart; open File Explorer windows are no longer closed and the taskbar no longer blinks.
- **Fresh install no longer runs the uninstall path.** `Setup` install now only stops stale instances before creating the task.
- **Single instance enforced.** `run` uses a named mutex, and the scheduled task sets `MultipleInstancesPolicy` to `IgnoreNew`; duplicate launches exit quietly.
- **Lower idle wake-up rate.** The watcher health check now runs every 10 s instead of every 1 s; shutdown signaling and location updates remain event-driven and immediate.
- **Bounded retry backoff when location is disabled.** Watcher restarts now back off from 3 s up to 60 s instead of retrying every ~3 s forever.
- **Correct private memory reporting.** `status` now uses `PrivateMemorySize64` (shown with one decimal) instead of the working set.
- **Watcher state is observable.** The running instance publishes its `GeoPositionStatus` through named shared memory; `status` reports `Active (Ready)`, `Initializing`, `NoData`, or `Unavailable` with a hint when Location Services are disabled.
- **`status` and uninstall only track the real watcher.** The watcher publishes its PID and status through named shared state; helper invocations (`setup`/`status`/`install`/`uninstall`) are never reported or terminated, and no process-name or WMI scanning is needed.
- **Legacy Startup shortcut cleanup implemented in the C# installer**, matching the PowerShell script and documentation.
- **Watcher survives closing the terminal that launched it.** `run` calls `FreeConsole` and never attaches to a parent console, so closing a terminal/Setup window no longer terminates the background watcher. Ctrl+C handling was removed; stop it via uninstall or the named shutdown event.

### Changed

- **Version string centralized** in a single `Version` constant (now `1.2.1`).
- **PowerShell uninstaller now signals graceful shutdown** before force-killing stragglers.
- **Documentation corrected:** removed the nonexistent "30-min interval" claim, updated binary size to 19.0 KB and measured private memory to ~17 MB, and added `System.Core.dll` to the build command.

---

## [1.2.0] — 2026-06-04

### Changed

- **Auto-start: Task Scheduler replaces Startup folder shortcut.** More reliable — Startup folder can be delayed/skipped by Windows 11; Task Scheduler `At logon` trigger is guaranteed.
- **`-target:winexe` replaces `-target:exe`.** No more console window. The process runs silently in the background with zero visible UI.

### Added

- **Legacy shortcut cleanup.** Install now auto-removes any leftover Startup folder shortcut from v1.1.x.
- **Scheduled task XML template.** Uses `schtasks /create /xml` for robust quoting (paths with spaces).

### Fixed

- **Startup window flash.** v1.1.2's console subsystem caused a visible window at every logon — gone now.
- **Auto-start reliability.** Task Scheduler is not subject to the same delays/skips as the Startup folder.

---

## [1.1.2] — 2026-06-04

### Changed

- **Renamed** `LocationSteady` → `LocationGlue` across all files, binaries, and documentation. The project IS called LocationGlue now.
- **`-target:exe`** replaces `-target:winexe` — console output (status, logs) is now visible in the terminal.

### Added

- **Graceful shutdown via named `EventWaitHandle`.** Uninstall now signals the running instance to cleanly `Stop()` + `Dispose()` the `GeoCoordinateWatcher`, releasing the location session properly so Windows updates the tray icon immediately — **no reboot required.**
- **Explorer restart on uninstall.** Forces the taskbar to re-read location icon state, ensuring the icon disappears instantly after uninstall.
- **Enriched `status` command.** Now shows version, auto-start status with shortcut path, per-instance PID / start time / uptime / private memory, and total running count.

### Fixed

- **Uninstaller killed itself.** `Process.GetProcessesByName` now filters out the uninstaller's own PID so shortcut removal and explorer restart actually execute.
- **Icon description** in `research.md` corrected from "circle/dot" to "arrow."

---

## [1.1.1] — 2026-06-04

### Removed

- **`build.cmd`** — No longer needed. The compiled `LocationGlue.exe` is shipped directly in the repo. Developers can use the documented `csc.exe` one-liner to recompile from source.

## [1.1.0] — 2026-06-03

### Changed

- **`Setup.cmd`** — NEW smart entry point. Auto-detects install state and offers install, uninstall, status, or reinstall in a single menu.
- **`install.bat`** — Rewritten to call `LocationGlue.exe` directly (no PowerShell dependency). Better error handling, auto-finds exe in multiple paths.
- **`uninstall.bat`** — Rewritten with thorough cleanup: kill processes, remove shortcut, offer to delete all program files.
- **`InstallGlue.ps1`** — Marked as alternative method for PowerShell users. Primary UX is now `Setup.cmd` + `.bat` files.
- **README** — Updated to promote `Setup.cmd` as the primary one-click entry point.

### Fixed

- `install.bat` / `uninstall.bat` no longer fail if `InstallGlue.ps1` is missing — they call the exe directly.
- `uninstall.bat` now can uninstall even if `LocationGlue.exe` has been deleted (falls back to direct shortcut removal).

---

## [1.0.0] — 2026-06-03

### Added

- Initial release
- `LocationGlue.exe` — .NET Framework 4.8 background process that maintains a persistent `GeoCoordinateWatcher` session to keep the Windows 11 location icon always visible
- `InstallGlue.ps1` — PowerShell installer with `install`, `uninstall`, and `status` commands
- `install.bat` / `uninstall.bat` — one-click convenience wrappers for non-technical users
- `build.cmd` — one-command build using the built-in Windows C# compiler (`csc.exe`)
- Research documentation covering 5+ approaches to suppressing the location icon

[1.0.0]: https://github.com/example/LocationGlue/releases/tag/v1.0.0
