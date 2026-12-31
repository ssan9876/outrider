#!/usr/bin/env bash
# Makes the downloads of a release from what build.ps1 has built. Runs on Linux, because the files need their Linux permissions.
#   package.sh <out folder> <folder for the downloads>
set -euo pipefail
out="$(cd "${1:?out folder required}" && pwd)"; mkdir -p "${2:?target folder required}"; dist="$(cd "$2" && pwd)"
root="$(cd "$(dirname "$0")/.." && pwd)"
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/Directory.Build.props")
[ "$(tr -d '\r\n' < "$out/server-linux-x64/agents/version.txt")" = "$version" ] || { echo "The build is not of version $version." >&2; exit 1; }
work=$(mktemp -d); trap 'rm -rf "$work"' EXIT

assemble() { # target, scripts...
  local target=$1 folder="$work/$1/outrider-$version"; shift
  mkdir -p "$folder"
  cp -r "$out/server-$target" "$folder/server"
  rm -f "$folder"/server/*.pdb
  for f in "$@"; do cp "$root/deploy/$f" "$folder/"; done
  cp "$root/LICENSE" "$root/THIRD-PARTY-NOTICES.md" "$root/CHANGELOG.md" "$root/docs/guide.md" "$folder/"
  find "$folder" -type d -exec chmod 755 {} +
  find "$folder" -type f -exec chmod 644 {} +
}
assemble linux-x64 install-server.sh uninstall-server.sh beacon-server.service
chmod 755 "$work"/linux-x64/*/*.sh "$work"/linux-x64/*/server/beacon-server "$work"/linux-x64/*/server/agents/outrider-agent-linux-*
tar -C "$work/linux-x64" --owner=0 --group=0 --sort=name -czf "$dist/outrider-$version-server-linux-x64.tar.gz" "outrider-$version"
assemble win-x64 install-server.ps1 uninstall-server.ps1
# Signed scripts replace the ones from the source.
[ ! -d "$out/scripts" ] || cp "$out"/scripts/*.ps1 "$work/win-x64/outrider-$version/"
(cd "$work/win-x64" && zip -qr9 "$dist/outrider-$version-server-windows-x64.zip" "outrider-$version")
(cd "$dist" && sha256sum outrider-"$version"-* > SHA256SUMS && cat SHA256SUMS)
