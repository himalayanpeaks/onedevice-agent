#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Removes the OneDevice Agent Windows service and program files.
.PARAMETER RemoveData
    Also delete configuration and logs in "%ProgramData%\OneDevice\Agent".
#>
param([switch] $RemoveData)

$ErrorActionPreference = 'Stop'
$serviceName = 'OneDeviceAgent'

# Also removes the service of versions before the rename (OneDeviceMasterClient).
foreach ($name in @($serviceName, 'OneDeviceMasterClient')) {
    $service = Get-Service -Name $name -ErrorAction SilentlyContinue
    if ($service) {
        if ($service.Status -ne 'Stopped') {
            Stop-Service -Name $name -Force
            $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
        }
        & sc.exe delete $name | Out-Null
        Write-Host "Service $name removed."
    }
}

foreach ($folder in @('OneDevice\Agent', 'OneDevice\MasterClient')) {
    $programDir = Join-Path $env:ProgramFiles $folder
    if (Test-Path $programDir) { Remove-Item -Recurse -Force $programDir; Write-Host "Removed $programDir" }

    if ($RemoveData) {
        $dataDir = Join-Path $env:ProgramData $folder
        if (Test-Path $dataDir) { Remove-Item -Recurse -Force $dataDir; Write-Host "Removed $dataDir" }
    }
}
