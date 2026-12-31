$ErrorActionPreference = 'Stop'

$e2eRoot = 'C:\e2e'
$crontabExe = Join-Path $e2eRoot 'crontab.exe'
$logFile = Join-Path $e2eRoot 'e2e.log'
$resultsFile = Join-Path $e2eRoot 'results.json'
$doneFlag = Join-Path $e2eRoot 'done.flag'

$tests = [System.Collections.Generic.List[object]]::new()
$fatalError = $null

function Log([string]$msg) {
    $line = "[$(Get-Date -Format 'HH:mm:ss')] $msg"
    Add-Content -Path $logFile -Value $line -Encoding UTF8
    Write-Host $line
}

function Run-Test([string]$name, [scriptblock]$body) {
    Log "RUN  $name"
    try {
        & $body
        Log "PASS $name"
        $tests.Add([pscustomobject]@{ Name = $name; Passed = $true; Error = $null })
    }
    catch {
        Log "FAIL $name : $($_.Exception.Message)"
        $tests.Add([pscustomobject]@{ Name = $name; Passed = $false; Error = $_.Exception.Message })
    }
}

function Assert-True([bool]$cond, [string]$message) {
    if (-not $cond) { throw "Assertion failed: $message" }
}

try {
    Log "Starting crontab E2E tests inside Windows Sandbox as $(whoami)"

    # Prepare a helper executable inside a directory WITH SPACES to test quoted path + quoted arg preservation
    $spacedDir = 'C:\e2e\My App Dir'
    New-Item -ItemType Directory -Path $spacedDir -Force | Out-Null
    $markerFile = 'C:\e2e\job-marker.txt'
    $helperBat = Join-Path $spacedDir 'echo-test.cmd'
    @"
@echo off
echo ARG1=%~1
echo ARG1=%~1 > "$markerFile"
"@ | Set-Content -Path $helperBat -Encoding ASCII

    # Prepare fake editors for non-interactive `crontab -e`
    $invalidEditor = 'C:\e2e\editor-invalid.cmd'
    @"
@echo off
(
  echo # invalid crontab test
  echo 65 0 * * * cmd.exe /c echo bad
) > "%~1"
"@ | Set-Content -Path $invalidEditor -Encoding ASCII

    $validEditor = 'C:\e2e\editor-valid.cmd'
    @"
@echo off
(
  echo # E2E test crontab
  echo 0 0,12 * * * cmd.exe /c echo twice-daily
  echo 0 9 * * * @log "$helperBat" "hello world"
  echo @daily @catchup powershell.exe -NoProfile -Command "[System.DateTime]::Now"
) > "%~1"
"@ | Set-Content -Path $validEditor -Encoding ASCII

    Run-Test 'List empty crontab exits 0' {
        $out = & $crontabExe -l 2>&1 | Out-String
        Assert-True ($LASTEXITCODE -eq 0) "Expected exit 0, got $LASTEXITCODE. Output: $out"
        Assert-True ($out -match 'No crontab') "Expected 'No crontab', got: $out"
    }

    Run-Test 'Conflicting options (-l -e) exit non-zero' {
        $out = & $crontabExe -l -e 2>&1 | Out-String
        Assert-True ($LASTEXITCODE -eq 2) "Expected exit 2, got $LASTEXITCODE. Output: $out"
    }

    Run-Test 'Edit with invalid cron line fails and does not create tasks' {
        $env:EDITOR = $invalidEditor
        $out = & $crontabExe -e 2>&1 | Out-String
        Assert-True ($LASTEXITCODE -eq 1) "Expected exit 1, got $LASTEXITCODE. Output: $out"
        $tasks = Get-ScheduledTask -TaskPath '\Crontab\' -ErrorAction SilentlyContinue
        Assert-True (-not $tasks) "Expected no tasks in \Crontab\, found: $($tasks.TaskName -join ', ')"
    }

    Run-Test 'Edit with valid entries registers multi-trigger, @log quoted-path, and @daily tasks' {
        $env:EDITOR = $validEditor
        $out = & $crontabExe -e 2>&1 | Out-String
        Assert-True ($LASTEXITCODE -eq 0) "Expected exit 0, got $LASTEXITCODE. Output: $out"

        $tasks = @(Get-ScheduledTask -TaskPath '\Crontab\')
        Assert-True ($tasks.Count -eq 3) "Expected 3 tasks in \Crontab\, got $($tasks.Count)"

        $twiceDaily = $tasks | Where-Object { $_.TaskName -like 'cron-cmd-*' } | Select-Object -First 1
        Assert-True ($null -ne $twiceDaily) "Expected cron-cmd-* task"
        Assert-True ($twiceDaily.Triggers.Count -eq 2) "Expected 2 triggers for '0 0,12 * * *', got $($twiceDaily.Triggers.Count)"
        Assert-True (-not $twiceDaily.Settings.StartWhenAvailable) "Expected StartWhenAvailable=False when @catchup is omitted"

        $dailyTask = $tasks | Where-Object { $_.TaskName -like 'cron-powershell-*' } | Select-Object -First 1
        Assert-True ($null -ne $dailyTask) "Expected cron-powershell-* task"
        Assert-True ($dailyTask.Triggers[0].StartBoundary -match 'T00:00:00') "Expected @daily StartBoundary at midnight, got $($dailyTask.Triggers[0].StartBoundary)"
        Assert-True ($dailyTask.Settings.StartWhenAvailable) "Expected StartWhenAvailable=True for @catchup task"
    }

    Run-Test 'List displays raw brackets without double-escaping and shows Task Execution History' {
        $out = & $crontabExe -l 2>&1 | Out-String
        Assert-True ($LASTEXITCODE -eq 0) "Expected exit 0, got $LASTEXITCODE. Output: $out"
        Assert-True ($out.Contains('[System.DateTime]::Now')) "Expected unescaped '[System.DateTime]::Now' in output: $out"
        Assert-True (-not $out.Contains('[[System.DateTime]]')) "Output double-escaped brackets: $out"
        Assert-True ($out -match 'Task Execution History') "Expected Task Execution History table in output"
    }

    Run-Test 'Scheduled Task executes @log job with spaces in path and quoted args via Task Scheduler' {
        $logTask = Get-ScheduledTask -TaskPath '\Crontab\' | Where-Object { $_.TaskName -like 'cron-echo-test-*' } | Select-Object -First 1
        Assert-True ($null -ne $logTask) "Expected cron-echo-test-* task"

        Start-ScheduledTask -TaskPath '\Crontab\' -TaskName $logTask.TaskName

        $deadline = (Get-Date).AddSeconds(30)
        while ((Get-Date) -lt $deadline) {
            if (Test-Path $markerFile) { break }
            Start-Sleep -Milliseconds 500
        }

        Assert-True (Test-Path $markerFile) "Scheduled task did not create marker file $markerFile"
        $markerContent = (Get-Content $markerFile -Raw).Trim()
        Assert-True ($markerContent -eq 'ARG1=hello world') "Expected 'ARG1=hello world', got '$markerContent'"

        # Wait briefly for log file flush
        $jobLog = Join-Path $env:USERPROFILE ".crontab\logs\$($logTask.TaskName).log"
        $deadline = (Get-Date).AddSeconds(15)
        while ((Get-Date) -lt $deadline) {
            if ((Test-Path $jobLog) -and ((Get-Content $jobLog -Raw) -match 'Completed with exit code: 0')) { break }
            Start-Sleep -Milliseconds 300
        }

        Assert-True (Test-Path $jobLog) "Expected log file at $jobLog"
        $jobLogContent = Get-Content $jobLog -Raw
        Assert-True ($jobLogContent -match 'ARG1=hello world') "Expected stdout in log, got: $jobLogContent"
        Assert-True ($jobLogContent -match 'Completed with exit code: 0') "Expected completion line in log, got: $jobLogContent"
    }

    Run-Test 'Remove (-r -y) deletes all scheduled tasks and crontab file' {
        $out = & $crontabExe -r -y 2>&1 | Out-String
        Assert-True ($LASTEXITCODE -eq 0) "Expected exit 0, got $LASTEXITCODE. Output: $out"

        $remaining = @(Get-ScheduledTask -TaskPath '\Crontab\' -ErrorAction SilentlyContinue)
        Assert-True ($remaining.Count -eq 0) "Expected 0 remaining tasks, found $($remaining.Count). Output: $out"

        $crontabFile = Join-Path $env:USERPROFILE '.crontab\crontab'
        Assert-True (-not (Test-Path $crontabFile)) "Expected $crontabFile to be deleted"
    }
}
catch {
    $fatalError = $_.Exception.Message
    Log "FATAL: $fatalError"
}
finally {
    $passed = @($tests | Where-Object { $_.Passed }).Count
    $failed = @($tests | Where-Object { -not $_.Passed }).Count
    $summary = [pscustomobject]@{
        Total      = $tests.Count
        Passed     = $passed
        Failed     = $failed
        FatalError = $fatalError
        Tests      = $tests
    }
    $summary | ConvertTo-Json -Depth 5 | Set-Content -Path $resultsFile -Encoding UTF8
    Log "Finished: $passed/$($tests.Count) passed, $failed failed."
    Set-Content -Path $doneFlag -Value 'done' -Encoding ASCII
}
