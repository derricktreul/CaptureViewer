#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

APP_NAME="CaptureViewer"
APP_VERSION="${APP_VERSION:-1.0.0}"
BUNDLE_ID="${BUNDLE_ID:-com.derricktreul.CaptureViewer}"
DRIVER_NAME="CaptureViewerSink"
DRIVER_BUNDLE_ID="${DRIVER_BUNDLE_ID:-${BUNDLE_ID}.SilentOutput}"
UNIVERSAL="${UNIVERSAL:-0}"
SIGN_IDENTITY="${SIGN_IDENTITY:--}"
SWIFT_BUILD_FLAGS="${SWIFT_BUILD_FLAGS:-}"

BUILD_DIR="$SCRIPT_DIR/build"
APP_BUNDLE="$BUILD_DIR/$APP_NAME.app"
CONTENTS_DIR="$APP_BUNDLE/Contents"
MACOS_DIR="$CONTENTS_DIR/MacOS"
RESOURCES_DIR="$CONTENTS_DIR/Resources"
PLUGINS_DIR="$CONTENTS_DIR/PlugIns"

DRIVER_BUNDLE="$PLUGINS_DIR/$DRIVER_NAME.driver"
DRIVER_CONTENTS="$DRIVER_BUNDLE/Contents"
DRIVER_MACOS="$DRIVER_CONTENTS/MacOS"

echo "Assembling $APP_BUNDLE (version $APP_VERSION, universal=$UNIVERSAL)..."
rm -rf "$APP_BUNDLE"
mkdir -p "$MACOS_DIR" "$RESOURCES_DIR" "$DRIVER_MACOS"

EXTRA_FLAGS=()
if [[ -n "$SWIFT_BUILD_FLAGS" ]]; then
    read -r -a EXTRA_FLAGS <<< "$SWIFT_BUILD_FLAGS"
fi

if [[ "$UNIVERSAL" == "1" ]]; then
    echo "Building $APP_NAME (arm64 + x86_64 release)..."
    swift build -c release --triple arm64-apple-macosx ${EXTRA_FLAGS[@]+"${EXTRA_FLAGS[@]}"}
    swift build -c release --triple x86_64-apple-macosx ${EXTRA_FLAGS[@]+"${EXTRA_FLAGS[@]}"}

    ARM64_BIN="$(swift build -c release --triple arm64-apple-macosx --show-bin-path ${EXTRA_FLAGS[@]+"${EXTRA_FLAGS[@]}"})/$APP_NAME"
    X86_64_BIN="$(swift build -c release --triple x86_64-apple-macosx --show-bin-path ${EXTRA_FLAGS[@]+"${EXTRA_FLAGS[@]}"})/$APP_NAME"

    if [[ ! -f "$ARM64_BIN" || ! -f "$X86_64_BIN" ]]; then
        echo "Error: missing universal build slice ($ARM64_BIN / $X86_64_BIN)" >&2
        exit 1
    fi

    lipo -create "$ARM64_BIN" "$X86_64_BIN" -output "$MACOS_DIR/$APP_NAME"
    DRIVER_ARCH_FLAGS=(-arch arm64 -arch x86_64)
else
    echo "Building $APP_NAME (native release)..."
    swift build -c release ${EXTRA_FLAGS[@]+"${EXTRA_FLAGS[@]}"}
    BIN_PATH="$(swift build -c release --show-bin-path ${EXTRA_FLAGS[@]+"${EXTRA_FLAGS[@]}"})/$APP_NAME"
    if [[ ! -f "$BIN_PATH" ]]; then
        echo "Error: compiled binary not found at $BIN_PATH" >&2
        exit 1
    fi
    cp "$BIN_PATH" "$MACOS_DIR/$APP_NAME"
    DRIVER_ARCH_FLAGS=()
fi

chmod +x "$MACOS_DIR/$APP_NAME"

ICON_SRC="$SCRIPT_DIR/Resources/AppIcon.icns"
if [[ ! -f "$ICON_SRC" && -f "$SCRIPT_DIR/Scripts/generate-icon.swift" ]]; then
    echo "Generating AppIcon.icns..."
    swift "$SCRIPT_DIR/Scripts/generate-icon.swift"
