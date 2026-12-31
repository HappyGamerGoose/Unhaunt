#!/usr/bin/env bash
# Starts the debug build in preview on a data folder in the test area, or drives the one this script started.
# Usage: tools/ui.sh start <data name> [more arguments] | tools/ui.sh do "<steps>" | tools/ui.sh stop
cd "$(dirname "$0")/.."; f=.tools/ui.id; mkdir -p .tools
case "$1" in
  start) exe=$(ls src/Cleaner.App/bin/Debug/*/win-x64/Unhaunt.exe | head -1); name=$2; shift 2
    powershell -NoProfile -Command "(Start-Process -PassThru '$(cygpath -w "$exe")' -ArgumentList '--preview','--data','$LOCALAPPDATA\\Temp\\cleaner-tests\\$name'$(printf ",'%s'" "$@" | sed "s/^,''$//")).Id" | tr -d '\r' > $f; echo "started $(cat $f)";;
  do) powershell -NoProfile -ExecutionPolicy Bypass -File tools/ui.ps1 -Id "$(cat $f)" -Do "$2";;
  stop) powershell -NoProfile -Command "Stop-Process -Id $(cat $f) -ErrorAction SilentlyContinue"; rm -f $f;;
esac
