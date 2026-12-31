#!/usr/bin/env bash
# Runs the tests that press buttons in the real window, side by side, on a desktop of their own that is never shown.
# With_autopilot_... is not among them: it needs the icon beside the clock, and only the visible desktop has a taskbar.
# Build tools/Stage, src/Cleaner.App and tests/Cleaner.Windows.Tests first.
cd "$(dirname "$0")/.."; export DOTNET_ROOT="$PWD/.tools/dotnet"
exe=$(cygpath -w "$PWD/$(ls tests/Cleaner.Windows.Tests/bin/Debug/*/Cleaner.Windows.Tests.exe tests/Cleaner.Windows.Tests/bin/*/Debug/*/Cleaner.Windows.Tests.exe 2>/dev/null | head -1)")
out=.tools/test-output/window; mkdir -p "$out"; code=0; jobs=()
for t in Undo_works A_model_is A_tracked_install Every_screen Damaged_notes; do
  tools/Stage/bin/Debug/net10.0/Stage.exe 110 "$exe" -method "*.WindowTests.$t*" > "$out/$t.txt" 2>&1 & jobs+=($!)
done
for j in "${jobs[@]}"; do wait "$j" || code=1; done
for f in "$out"/*.txt; do
  grep -qE "Total: 1," "$f" || { code=1; echo "NOT ONE TEST in $(basename "$f")"; }
  echo "$(basename "$f" .txt): $(grep -o 'Total: .*' "$f")"; grep -A 12 '\[FAIL\]\|^Unhandled' "$f" | cut -c1-400
done
exit $code
