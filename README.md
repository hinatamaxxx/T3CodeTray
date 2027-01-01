# T3 Code Tray Companion (`T3CodeTray`)

**English** | [日本語 (README.ja.md)](./README.ja.md)

> **Unofficial Windows Companion App** — This is an independent, community-built open-source tool and is **not affiliated with, endorsed by, or officially connected to Ping Labs / T3 Tools / T3 Code**. All product names and trademarks belong to their respective owners.

A lightweight Windows companion app (.NET 10 / Windows 10 & 11) for desktop [T3 Code (`pingdotgg/t3code`)](https://github.com/pingdotgg/t3code) — **zero global input hooks, minimal registry footprint, and without modifying any T3 Code binaries or files**.

The UI automatically follows your Windows display language (**English** / **Japanese**) and can also be overridden via `config.json`.

## Alignment with Official T3 Code (`0.1.19+` / January 2027)

Starting with the latest T3 Code releases, features that have shipped natively in T3 Code are **removed from `T3CodeTray` and delegated to T3 Code itself**:

- **Close to Tray (`keepRunningInTray`)** → **Delegated to T3 Code** (`Settings → Labs → Keep running in tray`, merged in [PR #65805](https://github.com/pingdotgg/t3code/pull/65805)). Global `WH_MOUSE_LL`/`WH_KEYBOARD_LL` hooks have been completely removed from `T3CodeTray`.
- **Provider / AI CLI Auto-Updates (`autoUpdateProviders`)** → **Delegated to T3 Code** (`Settings → Providers → Automatically update provider CLIs`).
- **Continue Interrupted Threads (`continueThreadsAfterServerUpdate`)** → **Delegated to T3 Code** (enabled by default; automatically resumes interrupted threads after an update, crash, or machine restart). `AgentRecoveryManager` has been removed from `T3CodeTray`.

### What `T3CodeTray` Focuses On (Not Yet in Desktop T3 Code)

1. **Opt-In Windows Sign-In Autostart & Hidden Launch (Minimal Registry Footprint)**
   - **Default install and normal operation write zero registry keys.** No `HKCU\...\Uninstall` entry is created.
   - Enable **Launch at Windows sign-in** in the tray menu (or pass `-Autostart` to `install.ps1`) to write a single `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` value, which is removed immediately when toggled off or uninstalled.
   - Starts T3 Code quietly hidden in the background so it sits cleanly in T3 Code's own system tray.
2. **Clean-Quit-Aware Crash Auto-Restart**
   - Tracks T3 Code's main browser process handle and exit code: **clean quits (`exit code 0`, such as clicking Quit in T3 Code's own tray menu) do NOT trigger auto-restart**.
   - Unexpected crashes (non-zero exit code) automatically relaunch T3 Code with exponential backoff and crash-loop protection, letting T3 Code's own `continueThreadsAfterServerUpdate` resume interrupted work.
3. **Idle-, Voice-, and Input-Safe T3 Code Auto-Updates (Compatible with Official `keepRunningInTray`)**
   - Until upstream [PR #53055](https://github.com/pingdotgg/t3code/pull/53055) lands, `T3CodeTray` checks `%LOCALAPPDATA%\t3code-updater\pending` and GitHub Releases (`nightly` / `latest`) and applies updates only when T3 Code is confirmed completely idle.
   - **Read-only SQLite active-work monitoring** (`~/.t3/userdata/statev2.sqlite`, `Mode=ReadOnly;Pooling=False;PRAGMA query_only=1`): monitors runs, run attempts, subagents (including undelivered completion delivery), provider turns, active provider threads, pending approval/question requests, launch workflows, outbox effects, workflow runs/steps, and still-running background `tool_call` nodes.
   - **Voice recording & user interaction guard**: Uses Windows Core Audio WASAPI (`eCapture`) + `GetForegroundWindow` + `GetLastInputInfo` to block restarts during T3 Code voice recording, external dictation while focused, post-recording cooldown (60s), active foreground use (180s), and brief Alt+Tab switches (60s).
   - **Pre-close integrity verification**: Verifies **SHA-512** and **Windows Authenticode signature** (`WinVerifyTrust`, publisher `T3 Tools Inc` / `app-update.yml`) **before** closing T3 Code and again before running the official NSIS installer silently (`--updated /S`).
   - **Native tray compatibility**: Detects `keepRunningInTray: true` in `~/.t3/userdata/client-settings.json` so managed auto-update, manual restart, and full quit work smoothly even when T3 Code's native tray intercepts `WM_CLOSE`.

## Configuration (`%LOCALAPPDATA%\T3CodeTray\config.json`)

> Note: `config.json` is loaded on startup. If you edit it manually (e.g., to set `Language`), exit the tray helper first and relaunch it so menu toggles don't overwrite your edit. Legacy config keys (`CloseToTray`, `AutoUpdateAiClis`, `AutoResumeInterruptedAgents`, etc.) are safely ignored.

| Key | Default | Range | Description |
| --- | --- | --- | --- |
| `Language` | `null` | `"en"`, `"ja"`, `null` | UI language override (`null` follows Windows UI language) |
| `StartInTray` | `true` | | Hide T3 Code's initial window on launch |
| `AutoRestartOnCrash` | `true` | | Automatically restart T3 Code after non-zero crash exits |
| `AutoUpdateT3Code` | `true` | | Automatically apply T3 Code updates when idle & safe |
| `T3UpdateCheckIntervalMinutes` | `60` | 10–1440 | Update check interval (minutes) |
| `IdleGraceSecondsBeforeUpdate` | `30` | 30–600 | Continuous confirmed-idle seconds required before applying |
| `ForegroundUserIdleSeconds` | `180` | 30–1800 | Required keyboard/mouse idle seconds while T3 Code is foreground |
| `RecentFocusGraceSeconds` | `60` | 10–600 | Cooldown seconds after leaving T3 Code focus or stopping voice recording |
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

1. **Start Menu** → `T3 Code Tray` → **Uninstall T3 Code Tray**
2. Right-click the tray icon → **Uninstall...**
3. Run `powershell -ExecutionPolicy Bypass -File .\uninstall.ps1` (pass `-KeepConfig` to preserve config/logs)

## License

[MIT License](./LICENSE) — Released as a non-commercial community open-source project. No T3 Code binaries or icon assets are bundled; the tray icon is read from your local T3 Code installation at runtime.
