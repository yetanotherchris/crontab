param(
    [switch]$SkipPublish,
    [int]$TimeoutSeconds = 180
)

$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$publishDir = Join-Path $repoRoot 'src\bin\Release\net11.0-windows\win-x64\publish'
$publishedExe = Join-Path $publishDir 'crontab.exe'

# Locate headless Windows Sandbox CLI (wsb.exe) first, falling back to WindowsSandbox.exe
$wsbExe = (Get-Command wsb.exe -ErrorAction SilentlyContinue | Select-Object -First 1).Source
if (-not $wsbExe) {
    $localWsb = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\wsb.exe'
    if (Test-Path $localWsb) {
        $wsbExe = $localWsb
    }
}

$sandboxCmd = $null
if (-not $wsbExe) {
    $sandboxCmd = Get-Command WindowsSandbox.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $sandboxCmd) {
        throw "Windows Sandbox (wsb.exe or WindowsSandbox.exe) is not installed. Enable the 'Windows Sandbox' optional Windows feature to run E2E tests."
    }
}

$sandboxProcessNames = @('WindowsSandboxRemoteSession', 'WindowsSandboxClient', 'WindowsSandbox')

# When falling back to GUI WindowsSandbox.exe, refuse to run if another instance is already active
if (-not $wsbExe -and (Get-Process -Name $sandboxProcessNames -ErrorAction SilentlyContinue)) {
    throw "A Windows Sandbox instance is already running. Close it before running the E2E tests."
}

