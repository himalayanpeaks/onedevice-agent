#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs (or updates) the OneDevice Agent as a Windows service.
.DESCRIPTION
    Copies the published agent to "%ProgramFiles%\OneDevice\Agent", registers the Windows service
    "OneDeviceAgent" (automatic start) and opens the local setup page.
    Configuration and logs live in "%ProgramData%\OneDevice\Agent" and are kept on update.
    An installation from before the rename (service "OneDeviceMasterClient") is replaced: its service and program
    files are removed, its configuration and logs are moved to the new folder.
.PARAMETER Source
    Folder with the published agent (contains OneDevice.Agent.Service.exe). Default: the folder of this script.
.EXAMPLE
    .\Install-Agent.ps1
#>
param(
    [string] $Source = $PSScriptRoot
)

$ErrorActionPreference = 'Stop'
$serviceName = 'OneDeviceAgent'
$target = Join-Path $env:ProgramFiles 'OneDevice\Agent'
$exe = Join-Path $target 'OneDevice.Agent.Service.exe'

if (-not (Test-Path (Join-Path $Source 'OneDevice.Agent.Service.exe'))) {
    throw "OneDevice.Agent.Service.exe not found in '$Source'."
}

# Versions before the rename: OneDevice Master Client.
$legacyService = Get-Service -Name 'OneDeviceMasterClient' -ErrorAction SilentlyContinue
if ($legacyService) {
    Write-Host "Removing old service OneDeviceMasterClient ..."
    if ($legacyService.Status -ne 'Stopped') {
        Stop-Service -Name 'OneDeviceMasterClient' -Force
        $legacyService.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
    & sc.exe delete 'OneDeviceMasterClient' | Out-Null
}
$legacyProgramDir = Join-Path $env:ProgramFiles 'OneDevice\MasterClient'
if (Test-Path $legacyProgramDir) { Remove-Item -Recurse -Force $legacyProgramDir }
$legacyDataDir = Join-Path $env:ProgramData 'OneDevice\MasterClient'
$dataDir = Join-Path $env:ProgramData 'OneDevice\Agent'
if ((Test-Path $legacyDataDir) -and -not (Test-Path $dataDir)) {
    Write-Host "Moving configuration and logs to $dataDir ..."
    Move-Item -Path $legacyDataDir -Destination $dataDir
}

$existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
if ($existing -and $existing.Status -ne 'Stopped') {
    Write-Host "Stopping $serviceName ..."
    Stop-Service -Name $serviceName -Force
    $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
}

Write-Host "Copying agent to $target ..."
New-Item -ItemType Directory -Force $target | Out-Null
Copy-Item -Path (Join-Path $Source '*') -Destination $target -Recurse -Force -Exclude 'Install-Agent.ps1', 'Uninstall-Agent.ps1'

if (-not $existing) {
    Write-Host "Registering service $serviceName ..."
    New-Service -Name $serviceName -BinaryPathName "`"$exe`"" -DisplayName 'OneDevice Agent' `
        -Description 'Connects IO-Link masters on this PC to the OneDevice cloud. Setup page: http://localhost:5080' `
        -StartupType Automatic | Out-Null
    # Restart automatically after a crash (5 s, 30 s, 60 s).
    & sc.exe failure $serviceName reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null
}

Start-Service -Name $serviceName
Write-Host "OneDevice Agent is running. Opening http://localhost:5080 ..."
Start-Process 'http://localhost:5080'
