#!/usr/bin/env bash
# Bygger Setup.exe. Argument 1: "full" (med Nexus via personlig nyckel, för eget bruk) eller "no-nexus" (får spridas publikt).
set -euo pipefail
flavor="${1:-full}"
case "$flavor" in
  full) nexus=true ;;
  no-nexus) nexus=false ;;
  *) echo "Okänd variant: $flavor" >&2; exit 2 ;;
esac
version="${APP_VERSION:-}"
if [ -z "$version" ]; then
  version="$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' Directory.Build.props | head -n 1)"
fi
if [ -z "$version" ]; then
  echo "Fel: kunde inte läsa versionen (APP_VERSION tom och ingen <Version> i Directory.Build.props)" >&2
  exit 2
fi
if ! [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+([-.+][0-9A-Za-z.-]+)?$ ]]; then
  echo "Fel: ogiltig version: $version" >&2
  exit 2
fi
# Varianten för eget bruk får aldrig hämta sina uppdateringar från det publika repot: då skulle Nexus-delen försvinna.
public_url="https://github.com/acidflash/dirttown-mod-manager"
update_url="${UPDATE_URL:-}"
[ "$flavor" = no-nexus ] && update_url="${update_url:-$public_url}"
[ -n "$update_url" ] || echo "Obs: UPDATE_URL är tom, programmet söker inte efter nya versioner av sig självt" >&2
velopack_pinned="$(grep -i 'Velopack' src/ModManager.App/ModManager.App.csproj 2>/dev/null | sed -n 's/.*Version="\([^"]*\)".*/\1/p' | head -n 1 || true)"
velopack_installed="$(dotnet tool list --tool-path /opt/tools 2>/dev/null | awk '$1 == "vpk" { print $2; exit }' || true)"
if [ -n "$velopack_pinned" ] && [ -n "$velopack_installed" ]; then
  if [ "$velopack_pinned" != "$velopack_installed" ]; then
    echo "Fel: Velopack-version i csproj ($velopack_pinned) matchar inte installerad vpk-version ($velopack_installed)" >&2
    exit 2
  fi
else
  echo "Varning: kunde inte läsa Velopack-version (csproj: ${velopack_pinned:-oläsbar}, installerad vpk: ${velopack_installed:-oläsbar})" >&2
fi
out="${OUT:-dist/$flavor}"
case "$out" in
  ""|dist|/)
    echo "Fel: vägrar rm -rf på ogiltigt OUT: '$out'" >&2
    exit 2
    ;;
  dist/*|/src/dist/*|/tmp/*)
    ;;
  *)
    echo "Fel: vägrar rm -rf på OUT utanför dist/*, /src/dist/*, /tmp/*: '$out'" >&2
    exit 2
    ;;
esac
rm -rf "$out"
mkdir -p "$out"
dotnet publish src/ModManager.App -c Release -r win-x64 --self-contained -o "$out/app" \
  -p:Version="$version" -p:NexusPersonalKey="$nexus" -p:UpdateUrl="$update_url"
find "$out/app" -name '*.pdb' -delete

# Licenstexter för allt som följer med. Saknas någon ska paketet inte byggas.
lic="$out/app/licenses"
nuget="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
mkdir -p "$lic"
cp LICENSE "$out/app/LICENSE.txt"
cp licenses/*.txt "$lic/"
cp THIRD-PARTY.md "$lic/README.md"
deps="$(sed -n '/"libraries"/,$p' "$out/app/DirtTownModManager.deps.json" | grep -oE '^    "[^"]+/[^"]+"' | tr -d ' "')"
[ -n "$deps" ] || { echo "Fel: hittar inga bibliotek i deps.json" >&2; exit 2; }
for dep in $deps; do
  name="$(echo "${dep%/*}" | tr 'A-Z' 'a-z')"; name="${name#runtimepack.}"
  case "$name" in dirttownmodmanager|modmanager.core) continue ;; esac
  found="$(find "$nuget/$name/${dep##*/}" -maxdepth 1 -type f \( -iname 'license*' -o -iname '*notice*' \))"
  if [ -n "$found" ]; then
    echo "$found" | while read -r file; do base="$(basename "$file")"; cp "$file" "$lic/$name-${base%.*}.txt"; done
  elif [ ! -f "licenses/${name%%.*}.txt" ]; then
    echo "Fel: licenstext saknas för $dep" >&2; exit 2
  fi
done
sign=()
[ -n "${SIGN_TEMPLATE:-}" ] && sign=(--signTemplate "$SIGN_TEMPLATE")
vpk "[win]" pack --packId DirtTownModManager --packVersion "$version" --runtime win-x64 --packDir "$out/app" \
  --mainExe DirtTownModManager.exe --packTitle "Dirt Town Mod Manager" --packAuthors "Dirt Town Mod Manager" \
  --icon src/ModManager.App/Assets/app.ico --outputDir "$out/release" "${sign[@]}"
ls -lh "$out/release"
