#!/usr/bin/env bash
# Runs the project's own .NET SDK (.tools/dotnet), never the system one.
root="$(cd "$(dirname "$0")/.." && pwd)"
export DOTNET_ROOT="$(cygpath -w "$root/.tools/dotnet")" DOTNET_MULTILEVEL_LOOKUP=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 MSBUILDDISABLENODEREUSE=0
exec "$root/.tools/dotnet/dotnet.exe" "$@"
