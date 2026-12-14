#!/bin/sh
# Builds the macOS release of Reel Edit: signed, notarised, stapled .app.zip and .dmg for Intel (x64)
# and Apple silicon (arm64). Modelled on the Amiga Dev Machine's tools/mac/mac_release.sh.
#
#   sh tools/mac_release.sh        (from the electron/ folder, in a Terminal window on the Mac)
#
# Needs: Node 20+ (~/.local/node/bin is added to PATH), the Developer ID certificate in the login
# keychain, and notarytool credentials saved as a keychain profile (never on the command line):
#   xcrun notarytool store-credentials polytricity-notary --apple-id <id> --team-id 6N9SMK537V
# Run it in a Terminal window, not over plain SSH: codesign and notarytool need the unlocked login
# keychain (from Windows: bash electron/tools/mac_release_remote.sh).
# Output: ~/reel-edit-build/release/RELEASE_<version>/ReelEdit_<version>_macOS_<arch>.{dmg,app.zip}
set -e

HERE="$(cd "$(dirname "$0")/.." && pwd)"
export PATH="$HOME/.local/node/bin:$PATH"
IDENTITY="${SIGN_ID:-Developer ID Application: Robert Ramsay (6N9SMK537V)}"
PROFILE="${NOTARY_PROFILE:-polytricity-notary}"
fail() { echo "mac_release: $*" >&2; exit 1; }
step() { echo; echo "==== $*"; }

command -v node >/dev/null || fail "no node (install it into ~/.local/node)"
security find-identity -v -p codesigning | grep -q "$IDENTITY" || fail "signing identity not in the keychain: $IDENTITY"
security show-keychain-info login.keychain-db >/dev/null 2>&1 || fail "the login keychain is locked: run this in a Terminal window on the Mac"
xcrun notarytool history --keychain-profile "$PROFILE" >/dev/null 2>&1 || fail "notarytool profile '$PROFILE' is not usable (xcrun notarytool store-credentials ...)"

VER="$(node -p "require('$HERE/../version.json').version")"
OUT="${OUT_DIR:-$HOME/reel-edit-build/release/RELEASE_$VER}"
mkdir -p "$OUT"

step "build, sign and notarise the apps ($VER)"
cd "$HERE"
SIGN_ID="$IDENTITY" NOTARY_PROFILE="$PROFILE" node build.js --arch both --sign

notarize() {
    xcrun notarytool submit "$1" --keychain-profile "$PROFILE" --wait > "$OUT/notary.log" 2>&1 || true
    cat "$OUT/notary.log"
    if ! grep -q "status: Accepted" "$OUT/notary.log"; then
        id=$(sed -n -E 's/^ *id: ([0-9a-f-]+).*/\1/p' "$OUT/notary.log" | head -1)
        [ -n "$id" ] && xcrun notarytool log "$id" --keychain-profile "$PROFILE"
        fail "notarisation of $(basename "$1") was not accepted"
    fi
}

for arch in x64 arm64; do
    app="$HERE/out/Reel Edit-darwin-$arch/Reel Edit.app"
    [ -d "$app" ] || fail "missing $app"
    step "check the $arch app"
    codesign --verify --deep --strict --verbose=2 "$app"
    xcrun stapler staple "$app" || true     # already stapled by the packager; harmless if so
    xcrun stapler validate "$app"
    spctl -a -vv -t exec "$app"

    base="ReelEdit_${VER}_macOS_$arch"
    ditto -c -k --sequesterRsrc --keepParent "$app" "$OUT/$base.app.zip"

    step "$arch DMG"
    stage="$(mktemp -d "${TMPDIR:-/tmp}/reeldmg.XXXXXX")"
    ditto "$app" "$stage/Reel Edit.app"
    ln -s /Applications "$stage/Applications"
    rm -f "$OUT/$base.dmg"
    hdiutil create -volname "Reel Edit $VER" -srcfolder "$stage" -ov -format UDZO "$OUT/$base.dmg"
    rm -rf "$stage"
    codesign --force --timestamp --sign "$IDENTITY" "$OUT/$base.dmg"
    notarize "$OUT/$base.dmg"
    xcrun stapler staple "$OUT/$base.dmg"
    xcrun stapler validate "$OUT/$base.dmg"
    spctl -a -vv -t open --context context:primary-signature "$OUT/$base.dmg"
done

step "Done"
ls -l "$OUT"
