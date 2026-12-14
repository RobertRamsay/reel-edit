#!/usr/bin/env bash
# From Windows (Git Bash): copies the electron/ folder, ReelEdit.html and version.json to the Mac,
# runs tools/mac_release.sh there in a Terminal window of the logged-in session (codesign and
# notarytool need the unlocked login keychain, which plain SSH lacks; see mac_terminal_run.sh) and
# copies the release files back.
#
#   bash electron/tools/mac_release_remote.sh
#
# Settings: MAC_HOST (default: mac), REMOTE_DIR (default: ~/reel-edit-build), LOCAL_OUT.
set -eu
REPO="$(cd "$(dirname "$0")/../.." && pwd)"
MAC_HOST="${MAC_HOST:-mac}"; REMOTE_DIR="${REMOTE_DIR:-reel-edit-build}"
fail() { echo "mac_release_remote: $*" >&2; exit 1; }
r() { ssh -o BatchMode=yes -o ConnectTimeout=15 "$MAC_HOST" "$@"; }
r true || fail "cannot reach $MAC_HOST over SSH"
VER="$(grep -m1 '"version"' "$REPO/version.json" | cut -d'"' -f4)"

echo "== Sending the sources to $MAC_HOST:~/$REMOTE_DIR"
tar -C "$REPO" -cf /tmp/reel_mac_src.tar --exclude=node_modules --exclude=app --exclude=out electron ReelEdit.html version.json 2>/dev/null
r "mkdir -p ~/$REMOTE_DIR"
scp -q /tmp/reel_mac_src.tar "$MAC_HOST:/tmp/reel_mac_src.tar"
r "cd ~/$REMOTE_DIR && tar -xf /tmp/reel_mac_src.tar 2>/dev/null; rm -f /tmp/reel_mac_src.tar"

echo "== Building $VER on $MAC_HOST"
bash "$REPO/electron/tools/mac_terminal_run.sh" --host "$MAC_HOST" --name reel_mac_release --timeout 5400 -- \
    "cd ~/$REMOTE_DIR/electron && sh tools/mac_release.sh" \
    || fail "the release on $MAC_HOST failed (log: $MAC_HOST:/tmp/reel_mac_release.log)"

LOCAL_OUT="${LOCAL_OUT:-$REPO/../REEL_EDIT_release/RELEASE_${VER}_macOS}"
echo "== Copying the release to $LOCAL_OUT"
mkdir -p "$LOCAL_OUT"
scp -q "$MAC_HOST:$REMOTE_DIR/release/RELEASE_$VER/*" "$LOCAL_OUT/"
ls -l "$LOCAL_OUT"
