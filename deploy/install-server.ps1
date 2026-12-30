#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Installs or upgrades the Outrider server as a Windows service.
.EXAMPLE
  .\install-server.ps1 -Files .\server -PublicHost beacon.lab.local
#>
param(
    [Parameter(Mandatory)][string]$Files,
    [Parameter(Mandatory)][string]$PublicHost
)
$ErrorActionPreference = 'Stop'
$name = 'BeaconServer'
$app = Join-Path $env:ProgramFiles 'Beacon\Server'
$data = Join-Path $env:ProgramData 'Beacon\Server'
if (-not (Test-Path (Join-Path $Files 'beacon-server.exe'))) { throw "$Files does not contain beacon-server.exe." }

$settings = Join-Path $data 'settings.json'
$database = $null
if (-not (Test-Path $settings)) {
    # Asked for rather than passed in, so the password stays out of command history.
    $secure = Read-Host 'PostgreSQL connection string (Host=...;Port=...;Database=...;Username=...;Password=...)' -AsSecureString
    $database = [Net.NetworkCredential]::new('', $secure).Password
}
if (Get-Service $name -ErrorAction Ignore) { Stop-Service $name -Force }
else {
    New-Service -Name $name -DisplayName 'Outrider Server' -BinaryPathName "`"$app\beacon-server.exe`"" -StartupType Automatic | Out-Null
    # A virtual account: no password, and far fewer rights than SYSTEM.
    sc.exe config $name obj= "NT SERVICE\$name" | Out-Null
    if ($LASTEXITCODE) { throw 'Could not set the service account.' }
    sc.exe failure $name reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null
}
New-Item -ItemType Directory -Force $app, $data | Out-Null
Remove-Item "$app\*" -Recurse -Force
Copy-Item "$Files\*" $app -Recurse -Force
icacls $data /setowner '*S-1-5-32-544' /T /Q | Out-Null
icacls $data /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "NT SERVICE\${name}:(OI)(CI)F" /Q | Out-Null
if ($LASTEXITCODE) { throw "Could not secure $data." }
if ($database) { @{ Beacon = @{ PublicHost = $PublicHost; Database = $database } } | ConvertTo-Json | Set-Content $settings -Encoding utf8 }

foreach ($rule in @(@{ n = 'Beacon console'; p = 8443 }, @{ n = 'Beacon agents'; p = 8444 })) {
    if (-not (Get-NetFirewallRule -DisplayName $rule.n -ErrorAction Ignore)) {
        New-NetFirewallRule -DisplayName $rule.n -Direction Inbound -Protocol TCP -LocalPort $rule.p -Action Allow -Profile Domain, Private | Out-Null
    }
}
if (Get-NetConnectionProfile -ErrorAction Ignore | Where-Object NetworkCategory -eq 'Public') {
    Write-Warning 'Windows treats this network as Public, so the firewall will block other PCs. Set it to Private, or join the domain.'
}
# The service account may not register an event source, and without one the server's warnings and errors go nowhere.
$source = 'HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\beacon-server'
if (-not (Test-Path $source)) { New-Item $source | Out-Null }
New-ItemProperty $source -Name EventMessageFile -PropertyType ExpandString -Value '%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\EventLogMessages.dll' -Force | Out-Null
Start-Service $name
"Console: https://${PublicHost}:8443"
"For a new installation, the setup token is in $data\setup-token.txt"
