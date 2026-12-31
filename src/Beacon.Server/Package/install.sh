#!/bin/sh
# Installs the Outrider agent. Run it as root.
#   sh install.sh           install, or upgrade, and enroll this machine
#   sh install.sh --image   install into a reference image; machines deployed from the image enroll themselves
# Exit codes: 0 success, anything else is a failure.
set -eu
here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
image=
case "${1-}" in
  '') ;;
  --image) image=--image ;;
  *) echo "Unknown option: $1" >&2; exit 87 ;;
esac
[ "$(id -u)" = 0 ] || { echo "Run this as root, for example: sudo sh install.sh" >&2; exit 5; }
case "$(uname -m)" in
  x86_64) arch=x64 ;;
  aarch64) arch=arm64 ;;
  *) echo "There is no agent for $(uname -m) machines." >&2; exit 1 ;;
esac
agent="$here/outrider-agent-linux-$arch"
[ -f "$agent" ] || { echo "This package has no agent for $arch machines." >&2; exit 1; }
[ -f "$here/agent-config.json" ] || { echo "agent-config.json is missing. Extract the whole package first." >&2; exit 2; }
if [ -e /lib/ld-musl-x86_64.so.1 ] || [ -e /lib/ld-musl-aarch64.so.1 ]; then echo "Distributions based on musl, such as Alpine, are not supported." >&2; exit 1; fi
# The package may be on a disk that does not allow starting programs.
mkdir -p /opt/outrider-agent
start=$(mktemp -d /opt/outrider-agent/install.XXXXXX)
trap 'rm -rf "$start"' EXIT
cp "$agent" "$start/outrider-agent"
chmod 700 "$start/outrider-agent"
"$start/outrider-agent" install "$here/agent-config.json" $image
