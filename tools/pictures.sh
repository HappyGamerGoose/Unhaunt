#!/usr/bin/env bash
# Draws every page of the window into .tools/pictures, light and dark, from full screen to the smallest size, from a made-up PC.
# It runs on a desktop of its own that is never shown, so nothing appears on the screen. Build tools/Stage and src/Cleaner.App first.
# Usage: tools/pictures.sh [size...]   sizes: full normal small dark-full dark-huge
# SHOP=1 draws them for the README into .tools/pictures/shop, without the marks of a test copy.
cd "$(dirname "$0")/.."; export DOTNET_ROOT="$PWD/.tools/dotnet"
exe=$(cygpath -w "$PWD/$(ls src/Cleaner.App/bin/Debug/*/win-x64/Unhaunt.exe | head -1)"); test="$LOCALAPPDATA/Temp/cleaner-tests"; mkdir -p .tools/pictures; code=0
out=.tools/pictures; [ -z "$SHOP" ] || { out=.tools/pictures/shop; mkdir -p "$out"; }
look() {
  local data="$test/pictures-$1" size="${1#dark-}" dark=""; [ "$size" = "$1" ] || dark=--dark; rm -f "$out/$1"-*.png
  tools/Stage/bin/Debug/net10.0/Stage.exe 60 "$exe" --preview --data "$(cygpath -w "$data")" --pictures "$(cygpath -w "$PWD/$out")" "$size" $dark ${SHOP:+--shop} 2>&1; local ended=$?
  [ $ended = 0 ] || echo "$1 ended with $ended"; cat "$data/error.txt" 2>/dev/null && ended=1; rm -f "${data:?}/"*; rmdir "${data:?}"; return $ended
}
jobs=(); for s in "${@:-full}" $([ $# = 0 ] && echo normal small dark-full dark-huge); do look "$s" & jobs+=($!); done
for j in "${jobs[@]}"; do wait "$j" || code=1; done
echo "$(ls "$out"/*-[0-9]*-*.png | wc -l) pictures"; exit $code
