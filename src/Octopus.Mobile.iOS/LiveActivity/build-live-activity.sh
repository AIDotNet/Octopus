#!/usr/bin/env bash
set -euo pipefail

# Compiles the shared Swift ActivityKit bridge (libOctopusLiveActivityBridge.a) and
# Dynamic Island Widget Extension bundle (OctopusLiveActivity.appex) with a single shared
# Swift module name ("OctopusLiveActivity") so ActivityKit matches ActivityAttributes across processes.
#
# Usage: build-live-activity.sh <iossimulator-arm64|iossimulator-x64|ios-arm64> <output-dir>

RID="${1:-iossimulator-arm64}"
OUT_DIR="${2:?output dir required}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

case "$RID" in
  iossimulator-arm64)
    SDK_NAME="iphonesimulator"
    TARGET="arm64-apple-ios16.2-simulator"
    ;;
  iossimulator-x64)
    SDK_NAME="iphonesimulator"
    TARGET="x86_64-apple-ios16.2-simulator"
    ;;
  ios-arm64)
    SDK_NAME="iphoneos"
    TARGET="arm64-apple-ios16.2"
    ;;
  *)
    echo "Unsupported RuntimeIdentifier for Live Activity: $RID" >&2
    exit 1
    ;;
esac

SDK_PATH="$(xcrun --sdk "$SDK_NAME" --show-sdk-path)"
OBJ_DIR="$OUT_DIR/obj"
APPEX_DIR="$OUT_DIR/OctopusLiveActivity.appex"

mkdir -p "$OBJ_DIR" "$APPEX_DIR"

# 1. Host-side static library (linked into main .NET iOS app executable)
xcrun --sdk "$SDK_NAME" swiftc \
  -sdk "$SDK_PATH" \
  -target "$TARGET" \
  -module-name OctopusLiveActivity \
  -parse-as-library \
  -whole-module-optimization \
  -O \
  -c \
  -o "$OBJ_DIR/OctopusLiveActivityBridge.o" \
  "$SCRIPT_DIR/OctopusLiveActivityAttributes.swift" \
  "$SCRIPT_DIR/OctopusLiveActivityBridge.swift"

xcrun libtool -static -o "$OUT_DIR/libOctopusLiveActivityBridge.a" "$OBJ_DIR/OctopusLiveActivityBridge.o"

# 2. Native SwiftUI WidgetKit Extension (.appex) embedded into PlugIns/OctopusLiveActivity.appex
xcrun --sdk "$SDK_NAME" swiftc \
  -sdk "$SDK_PATH" \
  -target "$TARGET" \
  -module-name OctopusLiveActivity \
  -parse-as-library \
  -application-extension \
  -O \
  -Xlinker -e -Xlinker _NSExtensionMain \
  -framework Foundation \
  -framework SwiftUI \
  -framework WidgetKit \
  -framework ActivityKit \
  -o "$APPEX_DIR/OctopusLiveActivity" \
  "$SCRIPT_DIR/OctopusLiveActivityAttributes.swift" \
  "$SCRIPT_DIR/OctopusLiveActivityWidget.swift"

cp "$SCRIPT_DIR/ExtensionInfo.plist" "$APPEX_DIR/Info.plist"
codesign --force --sign - "$APPEX_DIR" >/dev/null 2>&1 || true

echo "Built iOS Live Activity ($RID): $OUT_DIR/libOctopusLiveActivityBridge.a + $APPEX_DIR"
