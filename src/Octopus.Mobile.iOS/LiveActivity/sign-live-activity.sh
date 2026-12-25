#!/usr/bin/env bash
set -euo pipefail

# Syncs CFBundleShortVersionString / CFBundleVersion onto the embedded OctopusLiveActivity.appex
# and, for signed device builds, embeds its matching provisioning profile and signs it with the
# distribution/development identity before MSBuild signs the outer .app bundle.
#
# Usage:
#   sign-live-activity.sh <appex-dir> <short-version> <build-version> [codesign-key] [profile-path-or-name]

APPEX_DIR="${1:?appex dir required}"
SHORT_VER="${2:-}"
BUILD_VER="${3:-}"
CODESIGN_KEY="${4:-}"
PROFILE_HINT="${5:-}"
BUNDLE_ID="com.aidotnet.octopus.mobile.liveactivity"

INFO_PLIST="$APPEX_DIR/Info.plist"
if [ -n "$SHORT_VER" ]; then
  plutil -replace CFBundleShortVersionString -string "$SHORT_VER" "$INFO_PLIST"
fi
if [ -n "$BUILD_VER" ]; then
  plutil -replace CFBundleVersion -string "$BUILD_VER" "$INFO_PLIST"
fi

# Skip real codesigning when no signing key was provided (simulator or unsigned CI builds).
if [ -z "$CODESIGN_KEY" ]; then
  exit 0
fi

find_profile() {
  local hint="$1"
  if [ -n "$hint" ] && [ -f "$hint" ]; then
    echo "$hint"
    return 0
  fi

  local dir
  for dir in \
    "$HOME/Library/Developer/Xcode/UserData/Provisioning Profiles" \
    "$HOME/Library/MobileDevice/Provisioning Profiles"; do
    [ -d "$dir" ] || continue
    local candidate
    for candidate in "$dir"/*.mobileprovision; do
      [ -f "$candidate" ] || continue
      local plist
      plist="$(security cms -D -i "$candidate" 2>/dev/null || true)"
      [ -n "$plist" ] || continue
      local app_id name uuid
      app_id="$(printf '%s' "$plist" | plutil -extract Entitlements.application-identifier raw -o - - 2>/dev/null || true)"
      name="$(printf '%s' "$plist" | plutil -extract Name raw -o - - 2>/dev/null || true)"
      uuid="$(printf '%s' "$plist" | plutil -extract UUID raw -o - - 2>/dev/null || true)"

      if [ -n "$hint" ] && { [ "$name" = "$hint" ] || [ "$uuid" = "$hint" ]; }; then
        echo "$candidate"
        return 0
      fi
      if [ -z "$hint" ] && [[ "$app_id" == *".$BUNDLE_ID" ]]; then
        echo "$candidate"
        return 0
      fi
    done
  done
  return 1
}

PROFILE_PATH="$(find_profile "$PROFILE_HINT" || true)"
if [ -z "$PROFILE_PATH" ]; then
  echo "Error: no provisioning profile found for $BUNDLE_ID (hint: '$PROFILE_HINT')" >&2
  exit 1
fi

cp "$PROFILE_PATH" "$APPEX_DIR/embedded.mobileprovision"

TMP_ENTITLEMENTS="$(mktemp -t octopus-liveactivity-entitlements.XXXXXX.plist)"
trap 'rm -f "$TMP_ENTITLEMENTS"' EXIT

python3 - "$PROFILE_PATH" "$TMP_ENTITLEMENTS" <<'PY'
import plistlib, subprocess, sys

profile_path, out_path = sys.argv[1], sys.argv[2]
raw = subprocess.check_output(["security", "cms", "-D", "-i", profile_path])
prof = plistlib.loads(raw)
src = prof.get("Entitlements", {})
out = {}
for key in (
    "application-identifier",
    "com.apple.developer.team-identifier",
    "com.apple.security.application-groups",
    "get-task-allow",
    "beta-reports-active",
):
    if key in src:
        out[key] = src[key]
with open(out_path, "wb") as f:
    plistlib.dump(out, f)
PY

codesign --force --sign "$CODESIGN_KEY" --entitlements "$TMP_ENTITLEMENTS" --timestamp=none "$APPEX_DIR"
echo "Signed $APPEX_DIR with '$CODESIGN_KEY' using profile '$(basename "$PROFILE_PATH")'"
