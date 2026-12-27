<#
.SYNOPSIS
  Builds everything into out\: the console, both agent installers, and the server for Windows and Linux.
  Needs Windows, the .NET SDK and Node.js.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$out = Join-Path $root 'out'
function Invoke-Step { param([string]$Name, [scriptblock]$Command) Write-Host "== $Name"; & $Command; if ($LASTEXITCODE) { throw "$Name failed." } }
$version = ([xml](Get-Content "$root\Directory.Build.props")).Project.PropertyGroup.Version

Push-Location "$root\console"
try {
    if (-not (Test-Path node_modules)) { Invoke-Step 'Console packages' { npm ci } }
    Invoke-Step 'Console' { npm run build }
}
finally { Pop-Location }

$agents = Join-Path $out 'agents'
if (Test-Path $agents) { Remove-Item $agents -Recurse }
New-Item -ItemType Directory $agents | Out-Null
foreach ($arch in 'x64', 'arm64') {
    Invoke-Step "Agent $arch" { dotnet publish "$root\src\Beacon.Agent" -c Release -r "win-$arch" --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "$out\agent-$arch" --nologo -v quiet }
    Invoke-Step "Installer $arch" { dotnet build "$root\src\Beacon.Installer" -c Release "-p:InstallerPlatform=$arch" "-p:AgentExe=$out\agent-$arch\beacon-agent.exe" -o "$out\msi-$arch" --nologo -v quiet }
    Copy-Item "$out\msi-$arch\beacon-agent-$arch.msi" $agents
}
Set-Content "$agents\version.txt" $version

foreach ($target in 'win-x64', 'linux-x64') {
    $folder = Join-Path $out "server-$target"
    if (Test-Path $folder) { Remove-Item $folder -Recurse }
    Invoke-Step "Server $target" { dotnet publish "$root\src\Beacon.Server" -c Release -r $target --self-contained -o $folder --nologo -v quiet }
    Copy-Item $agents $folder -Recurse
}
Write-Host "Outrider $version is in $out"
