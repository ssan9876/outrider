#Requires -RunAsAdministrator
<#
.SYNOPSIS
  Installs or upgrades the Outrider server as a Windows service.
.DESCRIPTION
  The first installation asks for the PostgreSQL connection string. For unattended use, set the environment variable BEACON_DATABASE.
  An upgrade makes a backup first. If the new version does not start, the old one and its data come back by themselves.
.PARAMETER PublicHost
  The name or IP address that agents will use. Not needed for an upgrade.
.PARAMETER NoBackup
  Upgrade without a backup, and so without a way back.
.EXAMPLE
  .\install-server.ps1 -Files .\server -PublicHost outrider.lab.local
#>
param(
    [Parameter(Mandatory)][string]$Files,
    [string]$PublicHost,
    [switch]$NoBackup,
    [int]$StartSeconds = 300
)
$ErrorActionPreference = 'Stop'
$name = 'BeaconServer'
$base = Join-Path $env:ProgramFiles 'Beacon'
$app = Join-Path $base 'Server'
$previous = Join-Path $base 'Server.previous'
$next = Join-Path $base 'Server.next'
$data = Join-Path $env:ProgramData 'Beacon\Server'
if (-not (Test-Path (Join-Path $Files 'beacon-server.exe'))) { throw "$Files does not contain beacon-server.exe." }

function Invoke-Server {
    # Windows PowerShell turns error output into exceptions, which would hide the exit code.
    param([string[]]$Arguments)
    $ErrorActionPreference = 'Continue'
    $lines = @(& "$app\beacon-server.exe" @Arguments 2>&1 | ForEach-Object { "$_" })
    [pscustomobject]@{ Ok = $LASTEXITCODE -eq 0; Lines = $lines; Last = ($lines | Select-Object -Last 1) }
}
function Move-Folder {
    # A virus scanner may hold a file for a moment after the service has stopped.
    param([string]$From, [string]$To)
    for ($i = 0; ; $i++) { try { Move-Item $From $To; return } catch { if ($i -ge 10) { throw }; Start-Sleep 2 } }
}

$settings = Join-Path $data 'settings.json'
$database = $null
if (-not (Test-Path $settings)) {
    if (-not $PublicHost) { throw 'Also give -PublicHost, the name or IP address that agents will use.' }
    $database = $env:BEACON_DATABASE
    if (-not $database) {
        # Asked for rather than passed in, so the password stays out of command history.
        $secure = Read-Host 'PostgreSQL connection string (Host=...;Port=...;Database=...;Username=...;Password=...)' -AsSecureString
        $database = [Net.NetworkCredential]::new('', $secure).Password
    }
}

# Everything that can fail without harm comes before the running server is touched.
New-Item -ItemType Directory -Force $base, $data | Out-Null
if (Test-Path $next) { Remove-Item $next -Recurse -Force }
Copy-Item $Files $next -Recurse -Force
$version = & "$next\beacon-server.exe" version
if ($LASTEXITCODE) { Remove-Item $next -Recurse -Force; throw 'The new server does not start on this machine, so nothing was changed.' }

$upgrade = (Test-Path "$app\beacon-server.exe") -and (Get-Service $name -ErrorAction Ignore)
$saved = $null
if (Get-Service $name -ErrorAction Ignore) { Stop-Service $name -Force }
else {
    New-Service -Name $name -DisplayName 'Outrider Server' -BinaryPathName "`"$app\beacon-server.exe`"" -StartupType Automatic | Out-Null
    # A virtual account: no password, and far fewer rights than SYSTEM.
    sc.exe config $name obj= "NT SERVICE\$name" | Out-Null
    if ($LASTEXITCODE) { throw 'Could not set the service account.' }
    sc.exe failure $name reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null
}
if ($upgrade -and -not $NoBackup) {
    # By the old version and after it has stopped, so that nothing is missing.
    $result = Invoke-Server 'backup'
    if (-not $result.Ok) {
        Start-Service $name
        Remove-Item $next -Recurse -Force
        throw "The backup failed, so nothing was changed and the old version runs again. Solve this first, or use -NoBackup. $($result.Lines -join ' ')"
    }
    $saved = $result.Last
    "Backup: $saved"
}
if (Test-Path $app) {
    if (Test-Path $previous) { Remove-Item $previous -Recurse -Force }
    Move-Folder $app $previous
}
Move-Folder $next $app

icacls $data /setowner '*S-1-5-32-544' /T /Q | Out-Null
icacls $data /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "NT SERVICE\${name}:(OI)(CI)F" /Q | Out-Null
if ($LASTEXITCODE) { throw "Could not secure $data." }
if ($database) {
    # Without the mark that Windows PowerShell puts in front of UTF-8.
    [IO.File]::WriteAllText($settings, (@{ Beacon = @{ PublicHost = $PublicHost; Database = $database } } | ConvertTo-Json))
}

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

# Windows gives a service 30 seconds to start, but restarts it, and a big database can take a while to bring up to date.
try { Start-Service $name } catch { Write-Warning "$_" }
if (-not (Invoke-Server 'health', "$StartSeconds").Ok) {
    Stop-Service $name -Force -ErrorAction Continue
    if (-not $upgrade) { throw 'The server does not start. See the Application event log, source beacon-server. After solving the problem, run this script again.' }
    if (-not $saved) { throw "The new version does not start, and there is no backup to return to. The old program is in $previous." }
    Write-Warning 'The new version does not start. Returning to the old version and its data.'
    # Its process must be gone, or its files are still in use.
    Get-Process beacon-server -ErrorAction Ignore | Where-Object Path -eq "$app\beacon-server.exe" | Stop-Process -Force
    Start-Sleep 2
    Remove-Item $app -Recurse -Force
    Copy-Item $previous $app -Recurse -Force
    $result = Invoke-Server 'restore', $saved
    if (-not $result.Ok) { throw "The data could not be restored: $($result.Lines -join ' ') Solve the problem, then run: & '$app\beacon-server.exe' restore '$saved'; Start-Service $name" }
    Start-Service $name
    throw 'The upgrade was undone, and the old version is running again. The Application event log, source beacon-server, shows why the new one did not start.'
}
"Outrider $version is running."
if ($PublicHost) { "Console: https://${PublicHost}:8443" }
if ($upgrade) { "The old program stays in $previous until the next upgrade." }
if (Test-Path "$data\setup-token.txt") { "The setup token is in $data\setup-token.txt" }
