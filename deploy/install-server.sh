#!/usr/bin/env bash
# Installs or upgrades the server on Linux. Run as root:
#   install-server.sh <published folder> <address agents will use>
# On first install, set BEACON_DATABASE to the PostgreSQL connection string.
set -euo pipefail
[ "$(id -u)" = 0 ] || { echo "Run this as root." >&2; exit 1; }
files="${1:?published folder required}"; host="${2:?server address required}"
here="$(cd "$(dirname "$0")" && pwd)"
[ -f "$files/beacon-server" ] || { echo "$files does not contain beacon-server." >&2; exit 1; }
id beacon >/dev/null 2>&1 || useradd --system --home-dir /var/lib/beacon --shell /usr/sbin/nologin beacon
install -d -m 700 -o beacon -g beacon /var/lib/beacon
if [ ! -f /var/lib/beacon/settings.json ]; then
  : "${BEACON_DATABASE:?Set BEACON_DATABASE to the PostgreSQL connection string}"
  json() { printf '%s' "$1" | sed 's/\\/\\\\/g; s/"/\\"/g'; }
  (umask 077; printf '{\n  "Beacon": {\n    "PublicHost": "%s",\n    "Database": "%s"\n  }\n}\n' "$(json "$host")" "$(json "$BEACON_DATABASE")" > /var/lib/beacon/settings.json)
  chown beacon:beacon /var/lib/beacon/settings.json
fi
systemctl stop beacon-server 2>/dev/null || true
install -d -m 755 /opt/beacon
rm -rf /opt/beacon/*
cp -r "$files"/. /opt/beacon/
chown -R root:root /opt/beacon
chmod 755 /opt/beacon/beacon-server
install -m 644 "$here/beacon-server.service" /etc/systemd/system/beacon-server.service
systemctl daemon-reload
systemctl enable --now beacon-server
echo "Console: https://$host:8443"
[ ! -f /var/lib/beacon/setup-token.txt ] || echo "Setup token: $(cat /var/lib/beacon/setup-token.txt)"
