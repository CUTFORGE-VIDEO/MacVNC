#!/bin/bash
set -e
DIR="$(cd "$(dirname "$0")" && pwd)"
TARGET="$HOME/MacVNCServer"
mkdir -p "$TARGET"

cp "$DIR/MacVNCServer.swift" "$DIR/WakeHelper.swift" "$DIR/build.sh" "$TARGET/"
chmod +x "$TARGET/build.sh"

# Build MacVNCServer.app (note: rebuilding changes ad-hoc signature -> re-check TCC Privacy if rebuilt)
"$TARGET/build.sh"

# Build lightweight WakeHelper (no TCC permissions needed)
swiftc -O -framework CoreGraphics -framework Network "$TARGET/WakeHelper.swift" -o "$TARGET/macvnc-wake"

mkdir -p "$HOME/Library/LaunchAgents"

cat > "$HOME/Library/LaunchAgents/local.macvnc.server.plist" << EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key>
    <string>local.macvnc.server</string>
    <key>ProgramArguments</key>
    <array>
        <string>$TARGET/MacVNCServer.app/Contents/MacOS/macvnc-server</string>
        <string>--port</string>
        <string>5950</string>
        <string>--fps</string>
        <string>120</string>
    </array>
    <key>RunAtLoad</key>
    <true/>
    <key>KeepAlive</key>
    <true/>
    <key>LimitLoadToSessionType</key>
    <string>Aqua</string>
    <key>StandardOutPath</key>
    <string>/tmp/macvnc-server.log</string>
    <key>StandardErrorPath</key>
    <string>/tmp/macvnc-server.log</string>
</dict>
</plist>
EOF

cat > "$HOME/Library/LaunchAgents/local.macvnc.wake.plist" << EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key>
    <string>local.macvnc.wake</string>
    <key>ProgramArguments</key>
    <array>
        <string>$TARGET/macvnc-wake</string>
    </array>
    <key>RunAtLoad</key>
    <true/>
    <key>KeepAlive</key>
    <true/>
    <key>LimitLoadToSessionType</key>
    <string>Aqua</string>
</dict>
</plist>
EOF

UID_NUM="$(id -u)"
launchctl bootout "gui/$UID_NUM" "$HOME/Library/LaunchAgents/local.macvnc.server.plist" 2>/dev/null || true
launchctl bootout "gui/$UID_NUM" "$HOME/Library/LaunchAgents/local.macvnc.wake.plist" 2>/dev/null || true
launchctl bootstrap "gui/$UID_NUM" "$HOME/Library/LaunchAgents/local.macvnc.server.plist"
launchctl bootstrap "gui/$UID_NUM" "$HOME/Library/LaunchAgents/local.macvnc.wake.plist"

echo "LaunchAgents installés et démarrés (ports 5950 & 5951)."
echo "Si MacVNCServer.app a été recompilé, vérifiez Réglages Système > Confidentialité et sécurité :"
echo "  - Enregistrement de l'écran et audio système"
echo "  - Accessibilité"
