#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Installs or upgrades the Beacon agent as a Windows service. Phase 2 replaces this script with an MSI.
.EXAMPLE
  .\install-agent.ps1 -Agent .\beacon-agent.exe -Config .\agent-config.json
#>
param(
    [Parameter(Mandatory)][string]$Agent,
    [string]$Config
)
$ErrorActionPreference = 'Stop'
$name = 'BeaconAgent'
$app = Join-Path $env:ProgramFiles 'Beacon\Agent'
$data = Join-Path $env:ProgramData 'Beacon\Agent'
if (-not $Config -and -not (Test-Path "$data\agent-config.json")) { throw 'A new installation needs -Config with the agent-config.json from the console.' }

if (Get-Service $name -ErrorAction Ignore) { Stop-Service $name -Force }
New-Item -ItemType Directory -Force $app, $data | Out-Null
# Secure the folder before the enrollment key goes into it.
icacls $data /setowner '*S-1-5-32-544' /T /Q | Out-Null
icacls $data /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' /Q | Out-Null
if ($LASTEXITCODE) { throw "Could not secure $data." }
Copy-Item $Agent "$app\beacon-agent.exe" -Force
if ($Config) { Copy-Item $Config "$data\agent-config.json" -Force }
if (-not (Get-Service $name -ErrorAction Ignore)) {
    New-Service -Name $name -DisplayName 'Beacon Agent' -BinaryPathName "`"$app\beacon-agent.exe`"" -StartupType Automatic | Out-Null
    sc.exe failure $name reset= 86400 actions= restart/10000/restart/60000/restart/300000 | Out-Null
}
Start-Service $name
Get-Service $name
