#!/bin/sh
# Offline restore for a standard SNM systemd install. Run on the Master host as root.
# For Docker installs, stop the container and run:
#   docker run --rm -v <data-volume>:/data ghcr.io/<owner>/snm-master:latest restore --data-dir /data --file /data/backups/@@KIND@@/@@ID@@.db
set -eu
umask 077
[ "$(id -u)" = 0 ] || { echo 'Run this script as root on the Master host.' >&2; exit 1; }
DATA=@@DATA@@
FILE=${1:-"$DATA/backups/@@KIND@@/@@ID@@.db"}
BIN=${SNM_BIN:-/opt/snm-master/snm-master}
UNIT=${SNM_UNIT:-snm-master.service}
run() { runuser -u snm-master -- env HOME="$DATA" DOTNET_BUNDLE_EXTRACT_BASE_DIR="$DATA/.net" "$BIN" restore --data-dir "$DATA" "$@"; }
cd "$(dirname "$BIN")"
run --file "$FILE" --dry-run
systemctl is-active --quiet "$UNIT" || { echo 'Service is not active; use the offline CLI directly.' >&2; exit 1; }
printf 'Type RESTORE to stop the Master and replace its database: '
IFS= read -r answer && [ "$answer" = RESTORE ] || exit 1
# A validation failure after the stop must not leave the old service offline.
trap 'systemctl start "$UNIT" || :' EXIT
systemctl stop "$UNIT"
result=$(run --file "$FILE")
id=${result#restore-id=}
case "$id" in ''|*[!0-9a-f]*) echo 'Unexpected transaction ID' >&2; exit 1;; esac
[ "${#id}" = 32 ] || exit 1
systemctl start "$UNIT"
trap - EXIT
n=0
while [ "$n" -lt 120 ]; do
  if [ -f "$DATA/.snm-restore-$id/accepted" ]; then echo "Restore accepted. Safety copy: $DATA/.snm-restore-$id"; exit 0; fi
  if [ -f "$DATA/.snm-restore-$id/rolled-back" ]; then echo 'Startup failed; original database restored. Check journalctl -u snm-master.' >&2; exit 1; fi
  sleep 1; n=$((n+1))
done
echo 'No startup receipt yet. Check the service journal; do not delete the safety copy.' >&2
exit 1
