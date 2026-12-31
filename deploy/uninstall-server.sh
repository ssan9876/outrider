#!/usr/bin/env bash
# Removes the Outrider server from Linux. Run as root:
#   uninstall-server.sh            removes the program and service; settings, certificates and backups stay in /var/lib/beacon
#   uninstall-server.sh --purge    removes those too. Devices can then never connect again without a new install package
# The PostgreSQL database is never touched. Remove the agents first: they stay on the devices otherwise.
set -euo pipefail
purge=
case "${1:-}" in '') ;; --purge) purge=yes ;; *) echo "Unknown option: $1" >&2; exit 2 ;; esac
[ "$(id -u)" = 0 ] || { echo "Run this as root." >&2; exit 1; }
systemctl disable --now beacon-server 2>/dev/null || true
rm -f /etc/systemd/system/beacon-server.service
rm -rf /etc/systemd/system/beacon-server.service.d
systemctl daemon-reload
rm -rf /opt/beacon /opt/beacon.previous /opt/beacon.next
if [ -n "$purge" ]; then
  rm -rf /var/lib/beacon
  userdel beacon 2>/dev/null || true
  echo "Outrider and its data were removed. The PostgreSQL database still exists; delete it yourself if you no longer need it."
else
  echo "Outrider was removed. Its settings, certificates and backups are still in /var/lib/beacon, and the PostgreSQL database still exists."
fi
