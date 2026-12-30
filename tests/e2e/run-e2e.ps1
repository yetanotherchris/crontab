param(
    [switch]$SkipPublish,
    [int]$TimeoutSeconds = 180
)

$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$publishDir = Join-Path $repoRoot 'src\bin\Release\net11.0-windows\win-x64\publish'
$publishedExe = Join-Path $publishDir 'crontab.exe'

# Locate Windows Sandbox executable
$sandboxCmd = Get-Command WindowsSandbox.exe -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $sandboxCmd) {
    throw "Windows Sandbox (WindowsSandbox.exe) is not installed or not on PATH. Enable the 'Windows Sandbox' optional Windows feature to run E2E tests."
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

try {
    Copy-Item -Path $publishedExe -Destination (Join-Path $stagingDir 'crontab.exe') -Force
    Copy-Item -Path (Join-Path $PSScriptRoot 'sandbox-e2e.ps1') -Destination (Join-Path $stagingDir 'sandbox-e2e.ps1') -Force

    $wsbPath = Join-Path $stagingDir 'crontab-e2e.wsb'
    $wsbXml = @"
<Configuration>
  <VGpu>Disable</VGpu>
  <Networking>Disable</Networking>
  <MappedFolders>
    <MappedFolder>
      <HostFolder>$stagingDir</HostFolder>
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

    $doneFlag = Join-Path $stagingDir 'done.flag'
    $logFile = Join-Path $stagingDir 'e2e.log'
    $resultsFile = Join-Path $stagingDir 'results.json'

    Write-Host "Launching Windows Sandbox ($($sandboxCmd.Source)) with $wsbPath..." -ForegroundColor Cyan
    $proc = Start-Process -FilePath $sandboxCmd.Source -ArgumentList "`"$wsbPath`"" -PassThru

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

    # Give sandbox a moment to flush files and shut down
    Start-Sleep -Seconds 3

    if (Test-Path $logFile) {
        Write-Host ""
        Write-Host "=== Windows Sandbox E2E Log ===" -ForegroundColor Cyan
        Get-Content $logFile
    }

    if (-not (Test-Path $resultsFile)) {
        throw "Sandbox completed without writing results.json."
    }

    $results = Get-Content $resultsFile -Raw | ConvertFrom-Json
    Write-Host ""
    Write-Host "=== E2E Summary: $($results.Passed)/$($results.Total) passed, $($results.Failed) failed ===" -ForegroundColor $(if ($results.Failed -eq 0) { 'Green' } else { 'Red' })

    if ($results.Failed -gt 0) {
        exit 1
    }
    exit 0
}
finally {
    # Ensure sandbox client is closed before cleaning up mapped folder
    Get-Process -Name 'WindowsSandboxClient', 'WindowsSandbox' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
    if (Test-Path $stagingDir) {
        Remove-Item -Path $stagingDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
