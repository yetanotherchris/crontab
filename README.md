# crontab

A .NET 11 command-line tool that brings Unix `crontab` functionality to Windows Task Scheduler. Tasks run non-interactively with hidden windows (no flashing terminal popups). By default, tasks use S4U authentication (no password required; requires running `crontab` as Administrator), with optional `@user` password authentication via Windows Credential Manager for jobs that need mapped drives or UNC shares.

## Features

- Uses standard `crontab -l`, `crontab -e`, `crontab -r` commands
- Supports standard 5-field cron expressions (`* * * * *`) and shorthand schedules (`@reboot`, `@hourly`, `@daily`, `@midnight`, `@weekly`, `@monthly`, `@yearly`, `@annually`)
- Optional `@log` keyword to capture stdout/stderr to `~\.crontab\logs\`
- Optional `@user` keyword for password-based tasks that access authenticated network resources (mapped drives, UNC paths)
- Optional `@catchup` keyword to run missed jobs as soon as possible after the PC wakes or boots (`StartWhenAvailable`)
- File-based editing with automatic sync to Windows Task Scheduler (`\Crontab` folder)
- Stores crontab at `~\.crontab\crontab`

## Installation

### Install via Scoop (Windows)

```powershell
scoop bucket add crontab https://github.com/yetanotherchris/crontab
scoop install crontab
```

## Usage

> **Note:** S4U authentication (default) requires running `crontab` from an elevated (Administrator) terminal.

### List your crontab

```powershell
crontab -l
```

Displays your crontab entries followed by a `Task Execution History` table showing each task's status, last run time, and next run time.

### Edit your crontab

```powershell
crontab -e
```

Opens your crontab file in an editor (`VISUAL`, `EDITOR`, or `notepad.exe`). Changes are validated and synchronized with Windows Task Scheduler when you save and close.

### Remove your crontab

```powershell
crontab -r
crontab -r -y   # skip confirmation prompt
```

Prompts for confirmation (unless `-y` / `--yes` is passed), then removes all associated scheduled tasks and deletes your crontab file.

## Crontab File Format

```
* * * * * [@log] [@user] [@catchup] command [arguments...]
│ │ │ │ │
│ │ │ │ └─ day of week (0–7, 0 and 7 = Sunday)
│ │ │ └─── month (1–12)
│ │ └───── day of month (1–31)
│ └─────── hour (0–23)
└───────── minute (0–59)
```

Special characters:
- `*` - Any value
- `*/n` - Every n units (e.g., `*/15` = every 15 minutes)
- `n-m` - Range (e.g., `1-5` = Monday through Friday)
- `n,m` - List (e.g., `1,15` = 1st and 15th)

Shorthands:
- `@reboot`, `@logon`, `@hourly`, `@daily`, `@midnight`, `@weekly`, `@monthly`, `@yearly`, `@annually`

Keywords (can be combined in any order before the command):
- `@log` - Capture stdout/stderr to `~\.crontab\logs\<task>.log`
- `@user` - Use password-based Task Scheduler logon (stored in Windows Credential Manager) for mapped drives and UNC shares
- `@catchup` - Run the task as soon as possible after a scheduled start is missed (e.g., if the PC was powered off or asleep). Enables Windows Task Scheduler's `StartWhenAvailable` setting; multiple missed occurrences coalesce into a single catch-up run.

Examples:
```cron
0 9 * * * C:\scripts\backup.bat
*/15 * * * * @log powershell.exe -File C:\scripts\check.ps1
0 0,12 * * * "C:\Program Files\MyApp\sync.exe" --mode "fast"
0 2 * * * @log @user robocopy C:\important \\server\backups /MIR
@daily @catchup C:\scripts\nightly.bat
```

## Development

### Build from source

```powershell
dotnet build
dotnet test
dotnet publish src/Crontab.csproj -c Release -r win-x64 --self-contained true
```

### Run directly

```powershell
dotnet run --project src -- [options]
```
