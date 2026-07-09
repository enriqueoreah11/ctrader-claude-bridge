# cTrader ↔ Claude Code Bridge

> 🧠 **Nuevo: [`brain/`](brain/README.md)** — cerebro de trading multi-agente que corre 24/7 **en la nube** contra la **cTrader Open API** (sin cTrader instalado en ningún lado): Analyst, Risk Manager, Executor, Overnight, Reviewer y Architect. Ver [brain/README.md](brain/README.md).

Local MCP bridge that lets **Claude Code** read the chart you have open in **cTrader Desktop** — OHLCV, indicators, support/resistance, and on-demand screenshots — without ever pasting a screenshot by hand.

```
┌─ LAYER 1 ─ cTrader Desktop ─────────────────────────────┐
│   ChartBridge Indicator (C#)  →  HttpListener :8765     │
│   Endpoints: /status /ohlcv /indicators /levels         │
└─────────────────────────────┬───────────────────────────┘
                              │ JSON/HTTP
┌─ LAYER 2 ─ MCP Server ──────▼───────────────────────────┐
│   Node.js + @modelcontextprotocol/sdk                   │
│   Tools: get_status · get_ohlcv · get_indicators        │
│          get_levels · list_windows                      │
│          capture_ctrader_window · capture_fullscreen    │
│          capture_region                                 │
└─────────────────────────────┬───────────────────────────┘
                              │ MCP stdio
┌─ LAYER 3 ─ Claude Code ─────▼───────────────────────────┐
│   "Analyze XAUUSD M15 right now"                        │
│   "Is there a valid setup on the current chart?"        │
└─────────────────────────────────────────────────────────┘
```

## Requirements

- **macOS** (the bundled screenshot tool uses AppleScript + `screencapture`; the indicator itself works anywhere cTrader runs)
- **cTrader Desktop** (on macOS it runs under Wine/CrossOver — the HTTP server still works)
- **Node.js 18+**
- **Python 3** (only for the installer to edit `~/.claude.json` safely)
- **Claude Code** installed and working

## Install

```bash
git clone https://github.com/YOUR_USERNAME/ctrader-claude-bridge.git
cd ctrader-claude-bridge
bash scripts/install.sh
```

The installer:

1. `npm install` inside `mcp-server/`
2. Backs up `~/.claude.json` and registers the MCP server under `mcpServers.ctrader-chart-bridge`
3. Prints the two manual steps left (indicator + macOS permissions)

### Manual steps after the installer

1. **Load the indicator in cTrader:**
   - cTrader Desktop → **Automate → New Indicator**
   - Paste the entire contents of [`cBot/ChartBridge.cs`](cBot/ChartBridge.cs)
   - **Build (F6)**
   - Right-click the target chart → **Indicators** → add **ChartBridge**

2. **Grant macOS permissions** (only if you want the `capture_*` tools):
   - **System Settings → Privacy & Security → Accessibility** → enable your Terminal
   - **System Settings → Privacy & Security → Screen Recording** → enable your Terminal

3. **Restart Claude Code** so it reloads `~/.claude.json`.

## Verify

With the indicator attached to a chart:

```bash
curl -s http://localhost:8765/status | python3 -m json.tool
```

Should return something like:

```json
{
  "symbol": "XAUUSD",
  "timeframe": "Minute15",
  "bid": 4832.42,
  "last_close": 4832.42,
  "bars_loaded": 1731,
  "account_currency": "USD",
  ...
}
```

From inside Claude Code:

```
Use get_status to see which chart I have open
```

## Tools exposed to Claude Code