if (-not $SkipPublish) {
    Write-Host "Publishing self-contained crontab.exe for Windows Sandbox..." -ForegroundColor Cyan
    & dotnet publish (Join-Path $repoRoot 'src\Crontab.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }
}

if (-not (Test-Path $publishedExe)) {
    throw "Published binary not found at $publishedExe"
}

$stagingDir = Join-Path ([System.IO.Path]::GetTempPath()) ("crontab-e2e-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null

$launchedGuiSandbox = $false
$wsbSandboxId = $null

try {
    Copy-Item -Path $publishedExe -Destination (Join-Path $stagingDir 'crontab.exe') -Force
    Copy-Item -Path (Join-Path $PSScriptRoot 'sandbox-e2e.ps1') -Destination (Join-Path $stagingDir 'sandbox-e2e.ps1') -Force

    $escapedStagingDir = [System.Security.SecurityElement]::Escape($stagingDir)
    $doneFlag = Join-Path $stagingDir 'done.flag'
    $logFile = Join-Path $stagingDir 'e2e.log'
    $resultsFile = Join-Path $stagingDir 'results.json'

    if ($wsbExe) {
        $wsbConfig = "<Configuration><VGpu>Disable</VGpu><Networking>Disable</Networking><MappedFolders><MappedFolder><HostFolder>$escapedStagingDir</HostFolder><SandboxFolder>C:\e2e</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder></MappedFolders></Configuration>"
        Write-Host "Starting headless Windows Sandbox ($wsbExe)..." -ForegroundColor Cyan
        $startRaw = (& $wsbExe start --raw -c $wsbConfig 2>&1) -join "`n"
        if ($LASTEXITCODE -ne 0) {
            throw "wsb start failed (exit $LASTEXITCODE): $startRaw"
        }

        $startJson = $startRaw | ConvertFrom-Json
        $wsbSandboxId = $startJson.Id
        if ([string]::IsNullOrWhiteSpace($wsbSandboxId)) {
            throw "wsb start did not return a sandbox ID: $startRaw"
        }

        Write-Host "Running E2E suite inside headless sandbox $wsbSandboxId..." -ForegroundColor Cyan
        $execJob = Start-Job -ScriptBlock {
            param($exe, $id)
            $out = (& $exe exec --id $id -r System -c "powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\e2e\sandbox-e2e.ps1" --raw 2>&1) -join "`n"
            [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $out }
        } -ArgumentList $wsbExe, $wsbSandboxId

        try {
            $completed = Wait-Job -Job $execJob -Timeout $TimeoutSeconds
            if (-not $completed) {
                Stop-Job -Job $execJob -ErrorAction SilentlyContinue
                Write-Host "Timed out after ${TimeoutSeconds}s waiting for headless Windows Sandbox E2E tests." -ForegroundColor Red
                if (Test-Path $logFile) {
                    Write-Host "--- Partial E2E Log ---" -ForegroundColor Yellow
                    Get-Content $logFile
                }
                throw "Windows Sandbox E2E tests timed out."
            }

            $execResult = Receive-Job -Job $execJob
            if ($execResult.ExitCode -ne 0 -and -not (Test-Path $resultsFile)) {
                throw "wsb exec failed (exit $($execResult.ExitCode)): $($execResult.Output)"
            }
        }
        finally {
            Remove-Job -Job $execJob -Force -ErrorAction SilentlyContinue
        }
    }
    else {
        $wsbPath = Join-Path $stagingDir 'crontab-e2e.wsb'
        $wsbXml = @"
<Configuration>
  <VGpu>Disable</VGpu>
  <Networking>Disable</Networking>
  <MappedFolders>
    <MappedFolder>
      <HostFolder>$escapedStagingDir</HostFolder>
      <SandboxFolder>C:\e2e</SandboxFolder>
      <ReadOnly>false</ReadOnly>
    </MappedFolder>
  </MappedFolders>
  <LogonCommand>
    <Command>powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\e2e\sandbox-e2e.ps1</Command>
  </LogonCommand>
</Configuration>
"@
        [System.IO.File]::WriteAllText($wsbPath, $wsbXml, [System.Text.UTF8Encoding]::new($false))

        Write-Host "Launching Windows Sandbox ($($sandboxCmd.Source)) with $wsbPath..." -ForegroundColor Cyan
        Start-Process -FilePath $sandboxCmd.Source -ArgumentList "`"$wsbPath`"" | Out-Null
        $launchedGuiSandbox = $true

        $deadline = (Get-Date).AddSeconds($TimeoutSeconds)

        while (-not (Test-Path $doneFlag)) {
            if ((Get-Date) -gt $deadline) {
                Write-Host "Timed out after ${TimeoutSeconds}s waiting for Windows Sandbox E2E tests." -ForegroundColor Red
                if (Test-Path $logFile) {
                    Write-Host "--- Partial E2E Log ---" -ForegroundColor Yellow
                    Get-Content $logFile
                }
                throw "Windows Sandbox E2E tests timed out."
            }

            Start-Sleep -Seconds 2
        }

        # Give guest a moment to finish flushing files before host closes the sandbox
        Start-Sleep -Seconds 1
    }

    if (Test-Path $logFile) {
        Write-Host ""
        Write-Host "=== Windows Sandbox E2E Log ===" -ForegroundColor Cyan
        Get-Content $logFile
    }

    if (-not (Test-Path $resultsFile)) {
        throw "Sandbox completed without writing results.json."
    }

    $results = Get-Content $resultsFile -Raw | ConvertFrom-Json
    $hasError = ($results.Failed -gt 0) -or ($results.Total -le 0) -or (-not [string]::IsNullOrWhiteSpace($results.FatalError))

    Write-Host ""
    Write-Host "=== E2E Summary: $($results.Passed)/$($results.Total) passed, $($results.Failed) failed ===" -ForegroundColor $(if (-not $hasError) { 'Green' } else { 'Red' })
    if (-not [string]::IsNullOrWhiteSpace($results.FatalError)) {
        Write-Host "Fatal harness error: $($results.FatalError)" -ForegroundColor Red
    }

    if ($hasError) {
        exit 1
    }
    exit 0
}
finally {
    if ($wsbSandboxId -and $wsbExe) {
        & $wsbExe stop --id $wsbSandboxId --raw 2>&1 | Out-Null
    }
    elseif ($launchedGuiSandbox) {
        Get-Process -Name $sandboxProcessNames -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
    }
    if (Test-Path $stagingDir) {
        Remove-Item -Path $stagingDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
