#!/usr/bin/env bash
# Installs, upgrades, breaks and removes a real server on this machine. Only for throwaway machines, such as the ones that GitHub starts.
#   sudo OUTRIDER_THROWAWAY=yes tests/install/linux.sh <server folder> [<server folder of an older version, to upgrade from>]
# Needs PostgreSQL on this machine, with the "postgres" system user, and curl.
set -euo pipefail
[ "${OUTRIDER_THROWAWAY:-}" = yes ] || { echo "This removes any Outrider server from this machine. Set OUTRIDER_THROWAWAY=yes if that is fine." >&2; exit 1; }
server="$(cd "${1:?server folder required}" && pwd)"; old="$(cd "${2:-$1}" && pwd)"; deploy="$(cd "$(dirname "$0")/../../deploy" && pwd)"
work=$(mktemp -d); trap 'rm -rf "$work"' EXIT; chmod 755 "$work"
password="test-$RANDOM$RANDOM"
sql() { (cd /; runuser -u postgres -- psql -qAt "$@"); }
step() { echo; echo "=== $*"; }
must() { "$@" || { echo "FAILED: $*" >&2; exit 1; }; }
must_fail() { if "$@"; then echo "FAILED, this should not work: $*" >&2; exit 1; fi; }
users() { sql -d outrider -c 'SELECT string_agg("Username", $$,$$) FROM "Users"'; }
healthy() { systemctl is-active -q beacon-server && [ "$(curl -sk https://127.0.0.1:8443/api/health)" = '{"status":"ok"}' ]; }

# Versions before 0.11 cannot answer the script's questions, so theirs is set up by hand.
install_old() {
  if [ "$old" = "$server" ]; then "$deploy/install-server.sh" "$server" "$1" && healthy; return; fi
  id beacon >/dev/null 2>&1 || useradd --system --home-dir /var/lib/beacon --shell /usr/sbin/nologin beacon
  install -d -m 700 -o beacon -g beacon /var/lib/beacon
  (umask 077; printf '{"Beacon": {"PublicHost":"%s","Database":"%s"}}' "$1" "$BEACON_DATABASE" > /var/lib/beacon/settings.json); chown beacon:beacon /var/lib/beacon/settings.json
  cp -r "$old" /opt/beacon; cp "$deploy/beacon-server.service" /etc/systemd/system/; systemctl daemon-reload; systemctl enable --now beacon-server
}

"$deploy/uninstall-server.sh" --purge
sql -c 'DROP DATABASE IF EXISTS outrider' -c 'DROP ROLE IF EXISTS outrider' -c "CREATE ROLE outrider LOGIN PASSWORD '$password'" -c 'CREATE DATABASE outrider OWNER outrider'

step "Wrong use is refused"
must_fail env -u BEACON_DATABASE "$deploy/install-server.sh" "$server" localhost </dev/null
must_fail "$deploy/install-server.sh" "$work" localhost

step "First installation"
export BEACON_DATABASE="Host=127.0.0.1;Database=outrider;Username=outrider;Password=$password"
must install_old localhost
[ "$(stat -c '%a %U' /var/lib/beacon/settings.json)" = "600 beacon" ]
token=$(cat /var/lib/beacon/setup-token.txt)
must curl -skf -H 'X-Beacon: 1' -H 'Content-Type: application/json' -d "{\"token\":\"$token\",\"username\":\"admin\",\"password\":\"correct horse battery\"}" https://127.0.0.1:8443/api/setup
[ "$(users)" = admin ]

step "Upgrade"
must "$deploy/install-server.sh" "$server"
must healthy
[ "$(users)" = admin ]
[ -x /opt/beacon.previous/beacon-server ]
[ "$(find /var/lib/beacon/backups -name 'outrider-*.tar.gz' | wc -l)" -ge 1 ]

step "A version that harms the database and does not start is undone"
mkdir "$work/broken"
cat > "$work/broken/beacon-server" <<BROKEN
#!/bin/bash
[ "\$1" != version ] || { echo 99.0.0; exit 0; }
[ "\$1" != health ] || { sleep 5; exit 1; }
PGPASSWORD='$password' psql -h 127.0.0.1 -U outrider outrider -c 'DELETE FROM "Users"'
echo "This version is broken."; exit 1
BROKEN
must_fail "$deploy/install-server.sh" "$work/broken"
must healthy
[ "$(users)" = admin ]
[ "$(/opt/beacon/beacon-server version)" = "$("$server/beacon-server" version)" ]

step "A program that cannot run at all changes nothing"
mkdir "$work/wrong"; echo nonsense > "$work/wrong/beacon-server"
before=$(systemctl show -p MainPID --value beacon-server)
must_fail "$deploy/install-server.sh" "$work/wrong"
[ "$(systemctl show -p MainPID --value beacon-server)" = "$before" ]

step "Without a backup there is no upgrade, unless it is asked for"
cp -p /var/lib/beacon/settings.json "$work/settings"
sed -i 's|"Beacon": {|"Beacon": { "PostgresTools": "/nowhere",|' /var/lib/beacon/settings.json
must_fail "$deploy/install-server.sh" "$server"
must healthy
must "$deploy/install-server.sh" --no-backup "$server"
must healthy
cp -p "$work/settings" /var/lib/beacon/settings.json

step "Removal"
must "$deploy/uninstall-server.sh"
must_fail systemctl cat beacon-server
[ ! -e /opt/beacon ] && [ -f /var/lib/beacon/certs/ca.key ]
must "$deploy/uninstall-server.sh" --purge
[ ! -e /var/lib/beacon ]
[ "$(users)" = admin ]
sql -c 'DROP DATABASE outrider' -c 'DROP ROLE outrider'
echo; echo "All installation tests passed."
