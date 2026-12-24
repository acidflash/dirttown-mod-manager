#!/usr/bin/env bash
# Provar självuppdateringen på riktigt: installerar en äldre version som hittar, hämtar och startar en nyare.
# Bygg först båda med UPDATE_URL=http://localhost:8099, se README.
set -uo pipefail
export DISPLAY=:9 WINEDLLOVERRIDES="mshtml="
new=$(basename "$(ls dist/upd-new/release/*-full.nupkg)" -full.nupkg); new=${new##*-}
Xvfb :9 -screen 0 1280x800x24 >/dev/null 2>&1 &
python3 -m http.server 8099 --bind 127.0.0.1 -d dist/upd-new/release >/tmp/http.log 2>&1 &
sleep 1
timeout 40 wine dist/upd-old/release/DirtTownModManager-win-Setup.exe --silent >/dev/null 2>&1
users=$WINEPREFIX/drive_c/users/root/AppData
app=$users/Local/DirtTownModManager/current
version() { grep -o '<version>[^<]*' "$app/sq.version" | cut -d'>' -f2; }
echo "Installerad: $(version)"
mkdir -p "$users/Roaming/DirtTownModManager"
echo '{"AutoUpdateApp":true,"Language":"sv"}' > "$users/Roaming/DirtTownModManager/state.json"
wine "$app/DirtTownModManager.exe" >/tmp/app.log 2>&1 &
for _ in $(seq 40); do sleep 1; [ "$(version 2>/dev/null)" = "$new" ] && break; done
echo "Efter start: $(version)"
[ "$(version)" = "$new" ] || { cat /tmp/http.log /tmp/app.log; exit 1; }
for _ in $(seq 15); do sleep 1; xdotool search --name "Dirt Town Mod Manager" >/dev/null 2>&1 && break; done
sleep 2; import -window root dist/wine-update.png
xdotool search --name "Dirt Town Mod Manager" >/dev/null && echo "Den nya versionen startade om sig själv" || { echo "Ingen omstart"; exit 1; }
grep -E 'AppUpdateTried|Language' "$users/Roaming/DirtTownModManager/state.json"
