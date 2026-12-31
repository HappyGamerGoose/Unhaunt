#!/usr/bin/env bash
# Cleans dummy items through the real administrator helper on this PC, undoes it and takes everything away again. Windows asks
# twice: once for the part that makes the dummies, once for the helper. "look" rehearses without either, and changes nothing.
set -e; cd "$(dirname "$0")/.."
[ "$1" = "drive" ] || [ "$1" = "look" ] || { echo "Usage: tools/admin-test.sh look|drive"; exit 2; }
if [ -z "$NO_BUILD" ]; then
  tools/dn.sh publish tests/Cleaner.AdminTest -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o .tools/admin-test -v q
  [ -f .tools/helper/Unhaunt.Helper.exe ] || tools/helper.sh
fi
id=$(head -c 6 /dev/urandom | od -An -tx1 | tr -d ' \n')
home="$(cygpath -u "$TEMP")/cleaner-tests/admin-$id"
mkdir -p "$home/current" "$home/shipped/current"
for f in current/Unhaunt.exe current/Unhaunt.Helper.exe shipped/current/Unhaunt.exe; do cp .tools/admin-test/Cleaner.AdminTest.exe "$home/$f"; done
cp "$(ls "$HOME"/.nuget/packages/sqlitepclraw.lib.e_sqlite3/*/runtimes/win-x64/native/e_sqlite3.dll | tail -1)" "$home/current/"
cp .tools/helper/Unhaunt.Helper.exe "$home/shipped/current/"
code=0; "$home/current/Unhaunt.exe" "$1" || code=$?
for f in helper.txt app.txt; do [ ! -f "$home/$f" ] || { echo "---- $f"; cat "$home/$f"; }; done
# The programs are big and nothing else needs them. The notes and the helper's records stay for a look.
rm -f "$home"/current/* "$home"/shipped/current/*
echo "Exit code $code. Its notes: $home"
exit $code
