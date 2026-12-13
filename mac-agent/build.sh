#!/bin/bash
set -e
DIR="$(cd "$(dirname "$0")" && pwd)"
APP="$DIR/MacVNCServer.app"
BIN="$APP/Contents/MacOS/macvnc-server"

mkdir -p "$APP/Contents/MacOS"

cat > "$APP/Contents/Info.plist" << 'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleExecutable</key>
    <string>macvnc-server</string>
    <key>CFBundleIdentifier</key>
    <string>local.macvnc.server</string>
    <key>CFBundleName</key>
    <string>MacVNCServer</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleShortVersionString</key>
    <string>2.2.0</string>
    <key>CFBundleVersion</key>
    <string>7</string>
    <key>LSUIElement</key>
    <true/>
    <key>NSScreenCaptureUsageDescription</key>
    <string>MacVNCServer capture l'écran pour le streaming 60-120 FPS vers Windows 11.</string>
</dict>
</plist>
EOF

echo "Compilation de MacVNCServer (Swift + ScreenCaptureKit + VideoToolbox)..."
swiftc -O \
  -framework Foundation \
  -framework CoreGraphics \
  -framework CoreMedia \
  -framework CoreVideo \
  -framework VideoToolbox \
  -framework ScreenCaptureKit \
  -framework CryptoKit \
  -framework AppKit \
  -framework Network \
  "$DIR/MacVNCServer.swift" \
  -o "$BIN"

codesign --force --deep --sign - "$APP" 2>/dev/null || true
echo "OK : $APP"
