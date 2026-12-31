#!/usr/bin/env bash
# Installs or upgrades the Outrider server on Linux. Run as root:
#   install-server.sh <server folder> <address agents will use>
#   install-server.sh <server folder>                 upgrade; the address stays as it is
# The first installation asks for the PostgreSQL connection string. For unattended use, set BEACON_DATABASE.
#
# An upgrade makes a backup first. If the new version does not start, the old one and its data come back by themselves.
#   --no-backup   upgrade without a backup, and so without a way back
set -euo pipefail
app=/opt/beacon previous=/opt/beacon.previous next=/opt/beacon.next data=/var/lib/beacon
unit=/etc/systemd/system/beacon-server.service
backup=yes args=()
for a in "$@"; do case "$a" in --no-backup) backup= ;; -*) echo "Unknown option: $a" >&2; exit 2 ;; *) args+=("$a") ;; esac; done
fail() { echo "$*" >&2; exit 1; }
[ "$(id -u)" = 0 ] || fail "Run this as root."
files="${args[0]:-}"; host="${args[1]:-}"
[ -n "$files" ] || fail "Usage: install-server.sh [--no-backup] <server folder> <address agents will use>"
here="$(cd "$(dirname "$0")" && pwd)"
[ -f "$files/beacon-server" ] || fail "$files does not contain beacon-server."
[ -f "$here/beacon-server.service" ] || fail "beacon-server.service is missing beside this script."
as_server() { runuser -u beacon -- "$@"; }

if [ ! -f $data/settings.json ]; then
  [ -n "$host" ] || fail "Also give the name or IP address that agents will use."
  if [ -z "${BEACON_DATABASE:-}" ]; then
    [ -t 0 ] || fail "Set BEACON_DATABASE to the PostgreSQL connection string."
    # Asked for rather than passed in, so the password stays out of the shell's history.
    read -rsp 'PostgreSQL connection string (Host=...;Port=...;Database=...;Username=...;Password=...): ' BEACON_DATABASE; echo
  fi
fi
id beacon >/dev/null 2>&1 || useradd --system --home-dir $data --shell /usr/sbin/nologin beacon
install -d -m 700 -o beacon -g beacon $data
if [ ! -f $data/settings.json ]; then
  json() { printf '%s' "$1" | sed 's/\\/\\\\/g; s/"/\\"/g'; }
  (umask 077; printf '{\n  "Beacon": {\n    "PublicHost": "%s",\n    "Database": "%s"\n  }\n}\n' "$(json "$host")" "$(json "$BEACON_DATABASE")" > $data/settings.json)
  chown beacon:beacon $data/settings.json
fi

# Everything that can fail without harm comes before the running server is touched.
rm -rf $next
install -d -m 755 $next
cp -r "$files"/. $next/
chown -R root:root $next
chmod 755 $next/beacon-server
version=$($next/beacon-server version) || fail "The new server does not start on this machine, so nothing was changed. Is it for the right processor?"

upgrade=; [ -f $app/beacon-server ] && upgrade=yes
saved=
if [ -n "$upgrade" ]; then
  echo "Stopping the server for the upgrade to $version."
  systemctl stop beacon-server
  if [ -n "$backup" ]; then
    # By the old version and after it has stopped, so that nothing is missing.
    if ! saved=$(as_server $app/beacon-server backup); then
      systemctl start beacon-server
      rm -rf $next
      fail "The backup failed, so nothing was changed and the old version runs again. Solve this first, or use --no-backup."
    fi
    echo "Backup: $saved"
  fi
  rm -rf $previous
  mv $app $previous
  [ ! -f $unit ] || cp $unit $previous/beacon-server.service
fi
mv $next $app

go_back() {
  echo "The new version did not start:" >&2
  journalctl -u beacon-server -n 20 --no-pager -o cat >&2 || true
  systemctl stop beacon-server || true
  [ -n "$upgrade" ] || fail "See 'journalctl -u beacon-server'. After solving the problem, run this script again."
  [ -n "$saved" ] || fail "There is no backup to return to. The old program is in $previous."
  echo "Returning to the old version and its data." >&2
  rm -rf $app
  cp -a $previous $app
  mv $app/beacon-server.service $unit
  systemctl daemon-reload
  as_server $app/beacon-server restore "$saved" >&2 || fail "The data could not be restored. Solve the problem, then run: runuser -u beacon -- $app/beacon-server restore $saved && systemctl start beacon-server"
  systemctl reset-failed beacon-server || true
  systemctl start beacon-server || fail "The old version does not start either. See 'journalctl -u beacon-server'."
  fail "The upgrade was undone. The old version is running again."
}
install -m 644 "$here/beacon-server.service" $unit
systemctl daemon-reload
systemctl enable beacon-server 2>/dev/null
# A big database can take a while to bring up to date.
systemctl start --no-block beacon-server
as_server $app/beacon-server health "${BEACON_START_SECONDS:-300}" >/dev/null || go_back
echo "Outrider $version is running."
[ -z "$host" ] || echo "Console: https://$host:8443"
[ -z "$upgrade" ] || echo "The old program stays in $previous until the next upgrade."
[ ! -f $data/setup-token.txt ] || echo "Setup token: $(cat $data/setup-token.txt)"
