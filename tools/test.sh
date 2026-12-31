#!/usr/bin/env bash
# Runs the test classes in groups side by side and prints a short summary. Usage: tools/test.sh [project] [group...]
# A group is a class, or a class and one test in it: "WindowTests.With_autopilot". That test then has its own group.
# ONLY=1 runs just the named classes, for a quick look while working on them. Every milestone runs all of them.
cd "$(dirname "$0")/.." && export DOTNET_ROOT="$PWD/.tools/dotnet"
project="${1:-Cleaner.Tests}"; shift
exe=$(ls tests/$project/bin/Debug/*/$project.exe tests/$project/bin/x64/Debug/*/$project.exe tests/$project/bin/Debug/*/*/$project.exe 2>/dev/null | head -1)
out=.tools/test-output/$project; mkdir -p "$out"; rm -f "$out"/*.txt
rest=()
for g in "$@"; do
  if [[ "$g" == *.* ]]; then pick=(-method "*.$g*"); else
    pick=(-class "*.$g"); rest+=(-class- "*.$g")
    for one in "$@"; do [[ "$one" == "$g".* ]] && pick+=(-method- "*.$one*"); done
  fi
  ( timeout 280 "$exe" "${pick[@]}" > "$out/$g.txt" 2>&1; echo "exit $?" >> "$out/$g.txt" ) &
done
[ -n "$ONLY" ] || ( timeout 280 "$exe" "${rest[@]}" > "$out/others.txt" 2>&1; echo "exit $?" >> "$out/others.txt" ) &
wait
code=0
for f in "$out"/*.txt; do
  grep -q "^exit 0" "$f" || code=1
  grep -qE "Total: [1-9]" "$f" || { code=1; echo "NO TESTS RAN in $(basename "$f" .txt)"; }
  echo "$(basename "$f" .txt): $(grep -o 'Total: .*' "$f") $(tail -1 "$f")"
  grep -A 14 '\[FAIL\]' "$f" | grep -vE '^\s+at |^\s*$|Stack Trace' | cut -c1-300 | head -${LINES_PER_GROUP:-30}
done
exit $code
