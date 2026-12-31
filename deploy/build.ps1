<#
.SYNOPSIS
  Builds everything into out\: the console, the agents, and the server for Windows and Linux.
  Needs Windows, the .NET SDK and Node.js.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$out = Join-Path $root 'out'
function Invoke-Step { param([string]$Name, [scriptblock]$Command) Write-Host "== $Name"; & $Command; if ($LASTEXITCODE) { throw "$Name failed." } }
$version = ([xml](Get-Content "$root\Directory.Build.props")).Project.PropertyGroup.Version

Push-Location "$root\console"
try {
    Invoke-Step 'Console packages' { npm ci --no-fund --no-audit } # Always, so that a build never uses packages other than the locked ones.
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
foreach ($arch in 'x64', 'arm64') {
    Invoke-Step "Linux agent $arch" { dotnet publish "$root\src\Beacon.Agent.Linux" -c Release -r "linux-$arch" --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o "$out\agent-linux-$arch" --nologo -v quiet }
    Copy-Item "$out\agent-linux-$arch\outrider-agent" "$agents\outrider-agent-linux-$arch"
}
Set-Content "$agents\version.txt" $version

# The .NET runtime is part of every program, so its own notices travel along.
$runtime = Split-Path (Get-Command dotnet).Source
foreach ($target in 'win-x64', 'linux-x64') {
    $folder = Join-Path $out "server-$target"
    if (Test-Path $folder) { Remove-Item $folder -Recurse }
    Invoke-Step "Server $target" { dotnet publish "$root\src\Beacon.Server" -c Release -r $target --self-contained -o $folder --nologo -v quiet }
    Copy-Item $agents $folder -Recurse
    New-Item -ItemType Directory "$folder\licenses" | Out-Null
    Copy-Item "$root\LICENSE", "$root\THIRD-PARTY-NOTICES.md" "$folder\licenses"
    Copy-Item "$runtime\LICENSE.txt" "$folder\licenses\dotnet-LICENSE.txt"
    Copy-Item "$runtime\ThirdPartyNotices.txt" "$folder\licenses\dotnet-ThirdPartyNotices.txt"
}
Write-Host "Outrider $version is in $out"
