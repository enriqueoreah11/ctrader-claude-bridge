#!/usr/bin/env bash
set -euo pipefail

# cTrader ↔ Claude Code bridge installer.
# - Installs MCP server dependencies
# - Auto-registers the MCP server in ~/.claude.json (with a backup)
# - Prints remaining manual steps (indicator + macOS permissions)

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
MCP_DIR="$ROOT_DIR/mcp-server"
MCP_INDEX="$MCP_DIR/index.js"
CLAUDE_CONFIG="$HOME/.claude.json"
CTRADER_PORT="${CTRADER_PORT:-8765}"

echo "→ Repo root: $ROOT_DIR"
echo "→ MCP entry: $MCP_INDEX"

# 1. Prereqs -------------------------------------------------------------
if ! command -v node >/dev/null 2>&1; then
  echo "✗ Node.js not found. Install Node 18+ (e.g. 'brew install node')." >&2
  exit 1
fi

NODE_MAJOR=$(node -p "process.versions.node.split('.')[0]")
if [ "$NODE_MAJOR" -lt 18 ]; then
  echo "✗ Node $NODE_MAJOR is too old — need 18+." >&2
  exit 1
fi
echo "✓ Node $(node -v)"

if ! command -v python3 >/dev/null 2>&1; then
  echo "✗ python3 is required to edit ~/.claude.json safely." >&2
  exit 1
fi

# 2. Install MCP deps ----------------------------------------------------
cd "$MCP_DIR"
if [ ! -d node_modules ]; then
  echo "→ Running npm install…"
  npm install --silent
else
  echo "✓ node_modules already present"
fi

# 3. Register MCP server in ~/.claude.json -------------------------------
if [ -f "$CLAUDE_CONFIG" ]; then
  STAMP=$(date +%Y%m%d-%H%M%S)
  cp "$CLAUDE_CONFIG" "$CLAUDE_CONFIG.backup-$STAMP"
  echo "✓ Backup: $CLAUDE_CONFIG.backup-$STAMP"
else
  echo '{}' > "$CLAUDE_CONFIG"
  echo "→ Created empty $CLAUDE_CONFIG"
fi

MCP_INDEX="$MCP_INDEX" CTRADER_PORT="$CTRADER_PORT" CLAUDE_CONFIG="$CLAUDE_CONFIG" python3 - <<'PYEOF'
import json, os, sys

path = os.environ["CLAUDE_CONFIG"]
mcp_index = os.environ["MCP_INDEX"]
port = os.environ["CTRADER_PORT"]

with open(path) as f:
    data = json.load(f)

data.setdefault("mcpServers", {})
data["mcpServers"]["ctrader-chart-bridge"] = {
    "command": "node",
    "args": [mcp_index],
    "env": {
        "CTRADER_HOST": "localhost",
        "CTRADER_PORT": port,
        "CTRADER_TIMEOUT_MS": "5000",
    },
}

with open(path, "w") as f:
    json.dump(data, f, indent=2)

print(f"✓ Registered 'ctrader-chart-bridge' in {path}")
PYEOF

# 4. Quick sanity checks --------------------------------------------------
if command -v screencapture >/dev/null 2>&1; then
  echo "✓ screencapture available (macOS)"
else
  echo "⚠ screencapture not found — capture_* tools will not work outside macOS"
fi

if curl -sS -m 1 "http://localhost:${CTRADER_PORT}/status" >/dev/null 2>&1; then
  echo "✓ ChartBridge indicator is already running on :${CTRADER_PORT}"
else
  echo "ⓘ ChartBridge indicator not detected on :${CTRADER_PORT} (that's fine — attach it in cTrader now)"
fi

cat <<EOF

━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━
✓ MCP server installed and registered.

REMAINING MANUAL STEPS:

1) Load the indicator in cTrader Desktop:
   • Open cTrader → Automate → New Indicator
   • Paste the entire contents of:
       $ROOT_DIR/cBot/ChartBridge.cs
   • Build (F6)
   • Right-click the target chart → Indicators → add "ChartBridge"

2) (Optional) macOS permissions for screenshot tools:
   System Settings → Privacy & Security →
     • Accessibility       → enable your Terminal
     • Screen Recording    → enable your Terminal

3) Restart Claude Code completely so it reloads ~/.claude.json.

4) In Claude Code, test:
   "Use get_status to see which chart I have open"
   "Use capture_ctrader_window and describe what you see"
━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━
EOF
