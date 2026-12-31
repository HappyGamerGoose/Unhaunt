#!/usr/bin/env bash
# Builds the installer: a release build, then Velopack. The result is .tools/releases/HappyGamerGoose.Unhaunt-win-Setup.exe
# The version is in Directory.Build.props and has two numbers. Velopack's setup and update programs refuse to read a package
# without a third, so it gets a 0 there, inside the package. Wherever people see the version, it is two numbers.
set -e; cd "$(dirname "$0")/.."; export DOTNET_ROOT="$PWD/.tools/dotnet" DOTNET_CLI_TELEMETRY_OPTOUT=1
version=$(sed -n 's|.*<Version>\([0-9]*\.[0-9]*\)</Version>.*|\1|p' Directory.Build.props); [ -n "$version" ] || { echo "Directory.Build.props needs a version of two numbers"; exit 1; }
if [ "$1" != "--no-build" ]; then
  # The administrator helper first: the app is told its checksum and starts no other.
  tools/helper.sh
  hash=$(sha256sum .tools/helper/Unhaunt.Helper.exe | cut -c1-64 | tr a-f A-F)
  tools/dn.sh publish src/Cleaner.App -c Release -r win-x64 -p:HelperHash="$hash" -o .tools/publish -v q
  cp .tools/helper/Unhaunt.Helper.exe .tools/publish/
fi
hash=$(sha256sum .tools/publish/Unhaunt.Helper.exe | cut -c1-64 | tr a-f A-F)
grep -qa "$hash" .tools/publish/Cleaner.Executor.dll || { echo "The app was not built with this helper, so it would refuse to start it"; exit 1; }
rm -f .tools/releases/*
.tools/vpk/vpk pack --packId HappyGamerGoose.Unhaunt --packVersion "$version.0" --packTitle Unhaunt --packAuthors HappyGamerGoose --packDir .tools/publish --mainExe Unhaunt.exe \
  --icon src/Cleaner.App/Assets/unhaunt.ico --shortcuts StartMenuRoot --outputDir .tools/releases 2>&1 | grep -v "^\s*$" | tail -15
python -I tools/label.py .tools/releases/HappyGamerGoose.Unhaunt-win-Setup.exe "$version.0" "$version"
python -I tools/sign-release.py .tools/releases .tools/keys/rules-private.pem src/Cleaner.Engine/Packs/rules.pub "$(cygpath -w "$(which openssl)")"
ls -la .tools/releases
