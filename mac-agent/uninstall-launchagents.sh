#!/bin/bash
set -e

UID_NUM="$(id -u)"
PLIST_SERVER="$HOME/Library/LaunchAgents/local.macvnc.server.plist"
PLIST_WAKE="$HOME/Library/LaunchAgents/local.macvnc.wake.plist"

echo "Arrêt et désinstallation des LaunchAgents MacVNC..."
launchctl bootout "gui/$UID_NUM" "$PLIST_SERVER" 2>/dev/null || true
launchctl bootout "gui/$UID_NUM" "$PLIST_WAKE" 2>/dev/null || true

rm -f "$PLIST_SERVER" "$PLIST_WAKE"
echo "LaunchAgents supprimés."
echo "Note : le dossier $HOME/MacVNCServer a été conservé (supprimez-le manuellement si souhaité)."
