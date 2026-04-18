#!/usr/bin/env bash
# Manual helper: captura la ventana de cTrader y guarda PNG en ~/Desktop/ctrader-<timestamp>.png.
# Útil para probar permisos de Screen Recording antes de conectar a Claude Code.
set -euo pipefail

OUT="${1:-$HOME/Desktop/ctrader-$(date +%Y%m%d-%H%M%S).png}"

COORDS=$(osascript <<'APPLE' 2>/dev/null || true
tell application "System Events"
  set matchProcs to every process whose name contains "cTrader" or name contains "ctrader"
  if (count of matchProcs) = 0 then
    return "NONE"
  end if
  set p to first item of matchProcs
  set frontmost of p to true
  delay 0.25
  try
    set w to first window of p
    set {x, y} to position of w
    set {wd, ht} to size of w
    return (x as string) & "," & (y as string) & "," & (wd as string) & "," & (ht as string)
  on error
    return "NONE"
  end try
end tell
APPLE
)

if [ "$COORDS" = "NONE" ] || [ -z "$COORDS" ]; then
  echo "✗ cTrader no está abierto o no tiene ventana visible." >&2
  exit 1
fi

IFS=',' read -r X Y W H <<<"$COORDS"
screencapture -x -R "${X},${Y},${W},${H}" -t png "$OUT"
echo "✓ Guardado: $OUT  (${W}x${H}px)"
