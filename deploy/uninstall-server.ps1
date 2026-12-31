#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Removes the Outrider server from Windows.
.DESCRIPTION
  Settings, certificates and backups stay in C:\ProgramData\Beacon\Server unless you use -Purge. The PostgreSQL database is never touched.
  Remove the agents first: they stay on the devices otherwise.
.PARAMETER Purge
  Also removes the server's data folder. Devices can then never connect again without a new install package.
#>
param([switch]$Purge)
$ErrorActionPreference = 'Stop'
$name = 'BeaconServer'
if (Get-Service $name -ErrorAction Ignore) {
    Stop-Service $name -Force
    sc.exe delete $name | Out-Null
    if ($LASTEXITCODE) { throw 'Could not remove the service.' }
}
Get-NetFirewallRule -DisplayName 'Beacon console', 'Beacon agents' -ErrorAction Ignore | Remove-NetFirewallRule
$source = 'HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\beacon-server'
if (Test-Path $source) { Remove-Item $source -Recurse }
Start-Sleep 2
foreach ($folder in 'Server', 'Server.previous', 'Server.next') {
    $path = Join-Path $env:ProgramFiles "Beacon\$folder"
    if (Test-Path $path) { Remove-Item $path -Recurse -Force }
}
$data = Join-Path $env:ProgramData 'Beacon\Server'
if ($Purge) {
    if (Test-Path $data) { Remove-Item $data -Recurse -Force }
    'Outrider and its data were removed. The PostgreSQL database still exists; delete it yourself if you no longer need it.'
}
else { "Outrider was removed. Its settings, certificates and backups are still in $data, and the PostgreSQL database still exists." }
