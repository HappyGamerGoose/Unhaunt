#!/usr/bin/env bash
# Builds the administrator helper as a single file into .tools/helper. A single file, because it starts with administrator
# rights from a folder every program of the user can write to: libraries of its own beside it could be swapped.
# With "test" it then attacks the helper (tools/helper-test.ps1), without administrator rights.
set -e; cd "$(dirname "$0")/.."
rm -f .tools/helper/*
tools/dn.sh publish src/Cleaner.Helper -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o .tools/helper -v q
rm -f .tools/helper/e_sqlite3.dll # the database belongs to the app; the helper never opens it
[ "$1" != "test" ] || powershell -NoProfile -ExecutionPolicy Bypass -File tools/helper-test.ps1
