#!/usr/bin/env bash
# Starttest: kör installationsfilen och den installerade appen i Wine och tar en skärmbild.
set -uo pipefail
export DISPLAY=:9 WINEDLLOVERRIDES="mshtml="
setup="${1:-dist/full/release/DirtTownModManager-win-Setup.exe}"
Xvfb :9 -screen 0 1280x800x24 >/dev/null 2>&1 &
sleep 1
timeout 40 wine "$setup" --silent; echo "Setup avslutades med $?"
exe=$(find $WINEPREFIX/drive_c/users -path '*current/DirtTownModManager.exe' | head -1)
[ -n "$exe" ] || { echo "Appen installerades inte"; exit 1; }
wine "$exe" >/tmp/app.log 2>&1 &
for _ in $(seq 15); do sleep 1; xdotool search --name "Dirt Town Mod Manager" >/dev/null 2>&1 && break; done
sleep 2
import -window root dist/wine.png
xdotool search --name "Dirt Town Mod Manager" >/dev/null || { echo "Inget fönster"; tail -20 /tmp/app.log; exit 1; }
echo "Fönstret är öppet"
