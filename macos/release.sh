#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

APP_NAME="CaptureViewer"
APP_VERSION="${APP_VERSION:-1.0.0}"
SIGN_IDENTITY="${SIGN_IDENTITY:-}"
NOTARY_PROFILE="${NOTARY_PROFILE:-}"

if [[ -z "$SIGN_IDENTITY" ]]; then
    cat >&2 <<'EOF'
Usage:
  SIGN_IDENTITY="Developer ID Application: Your Name (TEAMID)" \
  NOTARY_PROFILE="your-notarytool-profile" \
  APP_VERSION="1.0.0" \
  ./release.sh

Tips:
  - List signing identities: security find-identity -v -p codesigning
  - Store notary credentials once:
      xcrun notarytool store-credentials "your-notarytool-profile" \
        --apple-id "you@example.com" --team-id "TEAMID" --password "<app-specific-password>"
EOF
    exit 1
fi

BUILD_DIR="$SCRIPT_DIR/build"
DIST_DIR="$SCRIPT_DIR/dist"
APP_BUNDLE="$BUILD_DIR/$APP_NAME.app"
DRIVER_BIN="$APP_BUNDLE/Contents/PlugIns/CaptureViewerSink.driver/Contents/MacOS/CaptureViewerSink"
APP_BIN="$APP_BUNDLE/Contents/MacOS/$APP_NAME"
DMG_NAME="${APP_NAME}-${APP_VERSION}-macos-universal.dmg"
DMG_PATH="$DIST_DIR/$DMG_NAME"

mkdir -p "$DIST_DIR"

UNIVERSAL=1 SIGN_IDENTITY="$SIGN_IDENTITY" APP_VERSION="$APP_VERSION" "$SCRIPT_DIR/build-app.sh"

echo "Verifying universal architectures..."
lipo -info "$APP_BIN"
lipo -info "$DRIVER_BIN"

echo "Verifying code signatures..."
codesign --verify --deep --strict --verbose=2 "$APP_BUNDLE"

if [[ -n "$NOTARY_PROFILE" ]]; then
    APP_ZIP="$DIST_DIR/${APP_NAME}-${APP_VERSION}-notarize.zip"
    rm -f "$APP_ZIP"
    echo "Creating zip for app notarization..."
    ditto -c -k --keepParent "$APP_BUNDLE" "$APP_ZIP"

    echo "Submitting app to Apple notarization service..."
    xcrun notarytool submit "$APP_ZIP" --keychain-profile "$NOTARY_PROFILE" --wait
    rm -f "$APP_ZIP"

    echo "Stapling notarization ticket to $APP_BUNDLE..."
    xcrun stapler staple "$APP_BUNDLE"
fi

DMG_BG="$SCRIPT_DIR/Resources/dmg-background.png"
if [[ ! -f "$DMG_BG" ]]; then
    echo "Generating DMG background image..."
    swift "$SCRIPT_DIR/Scripts/generate-dmg-bg.swift"
fi

echo "Creating drag-and-drop DMG at $DMG_PATH..."
DMG_STAGING="$(mktemp -d)"
RW_DMG="$DIST_DIR/${APP_NAME}-${APP_VERSION}-rw.dmg"
MOUNT_DEV=""

cleanup() {
    if [[ -n "$MOUNT_DEV" ]]; then
        hdiutil detach "$MOUNT_DEV" -quiet 2>/dev/null || hdiutil detach -force "$MOUNT_DEV" -quiet 2>/dev/null || true
    fi
    rm -rf "$DMG_STAGING" "$RW_DMG"
}
trap cleanup EXIT

cp -R "$APP_BUNDLE" "$DMG_STAGING/"
ln -s /Applications "$DMG_STAGING/Applications"
mkdir -p "$DMG_STAGING/.background"
cp "$DMG_BG" "$DMG_STAGING/.background/background.png"

rm -f "$RW_DMG" "$DMG_PATH"
hdiutil create -volname "$APP_NAME" -srcfolder "$DMG_STAGING" -fs HFS+ -fsargs "-c c=64,a=16,e=16" -format UDRW -ov "$RW_DMG"

STAGING_MB="$(du -sm "$DMG_STAGING" | awk '{print $1}')"
hdiutil resize -size "$((STAGING_MB + 25))m" "$RW_DMG"

ATTACH_OUTPUT="$(hdiutil attach -readwrite -noverify -noautoopen "$RW_DMG")"
MOUNT_DEV="$(echo "$ATTACH_OUTPUT" | awk '/\/Volumes\// {print $1; exit}')"
MOUNT_DIR="$(echo "$ATTACH_OUTPUT" | sed -n 's/.*\(\/Volumes\/.*\)/\1/p' | head -n 1)"
VOL_NAME="$(basename "$MOUNT_DIR")"

echo "Configuring Finder DMG window layout on $VOL_NAME..."
osascript <<EOF
tell application "Finder"
    tell disk "$VOL_NAME"
        open
        set current view of container window to icon view
        set toolbar visible of container window to false
        set statusbar visible of container window to false
        set the bounds of container window to {200, 120, 820, 520}
        set viewOptions to the icon view options of container window
        set arrangement of viewOptions to not arranged
        set icon size of viewOptions to 112
        set text size of viewOptions to 13
        set background picture of viewOptions to file ".background:background.png"
        set position of item "${APP_NAME}.app" of container window to {165, 185}
        set position of item "Applications" of container window to {455, 185}
        update without registering applications
        delay 1
        close
        open
        delay 1
        close
    end tell
end tell
EOF

sync
sleep 1

for _ in 1 2 3 4 5; do
    if hdiutil detach "$MOUNT_DEV"; then
        MOUNT_DEV=""
        break
    fi
    sleep 2
done
if [[ -n "$MOUNT_DEV" ]]; then
    hdiutil detach -force "$MOUNT_DEV"
    MOUNT_DEV=""
fi

hdiutil convert "$RW_DMG" -format UDZO -imagekey zlib-level=9 -ov -o "$DMG_PATH"
rm -f "$RW_DMG"

echo "Signing DMG..."
codesign --force --timestamp --sign "$SIGN_IDENTITY" "$DMG_PATH"

if [[ -n "$NOTARY_PROFILE" ]]; then
    echo "Submitting DMG to Apple notarization service..."
    xcrun notarytool submit "$DMG_PATH" --keychain-profile "$NOTARY_PROFILE" --wait

    echo "Stapling notarization ticket to $DMG_PATH..."
    xcrun stapler staple "$DMG_PATH"

    echo "Validating stapled DMG..."
    xcrun stapler validate "$DMG_PATH"
fi

echo "Release artifact ready: $DMG_PATH"
