#!/usr/bin/env bash
# The one-time step for an export volume that already held exports/ BEFORE the export store started writing its root marker (W5.5).
#
#   bin/write-export-root-marker.sh <the export storage root: the value of Export:StoragePath>
#
# The retention sweep refuses to purge while exports/.portico-exports-root is missing, because a volume that is not mounted (or an empty one mounted over exports/) looks exactly like
# "no files", and reading that as "nothing to delete" would mark every expired export purged while the real files stay. The store writes the marker only when IT creates exports/, so a
# volume made by an earlier release has none: the sweep refuses it for good, and the only sign is a Warning in the scanner's log ("... REFUSED ...").
#
# Run this ONCE, as the user the scanner and the web process run as, after you have checked that the storage root is the real volume (mounted, and holding the exports you expect).
# It writes the marker with mode 0600, exactly as the store does. It never makes exports/ (a directory that is not there is not a volume that was ever written to), never follows a
# link, and never overwrites a marker that is already there.
#
# Exit status: 0 the marker is there (written now, or already), 2 refused (exports/ missing, or exports/ or the marker is a link), 64 usage.
set -euo pipefail
MARKER=".portico-exports-root"

if [[ $# -ne 1 || -z "$1" ]]; then
  echo "usage: bin/write-export-root-marker.sh <export storage root (Export:StoragePath)>" >&2
  exit 64
fi
exports="$1/exports"
marker="$exports/$MARKER"

refuse() { echo "REFUSED: $*" >&2; exit 2; }

[[ ! -L "$exports" ]] || refuse "$exports is a link. The store refuses a link at exports/, and so does this: nothing was written."
[[ -d "$exports" ]]   || refuse "$exports does not exist. This step is for a volume that already holds exports/; it does not create one (an unmounted volume would look the same). Nothing was written."
[[ ! -L "$marker" ]]  || refuse "$marker is a link. Nothing was written."
if [[ -e "$marker" ]]; then
  echo "already present: $marker (left as it is)"
  exit 0
fi

# noclobber makes the redirection an exclusive create (O_EXCL): it cannot follow a link that appeared since the check above, and it cannot overwrite a marker that appeared meanwhile.
( umask 077; set -o noclobber
  printf '%s\n' "Portico export store: written by bin/write-export-root-marker.sh on an upgrade, after an operator checked that this directory is the real export volume. The retention sweep refuses to purge while it is missing (an unmounted or empty volume). Keep it in backups." > "$marker" )
chmod 600 "$marker"
echo "wrote $marker"