fi
if [[ -f "$ICON_SRC" ]]; then
    cp "$ICON_SRC" "$RESOURCES_DIR/AppIcon.icns"
fi

cat > "$CONTENTS_DIR/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleDevelopmentRegion</key>
    <string>en</string>
    <key>CFBundleExecutable</key>
    <string>${APP_NAME}</string>
    <key>CFBundleIconFile</key>
    <string>AppIcon</string>
    <key>CFBundleIdentifier</key>
    <string>${BUNDLE_ID}</string>
    <key>CFBundleInfoDictionaryVersion</key>
    <string>6.0</string>
    <key>CFBundleName</key>
    <string>${APP_NAME}</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleShortVersionString</key>
    <string>${APP_VERSION}</string>
    <key>CFBundleVersion</key>
    <string>1</string>
    <key>LSApplicationCategoryType</key>
    <string>public.app-category.video</string>
    <key>LSMinimumSystemVersion</key>
    <string>14.0</string>
    <key>NSCameraUsageDescription</key>
    <string>CaptureViewer needs camera access to display the live video feed from your capture card.</string>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>NSMicrophoneUsageDescription</key>
    <string>CaptureViewer needs audio input access to play capture card audio for Discord screen sharing.</string>
</dict>
</plist>
EOF

echo "Building $DRIVER_NAME.driver..."
clang "${DRIVER_ARCH_FLAGS[@]+"${DRIVER_ARCH_FLAGS[@]}"}" -bundle -O2 -Wall -Wextra -Werror -fvisibility=hidden \
    -mmacosx-version-min=14.0 \
    -framework CoreAudio -framework CoreFoundation \
    "$SCRIPT_DIR/Driver/$DRIVER_NAME.c" \
    -o "$DRIVER_MACOS/$DRIVER_NAME"

cat > "$DRIVER_CONTENTS/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleDevelopmentRegion</key>
    <string>en</string>
    <key>CFBundleExecutable</key>
    <string>${DRIVER_NAME}</string>
    <key>CFBundleIdentifier</key>
    <string>${DRIVER_BUNDLE_ID}</string>
    <key>CFBundleInfoDictionaryVersion</key>
    <string>6.0</string>
    <key>CFBundleName</key>
    <string>${DRIVER_NAME}</string>
    <key>CFBundlePackageType</key>
    <string>BNDL</string>
    <key>CFBundleShortVersionString</key>
    <string>${APP_VERSION}</string>
    <key>CFBundleVersion</key>
    <string>1</string>
    <key>CFPlugInDynamicRegistration</key>
    <false/>
    <key>CFPlugInFactories</key>
    <dict>
        <key>A8F24C10-5E3B-4B9A-9D1C-7E6F4A2B8C01</key>
        <string>CaptureViewerSink_Create</string>
    </dict>
    <key>CFPlugInTypes</key>
    <dict>
        <key>443ABAB8-E7B3-491A-B985-BEB9187030DB</key>
        <array>
            <string>A8F24C10-5E3B-4B9A-9D1C-7E6F4A2B8C01</string>
        </array>
    </dict>
</dict>
</plist>
EOF

if [[ "$SIGN_IDENTITY" == "-" ]]; then
    echo "Ad-hoc signing $DRIVER_BUNDLE..."
    codesign --force --deep --sign - "$DRIVER_BUNDLE"

    echo "Ad-hoc signing $APP_BUNDLE..."
    codesign --force --deep --sign - "$APP_BUNDLE"
else
    echo "Signing $DRIVER_BUNDLE with Developer ID ($SIGN_IDENTITY)..."
    codesign --force --options runtime --timestamp --sign "$SIGN_IDENTITY" "$DRIVER_BUNDLE"

    echo "Signing $APP_BUNDLE with Developer ID ($SIGN_IDENTITY)..."
    codesign --force --options runtime --timestamp \
        --entitlements "$SCRIPT_DIR/CaptureViewer.entitlements" \
        --sign "$SIGN_IDENTITY" \
        "$APP_BUNDLE"
fi

echo "Done: $APP_BUNDLE"
