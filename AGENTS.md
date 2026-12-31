# Agent Instructions

## Build & Unit Tests

- Build: `dotnet build crontab.sln -c Release`
- Unit tests: `dotnet test crontab.sln -c Release`

## Local E2E Tests (Windows Sandbox Required)

- **Windows Sandbox (`wsb.exe` or `WindowsSandbox.exe`) is required to run the local E2E tests.** `run-e2e.ps1` automatically prefers headless `wsb.exe` (via `wsb start`/`exec`/`stop`) when installed and falls back to `WindowsSandbox.exe`.
- The E2E suite tests real Windows Task Scheduler registration (S4U logon, `\Crontab` folder, multi-trigger cron schedules, `Start-ScheduledTask` execution, `@log` capture, quoted paths with spaces, and `crontab -l` / `-e` / `-r` flows) inside an isolated Windows Sandbox VM so the host machine's Task Scheduler is never modified.
- Run the E2E suite from the repository root:
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File tests/e2e/run-e2e.ps1
  ```
- Pass `-SkipPublish` if `src/bin/Release/net11.0-windows/win-x64/publish/crontab.exe` is already up to date, or `-TimeoutSeconds 240` if the sandbox needs longer to boot.
