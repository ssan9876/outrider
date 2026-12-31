#Requires -RunAsAdministrator
<#
  Installs, upgrades, breaks and removes a real server and agent on this PC. Only for throwaway machines, such as the ones that GitHub starts.
  Needs an installed PostgreSQL, as on GitHub's Windows machines (PGBIN, PGUSER and PGPASSWORD).
#>
param([Parameter(Mandatory)][string]$Server, [switch]$Throwaway)
$ErrorActionPreference = 'Stop'
if (-not $Throwaway) { throw 'This removes any Outrider server and agent from this PC. Add -Throwaway if that is fine.' }
$deploy = Join-Path $PSScriptRoot '..\..\deploy'
$Server = (Resolve-Path $Server).Path
$data = "$env:ProgramData\Beacon\Server"; $app = "$env:ProgramFiles\Beacon\Server"
function Step($text) { "`n=== $text" }
function Assert($condition, $text) { if (-not $condition) { throw "FAILED: $text" } }
function Assert-Fails([scriptblock]$command, $text) { $failed = $false; try { & $command | Out-Host } catch { "As expected: $_" | Out-Host; $failed = $true }; Assert $failed $text }
function Sql($database, $text) { $r = $text | & "$env:PGBIN\psql.exe" -h 127.0.0.1 -d $database -qAt -v ON_ERROR_STOP=1; if ($LASTEXITCODE) { throw 'psql failed.' }; $r }
function Users { Sql outrider 'SELECT string_agg("Username", $$,$$) FROM "Users";' }
function Invoke-Curl { & curl.exe -sk @args }
function Healthy { (Get-Service BeaconServer).Status -eq 'Running' -and (Invoke-Curl https://127.0.0.1:8443/api/health) -eq '{"status":"ok"}' }

Get-Service 'postgresql*' | Set-Service -StartupType Manual -PassThru | Start-Service
$password = "test-$(Get-Random)"
$env:BEACON_DATABASE = "Host=127.0.0.1;Database=outrider;Username=outrider;Password=$password"
& "$deploy\uninstall-server.ps1" -Purge
Sql postgres "CREATE ROLE outrider LOGIN PASSWORD '$password';"
Sql postgres 'CREATE DATABASE outrider OWNER outrider;'

Step 'First installation'
& "$deploy\install-server.ps1" -Files $Server -PublicHost localhost
Assert (Healthy) 'the server runs'
$cookies = New-TemporaryFile; $body = New-TemporaryFile
function Api($method, $path, $value, $extra = @()) {
    [IO.File]::WriteAllText($body, ($value | ConvertTo-Json))
    Invoke-Curl -f -b $cookies -c $cookies -X $method -H 'X-Beacon: 1' -H 'Content-Type: application/json' -d "@$body" @extra "https://127.0.0.1:8443/api$path"
    if ($LASTEXITCODE) { throw "$path failed." }
}
Api POST /setup @{ token = (Get-Content "$data\setup-token.txt" -Raw).Trim(); username = 'admin'; password = 'correct horse battery' }
Assert ((Users) -eq 'admin') 'there is an administrator'

Step 'Agent'
$settings = Get-Content "$data\settings.json" -Raw | ConvertFrom-Json
$settings.Beacon | Add-Member RequireMfa $false
[IO.File]::WriteAllText("$data\settings.json", ($settings | ConvertTo-Json))
Restart-Service BeaconServer
& "$app\beacon-server.exe" health 60
Api POST /auth/login @{ username = 'admin'; password = 'correct horse battery' }
$package = "$env:TEMP\outrider-package"
Api POST /packages @{ name = 'CI'; maxUses = 1; validDays = 1; requireApproval = $false; approveFromDirectory = $false; tags = @(); architectures = @('x64') } @('-o', "$package.zip")
Expand-Archive "$package.zip" $package -Force
$run = Start-Process cmd.exe "/c `"$package\install.cmd`"" -Wait -PassThru
Assert ($run.ExitCode -eq 0) "the agent installs ($($run.ExitCode))"
$agent = "$env:ProgramFiles\Beacon\Agent\beacon-agent.exe"
for ($i = 0; $i -lt 60; $i++) { & $agent status; if ($LASTEXITCODE -eq 0) { break }; Start-Sleep 2 }
Assert ($LASTEXITCODE -eq 0) 'the agent enrolls'
for ($i = 0; $i -lt 60 -and (Sql outrider 'SELECT count(*) FROM "Devices" WHERE "InventoryAt" IS NOT NULL;') -ne '1'; $i++) { Start-Sleep 2 }
Assert ((Sql outrider 'SELECT count(*) FROM "Devices" WHERE "InventoryAt" IS NOT NULL;') -eq '1') 'its inventory arrives'

Step 'Upgrade'
& "$deploy\install-server.ps1" -Files $Server
Assert (Healthy) 'the server runs after the upgrade'
Assert ((Users) -eq 'admin') 'the data is still there'
Assert (Test-Path "$app.previous\beacon-server.exe") 'the old program is kept'

Step 'A version that does not start is undone'
$broken = "$env:TEMP\outrider-broken"
Copy-Item $Server $broken -Recurse
# It can say its version, but not reach a database. The file has to exist, or the program would not start at all.
Set-Content "$broken\Npgsql.dll" 'damaged'
Assert-Fails { & "$deploy\install-server.ps1" -Files $broken -StartSeconds 20 } 'a broken version is refused'
Assert (Healthy) 'the old version runs again'
Assert ((Users) -eq 'admin') 'the data came back'
Assert ((Get-Item "$app\Npgsql.dll").Length -gt 100000) 'the old program came back'

Step 'Removal'
$msi = Get-ChildItem $package -Filter *.msi | Select-Object -First 1
$run = Start-Process msiexec.exe "/x `"$($msi.FullName)`" /qn /norestart" -Wait -PassThru
Assert ($run.ExitCode -in 0, 3010) "the agent uninstalls ($($run.ExitCode))"
Assert (-not (Test-Path $agent) -and -not (Get-Service BeaconAgent -ErrorAction Ignore)) 'the agent is gone'
& "$deploy\uninstall-server.ps1"
Assert (-not (Get-Service BeaconServer -ErrorAction Ignore) -and -not (Test-Path $app)) 'the server is gone'
Assert (Test-Path "$data\certs\ca.key") 'its data stays'
& "$deploy\uninstall-server.ps1" -Purge
Assert (-not (Test-Path $data)) 'its data is gone'
"`nAll installation tests passed."