| Tool                     | Purpose                                                       |
| ------------------------ | ------------------------------------------------------------- |
| `get_status`             | Symbol, TF, bid/ask, spread, bars loaded, account balance     |
| `get_ohlcv`              | Recent OHLCV candles (1–500)                                  |
| `get_indicators`         | EMA 20/50/200, RSI 14, MACD, BB, ATR (latest + recent series) |
| `get_levels`             | Nearest support / resistance from 5-bar swing pivots          |
| `list_windows`           | All visible cTrader windows (title, process, x/y/w/h)         |
| `capture_ctrader_window` | Screenshot of the cTrader app window                          |
| `capture_fullscreen`     | Screenshot of the whole Mac display                           |
| `capture_region`         | Screenshot of an arbitrary `{x, y, width, height}` rectangle  |

## Environment variables (optional)

| Variable             | Default     | Purpose                                            |
| -------------------- | ----------- | -------------------------------------------------- |
| `CTRADER_HOST`       | `localhost` | Host of the HttpListener                           |
| `CTRADER_PORT`       | `8765`      | Port (must match the indicator parameter)          |
| `CTRADER_TIMEOUT_MS` | `5000`      | HTTP request timeout                               |

Set them in the `env` block of `~/.claude.json`, not in your shell — Claude Code launches the MCP server itself.

## Usage examples

Prompts that exercise the different tools:

```
What symbol do I have open and what's the last close?
→ get_status

Give me the last 200 candles and check for RSI divergence.
→ get_ohlcv + get_indicators

List nearest support/resistance and propose an SL/TP plan.
→ get_levels

Show me the full cTrader window.
→ capture_ctrader_window

Screenshot everything on my desktop (I'm comparing to TradingView).
→ capture_fullscreen
```

## Multi-chart setup

One indicator instance exposes **one chart only**. To bridge multiple charts:

1. Duplicate the indicator and change its `HTTP Port` parameter (8765, 8766, 8767, …).
2. Attach one indicator per chart, each on its own port.
3. Register one MCP server per port in `~/.claude.json`:

```jsonc
"mcpServers": {
  "ctrader-xauusd-m15": {
    "command": "node",
    "args": ["/path/to/mcp-server/index.js"],
    "env": { "CTRADER_PORT": "8765" }
  },
  "ctrader-eurusd-h1": {
    "command": "node",
    "args": ["/path/to/mcp-server/index.js"],
    "env": { "CTRADER_PORT": "8766" }
  }
}
```

## Troubleshooting

**`curl` works but Claude Code shows "Connection refused":**
You restarted after editing `~/.claude.json`, right? The daemon only loads MCP servers at startup.

**"Unable to invoke target method in current thread":**
You're on an older build of the indicator. Pull the latest and rebuild — the main-thread dispatch was added in the first patch.

**`capture_ctrader_window` says "cTrader window not found":**
cTrader is minimized or the terminal is missing **Accessibility** + **Screen Recording** permission.

**Data is stale by one candle:**
Bars update on each tick. On weekends you'll see Friday's last bar frozen.

**Indicator won't compile in cTrader:**
Use cTrader 4.x or newer — older builds lack `BeginInvokeOnMainThread`.

## Project layout

```
.
├── README.md
├── LICENSE
├── .gitignore
├── cBot/
│   └── ChartBridge.cs              # C# cTrader Indicator (HTTP :8765)
├── mcp-server/
│   ├── package.json
│   └── index.js                    # MCP server (stdio)
├── scripts/
│   ├── install.sh                  # One-shot installer
│   └── capture-chart.sh            # Manual screenshot test
└── config/
    └── claude-config-snippet.json  # Reference snippet for ~/.claude.json
```

## Roadmap

- [ ] cBot variant that executes orders (from read-only indicator to trading agent)
- [ ] Streaming OHLCV over WebSocket (replace polling)
- [ ] Custom user indicators via parameter input
- [ ] Linux/Windows build notes (today installer is macOS-first)

## License

MIT. See [LICENSE](LICENSE).

## Acknowledgements

Built for use with [Claude Code](https://docs.claude.com/en/docs/claude-code) and the [Model Context Protocol](https://modelcontextprotocol.io).
