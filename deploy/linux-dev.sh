#!/usr/bin/env bash
# Development helper, run as root inside the project's WSL distro.
#   linux-dev.sh test                 copy the source to the Linux disk and run the tests
#                                     FILTER=Category=Load VERBOSITY=detailed runs the 1,000-device test
#   linux-dev.sh migrate <Name>       add a database migration and copy it back
#   linux-dev.sh publish              build a self-contained server into /root/beacon-src/out/server
set -euo pipefail
src="$(cd "$(dirname "$0")/.." && pwd)"
work=/root/beacon-src
export PATH="/opt/dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
rsync -a --delete --exclude bin --exclude obj --exclude node_modules --exclude .git --exclude .local --exclude out "$src/" "$work/"
cd "$work"
case "${1:-test}" in
  test)
    bash deploy/test-domain.sh start
    set -a; . /root/beacon-ad/env; set +a
    BEACON_TEST_DB="Host=127.0.0.1;Port=5440;Database=postgres;Username=beacon;Password=$(cat "$src/.local/db-password")" \
      dotnet test tests/Beacon.Tests --logger "console;verbosity=${VERBOSITY:-normal}" --filter "${FILTER:-Category!=Load}" ;;
  migrate)
    dotnet tool restore >/dev/null
    dotnet restore src/Beacon.Server >/dev/null
    dotnet ef migrations add "${2:?name required}" --project src/Beacon.Server -o Data/Migrations
    rsync -a src/Beacon.Server/Data/Migrations/ "$src/src/Beacon.Server/Data/Migrations/" ;;
  publish)
    arch=$([ "$(uname -m)" = aarch64 ] && echo arm64 || echo x64)
    rm -rf out/server
    dotnet publish src/Beacon.Server -c Release -r "linux-$arch" --self-contained -o out/server
    echo "Published to $work/out/server" ;;
  *) echo "Unknown command: $1" >&2; exit 2 ;;
esac
