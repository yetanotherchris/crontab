param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z\.-]+)?$')]
    [string]
    $Version
)

$ErrorActionPreference = 'Stop'

# Look for the renamed Windows executable in the repo/artifacts directory
$searchPattern = "crontab-v$Version-win-x64.exe"
$crontabFile = Get-ChildItem -Path $PSScriptRoot -Filter $searchPattern -Recurse | Select-Object -First 1

if (-not $crontabFile) {
    throw "Unable to locate $searchPattern under $PSScriptRoot."
}

$filePath = $crontabFile.FullName
Write-Output "File found: $filePath, getting hash..."
$hash = (Get-FileHash -Path $filePath -Algorithm SHA256).Hash
Write-Output "Hash: $hash"

$manifest = @{
    version = $Version
    architecture = @{
        '64bit' = @{
            url = "https://github.com/yetanotherchris/crontab/releases/download/v$Version/crontab-v$Version-win-x64.exe"
            bin = @("crontab.exe")
            hash = $hash
            extract_dir = ""
            pre_install = @("Rename-Item `"`$dir\crontab-v$Version-win-x64.exe`" `"crontab.exe`"")
        }
    }
    homepage = "https://github.com/yetanotherchris/crontab"
    license = "MIT License"
    description = "A command line tool that brings Unix crontab functionality to Windows Task Scheduler"
}

$manifestPath = Join-Path $PSScriptRoot "crontab.json"
Write-Output "Creating $manifestPath for version $Version..."
$json = $manifest | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText($manifestPath, $json + "`n", [System.Text.UTF8Encoding]::new($false))
