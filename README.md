# T3 Code Tray Companion (`T3CodeTray`)

**English** | [日本語 (README.ja.md)](./README.ja.md)

> **Unofficial Windows Companion App** — This is an independent, community-built open-source tool and is **not affiliated with, endorsed by, or officially connected to Ping Labs / T3 Tools / T3 Code**. All product names and trademarks belong to their respective owners.

A lightweight Windows companion app (.NET 10 / Windows 10 & 11) that adds system-tray residency, opt-in sign-in autostart, idle/voice/input-safe auto-updates, crash auto-restart with interrupted-agent recovery, and idle-only AI CLI updates to desktop [T3 Code (`pingdotgg/t3code`)](https://github.com/pingdotgg/t3code) — **without modifying any T3 Code binaries or files**.

The UI automatically follows your Windows display language (**English** / **Japanese**) and can also be overridden via `config.json`.

## Upstream `pingdotgg/t3code` Status (as of December 2026)

Several overlapping capabilities are already landing or in development upstream in [pingdotgg/t3code](https://github.com/pingdotgg/t3code):

- **Close to Tray**: Merged upstream in [PR #65805](https://github.com/pingdotgg/t3code/pull/65805) (`Settings → Labs → Keep running in tray`).
  - **Important note on coexistence**: When upstream T3 Code's `Keep running in tray` is enabled, T3 Code intercepts `WM_CLOSE` to hide itself instead of quitting, which prevents `T3CodeTray`'s **auto-update, restart, and full quit** actions from closing T3 Code. If you use `T3CodeTray`, keep upstream `Keep running in tray` **OFF** (default). If you only want close-to-tray, the built-in upstream option is all you need.
- **Idle-aware automatic updates (blocking during active turns, recordings, and recent input)**: In progress upstream in [PR #53055](https://github.com/pingdotgg/t3code/pull/53055) (and quit-protection for active agents in [PR #63532](https://github.com/pingdotgg/t3code/pull/63532)).
- **What `T3CodeTray` adds today**: A ready-to-use bridge until upstream auto-update lands on Windows, plus features not yet in desktop T3 Code: **Windows sign-in autostart**, **crash auto-restart with automatic resume of interrupted agent threads**, and **idle-only AI CLI updates** (`claude`, `codex`, `agy`, `grok`).

## Features

1. **Native Windows System Tray Residency (Auto Dark/Light Theme)**
   - Uses a native Win32 popup menu (`CreatePopupMenu` / `TrackPopupMenuEx`) that follows Windows 11 Light/Dark theme automatically.
   - Left-click the tray icon to toggle T3 Code visibility.
2. **Opt-In Windows Sign-In Autostart (Minimal Registry Footprint)**
   - **Default install and normal operation write zero registry keys.** No `HKCU\...\Uninstall` entry is created.
   - Only when you explicitly enable **Launch at Windows sign-in** in the tray menu (or pass `-Autostart` to `install.ps1`) does it write a single value in `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, which is removed immediately when toggled off or uninstalled.
3. **Close to Tray (`×` Button & `Alt+F4`)**
   - Uses standard out-of-process Windows low-level hooks (`WH_MOUSE_LL` / `WH_KEYBOARD_LL`) + `WM_NCHITTEST (HTCLOSE)` — no DLL injection and no `app.asar` patching.
   - To exit completely, right-click the tray icon → **Quit T3 Code and tray**.
4. **Crash Auto-Restart (Updater-Aware)**
   - Monitors unexpected exits with exponential backoff and crash-loop protection.
   - Detects T3 Code's own updater / NSIS installers so it pauses supervision while an update is running.
5. **Idle-, Voice-, and Input-Safe T3 Code Auto-Updates**
   - Checks pending updates in `%LOCALAPPDATA%\t3code-updater\pending` first (reusing verified downloads), then GitHub Releases (`pingdotgg/t3code`, respecting `nightly` / `latest` channel).
   - **Read-only SQLite active-work monitoring** (`~/.t3/userdata/statev2.sqlite` with `Mode=ReadOnly;Pooling=False;PRAGMA query_only=1`): waits until all active runs, run attempts, subagents (including undelivered results), provider turns, active provider threads, pending approval/question requests, launch workflows, outbox effects, workflow runs/steps, and still-running background `tool_call` nodes are 0 continuously for `IdleGraceSecondsBeforeUpdate` (default 30s). If the DB cannot be read, it fails safe (busy).
   - **Voice recording & user interaction guard**: Uses standard Windows Core Audio WASAPI (`eCapture`) + `GetForegroundWindow` + `GetLastInputInfo` to block restarts during T3 Code voice recording, external voice dictation while T3 Code is focused, post-recording cooldown (default 60s), active foreground use (default 180s idle threshold), and brief Alt+Tab switches (default 60s). Re-verifies version, active work, and user/audio state right before sending `WM_CLOSE`.
   - **Signature & hash verification**: Verifies both **SHA-512** and **Windows Authenticode signature** (`WinVerifyTrust`, publisher `T3 Tools Inc` / `app-update.yml`) before running the official NSIS installer silently (`--updated /S`), and confirms the installed binary version actually advanced afterward. Failed/no-op versions are not auto-retried repeatedly.
6. **Interrupted Agent Auto-Recovery**
   - Tracks active top-level thread IDs in `%LOCALAPPDATA%\T3CodeTray\recovery-snapshot.json`.
   - After a crash restart or manual "Apply now" update, waits for T3 Code's local server (`server-runtime.json`, normalizing `0.0.0.0` / `::` to `127.0.0.1`) and sends a resume prompt via `~/.t3/bin/t3.cmd thread send <threadId>` only to threads that became `interrupted` / `failed` and are not already running.
7. **Idle-Only AI CLI Auto-Updates (`claude`, `codex`, `agy`, `grok`)**
   - Runs `<cli> update` (with WinGet fallback when applicable) hidden in the background only while T3 Code is confirmed idle, deferring any remaining CLIs if work starts.

## Configuration (`%LOCALAPPDATA%\T3CodeTray\config.json`)

> Note: `config.json` is loaded on startup. If you edit it manually (e.g., to set `Language`), exit the tray helper first and relaunch it so menu toggles don't overwrite your edit.

| Key | Default | Range | Description |
| --- | --- | --- | --- |
| `Language` | `null` | `"en"`, `"ja"`, `null` | UI language override (`null` follows Windows UI language) |
| `StartInTray` | `true` | | Launch T3 Code hidden in the system tray |
| `CloseToTray` | `true` | | Hide T3 Code on `×` / `Alt+F4` instead of exiting |
| `AutoRestartOnCrash` | `true` | | Automatically restart T3 Code after unexpected exit |
| `AutoUpdateT3Code` | `true` | | Automatically apply T3 Code updates when idle & safe |
| `T3UpdateCheckIntervalMinutes` | `60` | 10–1440 | Update check interval (minutes) |
| `IdleGraceSecondsBeforeUpdate` | `30` | 30–600 | Continuous confirmed-idle seconds required before applying |
| `ForegroundUserIdleSeconds` | `180` | 30–1800 | Required keyboard/mouse idle seconds while T3 Code is foreground |
| `RecentFocusGraceSeconds` | `60` | 10–600 | Cooldown seconds after leaving T3 Code focus or stopping voice recording |
| `AutoResumeInterruptedAgents` | `true` | | Ask interrupted threads to resume after a restart |
| `AutoUpdateAiClis` | `true` | | Automatically update configured AI CLIs when idle |
| `AiCliUpdateIntervalHours` | `6` | 1–168 | AI CLI update check interval (hours) |
| `AiCliTargets` | `["claude","codex","agy","grok"]` | | CLI command names resolved on `PATH` |
| `CustomT3HomeDir` | `null` | | Override T3 home directory (default: `%USERPROFILE%\.t3`) |

## Requirements, Build & Install

- **OS**: Windows 10 / 11 (x64 / ARM64)
- **Build Requirement**: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

```powershell
# Run unit tests
dotnet run --project .\tests\T3CodeTray.Tests\T3CodeTray.Tests.csproj

# Build & install to %LOCALAPPDATA%\T3CodeTray (zero registry writes)
powershell -ExecutionPolicy Bypass -File .\install.ps1

# Optional: also enable Windows sign-in autostart (single HKCU Run entry)
powershell -ExecutionPolicy Bypass -File .\install.ps1 -Autostart
```

## Uninstall (Does Not Affect T3 Code)

Choose any of the following (removes `T3CodeTray`, its config/logs, Start Menu shortcuts, and any autostart entry):
1. **Start Menu** → `T3 Code Tray` → **Uninstall T3 Code Tray**
2. Right-click the tray icon → **Uninstall...**
3. Run `powershell -ExecutionPolicy Bypass -File .\uninstall.ps1` (pass `-KeepConfig` to preserve config/logs)

## License

[MIT License](./LICENSE) — Released as a non-commercial community open-source project. No T3 Code binaries or icon assets are bundled; the tray icon is read from your local T3 Code installation at runtime.
